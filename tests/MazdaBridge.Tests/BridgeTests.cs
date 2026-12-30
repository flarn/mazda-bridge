using System.Text;
using System.Text.Json;
using MazdaBridge.Domain;
using MazdaBridge.Hosting;
using MazdaBridge.Mqtt;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MazdaBridge.Tests;

public sealed class BridgeTests
{
    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("9763b78fdd74499d90ae0e25cb12c41c")]
    [InlineData(" 9763b78f-dd74-499d-90ae-0e25cb12c41c ")]
    [InlineData("{9763b78f-dd74-499d-90ae-0e25cb12c41c}")]
    public void CommandRequiresCanonicalNonemptyUuid(string id)
    {
        Assert.Throws<FormatException>(() => Contract.ParseCommand("mazda/v1/id/command/lock",
            Encoding.UTF8.GetBytes(Contract.Serialize(new { commandId = id }))));
    }

    [Fact]
    public void LimitRejectsExtraArgumentsAndDuplicateProperties()
    {
        var id = Guid.NewGuid();
        var body = Contract.Serialize(new { commandId = id, acPercent = 80 });
        const string topic = "mazda/v1/example-ev/command/charge-limit";
        var parsed = Contract.ParseCommand(topic, Encoding.UTF8.GetBytes(body));
        Contract.Validate(parsed, TestVehicle.Metadata());
        Assert.Equal(80, parsed.AcPercent);
        foreach (var extra in new[] { "acPercent", "other" })
            Assert.Throws<FormatException>(() => Contract.ParseCommand(topic,
                Encoding.UTF8.GetBytes(body[..^1] + ",\"" + extra + "\":70}")));
    }

    [Fact]
    public void SerializationMatchesTheHaContractAndPreservesNullsAndTimes()
    {
        var state = TestVehicle.State();
        using var document = JsonDocument.Parse(Contract.Serialize(state));
        Assert.Equal(73, document.RootElement.GetProperty("batteryPercent").GetInt32());
        Assert.False(document.RootElement.GetProperty("isCharging").GetBoolean());
        Assert.Equal(state.VehicleUpdatedAt, document.RootElement.GetProperty("vehicleUpdatedAt").GetDateTimeOffset());
        using var nullable = JsonDocument.Parse(Contract.Serialize(state with { BatteryPercent = null }));
        Assert.Equal(JsonValueKind.Null, nullable.RootElement.GetProperty("batteryPercent").ValueKind);
        using var manifest = JsonDocument.Parse(Contract.Manifest("home", TestVehicle.Snapshot()));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Example EV", manifest.RootElement.GetProperty("vehicles")[0].GetProperty("model").GetString());
        Assert.DoesNotContain("vin", manifest.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task LegacyJournalMigratesInFileOrderAndInvalidFifoFailsClosed()
    {
        using var fixture = new CommandFixture();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var file = Path.Combine(fixture.Directory, "commands.json");
        var commands = ids.ToDictionary(id => id, id => new StoredCommand("example-ev", new string('a', 64),
            new(id, "unlock", "completed"), false));
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new
        {
            Version = 1,
            Commands = commands,
            RefreshNotBefore = new { }
        }));
        var migrated = new CommandJournal(fixture.Directory);
        await migrated.LoadAsync(CancellationToken.None);
        Assert.Equal(2, migrated.Data.Version);
        Assert.Equal(ids, migrated.Data.TerminalOrder);
        migrated.Data.TerminalOrder = new([ids[0], ids[0]]);
        await migrated.SaveAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => new CommandJournal(fixture.Directory).LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task JournalEvictsOldestTerminalCommandsAcrossReloadAndRejectsRecentReplays()
    {
        using var fixture = new CommandFixture();
        var ids = Enumerable.Range(0, 2056).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids.Take(2048))
            fixture.Journal.Complete(new("example-ev", new string('a', 64), new(id, "unlock", "completed"), false));
        await fixture.Journal.SaveAsync(CancellationToken.None);
        var calls = 0;
        var journal = fixture.Journal;
        foreach (var id in ids.Skip(2048))
        {
            var processor = new CommandProcessor(journal, fixture.Clock, fixture.Gate,
                NullLogger<CommandProcessor>.Instance, (_, _, _) => { calls++; return Task.FromResult<VehicleState?>(null); });
            await processor.ProcessAsync(new("example-ev", id, "unlock"), TestVehicle.Metadata(),
                _ => Task.CompletedTask, _ => Task.CompletedTask, CancellationToken.None);
            if (id == ids[2051] || id == ids[^1])
            {
                journal = new CommandJournal(fixture.Directory);
                await journal.LoadAsync(CancellationToken.None);
            }
        }
        Assert.Equal(8, calls);
        Assert.Equal(ids.Skip(8), journal.Data.TerminalOrder);
        Assert.Equal(2048, journal.Data.Commands.Count);
        var replay = new CommandProcessor(journal, fixture.Clock, fixture.Gate,
            NullLogger<CommandProcessor>.Instance, (_, _, _) => { calls++; return Task.FromResult<VehicleState?>(null); });
        foreach (var id in ids.Skip(2048))
            await replay.ProcessAsync(new("example-ev", id, "unlock"), TestVehicle.Metadata(),
                result => { Assert.Equal("completed", result.Status); return Task.CompletedTask; },
                _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(8, calls);
    }

    [Fact]
    public async Task AcceptedIsReportedSeparatelyAndDuplicatesSurviveRestart()
    {
        using var fixture = new CommandFixture();
        var calls = 0;
        var completion = new TaskCompletionSource<VehicleState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = fixture.Processor(async (_, accepted, ct) =>
        {
            calls++;
            await accepted();
            return await completion.Task.WaitAsync(ct);
        });
        var cmd = new VehicleCommand("example-ev", Guid.NewGuid(), "unlock");
        var results = new List<CommandResult>();
        var acceptedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = processor.ProcessAsync(cmd, TestVehicle.Metadata(), result =>
        {
            results.Add(result);
            if (result.Status == "accepted") acceptedSignal.TrySetResult();
            return Task.CompletedTask;
        }, _ => throw new InvalidOperationException("No state was observed"), CancellationToken.None);
        await acceptedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(process.IsCompleted);
        Assert.Equal("accepted", Assert.Single(results).Status);
        completion.SetResult(null);
        await process;
        Assert.Equal("completed", results.Last().Status);
        var restarted = new CommandJournal(fixture.Directory);
        await restarted.LoadAsync(CancellationToken.None);
        var duplicate = new CommandProcessor(restarted, fixture.Clock, fixture.Gate,
            NullLogger<CommandProcessor>.Instance, (_, _, _) => throw new InvalidOperationException("Must not execute twice"));
        await duplicate.ProcessAsync(cmd, TestVehicle.Metadata(), r => { results.Add(r); return Task.CompletedTask; }, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal("completed", results.Last().Status);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(fixture.Directory, "commands.json")));
    }

    [Fact]
    public async Task RestartDuringExecutionHasUnknownOutcomeAndCannotReplay()
    {
        using var fixture = new CommandFixture();
        var id = Guid.NewGuid();
        fixture.Journal.Data.Commands[id] = new("example-ev", new string('a', 64), new(id, "lock", "accepted"), true);
        await fixture.Journal.SaveAsync(CancellationToken.None);
        var restarted = new CommandJournal(fixture.Directory);
        await restarted.LoadAsync(CancellationToken.None);
        var result = restarted.Data.Commands[id];
        Assert.False(result.InProgress);
        Assert.Equal("failed", result.Result.Status);
        Assert.Contains("outcome is unknown", result.Result.Message);
    }

    [Fact]
    public async Task RefreshCooldownSurvivesRestartAndIncludesFailedAttempts()
    {
        using var fixture = new CommandFixture();
        var calls = 0;
        var results = new List<CommandResult>();
        var processor = fixture.Processor((_, _, _) => { calls++; throw new IOException("sensitive vendor payload"); });
        Task Publish(CommandResult result) { results.Add(result); return Task.CompletedTask; }
        await processor.ProcessAsync(new("example-ev", Guid.NewGuid(), "refresh"), TestVehicle.Metadata(), Publish, _ => Task.CompletedTask, CancellationToken.None);
        var restarted = new CommandJournal(fixture.Directory);
        await restarted.LoadAsync(CancellationToken.None);
        var next = new CommandProcessor(restarted, fixture.Clock, fixture.Gate, NullLogger<CommandProcessor>.Instance,
            (_, _, _) => { calls++; return Task.FromResult<VehicleState?>(null); });
        await next.ProcessAsync(new("example-ev", Guid.NewGuid(), "refresh"), TestVehicle.Metadata(), Publish, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Contains("cooldown", results.Last().Message);
        Assert.DoesNotContain("sensitive", results.First().Message);
        fixture.Clock.Now += TimeSpan.FromMinutes(10);
        await next.ProcessAsync(new("example-ev", Guid.NewGuid(), "refresh"), TestVehicle.Metadata(), Publish, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task NonCooperativeTimeoutDoesNotReleaseBackendOrAcceptLateResults()
    {
        using var fixture = new CommandFixture();
        var release = new TaskCompletionSource<VehicleState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task>? lateAccepted = null;
        var processor = fixture.Processor((_, accepted, _) => { lateAccepted = accepted; return release.Task; }, TimeSpan.FromMilliseconds(20));
        var command = new VehicleCommand("example-ev", Guid.NewGuid(), "lock");
        var results = new List<CommandResult>();
        await processor.ProcessAsync(command, TestVehicle.Metadata(), r => { results.Add(r); return Task.CompletedTask; }, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal("failed", Assert.Single(results).Status);
        Assert.Contains("unknown", results.Single().Message);
        Assert.Equal(0, fixture.Gate.CurrentCount);
        await lateAccepted!();
        Assert.Single(results);
        release.SetResult(null);
        Assert.True(await fixture.Gate.WaitAsync(TimeSpan.FromSeconds(2)));
        fixture.Gate.Release();
    }

    [Fact]
    public async Task CorruptJournalFailsClosedAndCancelledSaveKeepsCommittedFile()
    {
        using var fixture = new CommandFixture();
        await fixture.Journal.SaveAsync(CancellationToken.None);
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Journal.SaveAsync(stopped.Token));
        await new CommandJournal(fixture.Directory).LoadAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(fixture.Directory, "commands.json"), "{}");
        await Assert.ThrowsAsync<IOException>(() => new CommandJournal(fixture.Directory).LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReusedCommandIdAndExpiredQueuedCommandsCannotExecute()
    {
        using var fixture = new CommandFixture();
        var calls = 0;
        var processor = fixture.Processor((_, _, _) => { calls++; return Task.FromResult<VehicleState?>(null); });
        var results = new List<CommandResult>();
        Task Publish(CommandResult r) { results.Add(r); return Task.CompletedTask; }
        var command = new VehicleCommand("example-ev", Guid.NewGuid(), "lock");
        await processor.ProcessAsync(command, TestVehicle.Metadata(), Publish, _ => Task.CompletedTask, CancellationToken.None);
        await processor.ProcessAsync(command with { Command = "unlock" }, TestVehicle.Metadata(), Publish, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal("failed", results.Last().Status);
        Assert.Contains("already used", results.Last().Message);
        await processor.ProcessAsync(command with { CommandId = Guid.NewGuid() }, TestVehicle.Metadata(), Publish,
            _ => Task.CompletedTask, CancellationToken.None, TimeSpan.Zero);
        Assert.Contains("expired", results.Last().Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InvalidStateAndReassignedIdentityCannotReplaceCachedObservation()
    {
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge();
        await mqtt.UpdateSnapshotAsync(TestVehicle.Snapshot(), CancellationToken.None);
        var original = mqtt.States["example-ev"];
        await Assert.ThrowsAsync<FormatException>(() => mqtt.UpdateSnapshotAsync(
            new([TestVehicle.Metadata()], [original with { BatteryPercent = 101 }]), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => mqtt.UpdateSnapshotAsync(
            new([TestVehicle.Metadata()], [original with { OdometerKm = double.NaN }]), CancellationToken.None));
        await Assert.ThrowsAsync<FormatException>(() => mqtt.UpdateSnapshotAsync(
            new([TestVehicle.Metadata() with { IdentityKey = "OTHER" }], []), CancellationToken.None));
        Assert.Same(original, mqtt.States["example-ev"]);
    }

    [Fact]
    public async Task CommandObservationIsPublishedBeforeReleasingBackendForNextPoll()
    {
        using var fixture = new CommandFixture();
        var processor = fixture.Processor((_, _, _) => Task.FromResult<VehicleState?>(TestVehicle.State()));
        var observed = false;
        await processor.ProcessAsync(new("example-ev", Guid.NewGuid(), "lock"), TestVehicle.Metadata(),
            result =>
            {
                if (result.Status == "completed") Assert.True(observed);
                return Task.CompletedTask;
            }, state =>
            {
                Assert.Equal(0, fixture.Gate.CurrentCount);
                Assert.Equal(73, state.BatteryPercent);
                observed = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.Equal(1, fixture.Gate.CurrentCount);
    }
}

internal static class TestVehicle
{
    internal static VehicleMetadata Metadata()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contract/manifest.json")));
        return document.RootElement.GetProperty("vehicles")[0].Deserialize<VehicleMetadata>(Contract.Json)!;
    }
    internal static VehicleState State() => JsonSerializer.Deserialize<VehicleState>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contract/state.json")), Contract.Json)!;
    internal static BridgeSnapshot Snapshot() => new([Metadata()], [State()]);
}

internal sealed class CommandFixture : IDisposable
{
    internal string Directory { get; } = Path.Combine(Path.GetTempPath(), "mazda-commands-" + Guid.NewGuid().ToString("N"));
    internal FixedClock Clock { get; } = new();
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal CommandJournal Journal { get; }
    internal CommandFixture() { Journal = new(Directory); Journal.LoadAsync(CancellationToken.None).GetAwaiter().GetResult(); }
    internal CommandProcessor Processor(VehicleCommandHandler handler, TimeSpan? timeout = null) =>
        new(Journal, Clock, Gate, NullLogger<CommandProcessor>.Instance, handler) { Timeout = timeout ?? TimeSpan.FromSeconds(2) };
    internal MqttBridge Bridge(int port = 1883, VehicleCommandHandler? handler = null) => new(
        new("home", "127.0.0.1", port, null, null, false, Directory),
        new(Journal, TimeProvider.System, Gate, NullLogger<CommandProcessor>.Instance, handler),
        NullLogger<MqttBridge>.Instance, TimeProvider.System);
    public void Dispose() { Gate.Dispose(); System.IO.Directory.Delete(Directory, true); }
}

internal sealed class FixedClock : TimeProvider { internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
