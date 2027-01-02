using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MazdaBridge.Domain;
using MazdaBridge.Hosting;
using MazdaBridge.Mazda;
using MazdaBridge.Mqtt;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace MazdaBridge.Tests;

[Collection("Loopback broker")]
public sealed class CloudTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider time = new();
    private readonly PrivateStore store;
    private readonly Stub stub = new();
    private readonly HttpClient http;
    private readonly MazdaClient cloud;
    private static readonly object[] Fleet = [new { carId = 987654321, vin = "SECRET-VIN", name = "PRIVATE-NAME" }];
    private static readonly object Condition = new
    {
        vehicleStatus = new { soc = "0", drvMileage = 203, totalMileage = 1500.2, connectStatus = 0 },
        charge = new { chargeStatus = 6, chargeConStatus = 0, remainChargeTime = 8191, maxSocPercent = 80 },
        hvac = new { acStatus = 1, defrostStatus = 0, remoteTemp = 225, insideTemp = -22 },
        door = new { driverLock = 0, passengerLock = 0, doors = new[] { 0, 0, 1, 0 } },
        window = new { windows = new[] { 0, 1, 0, 0 } },
        tire = new { leftFront = new { pressure = 247 } },
        lastUpdatedAt = 1700000000000L,
        location = new { latitude = 52.11111, longitude = 13.22222 }
    };

    public CloudTests()
    {
        store = new(directory);
        http = new(stub);
        cloud = new(http, http, store, time, true, "012345");
    }

    private async Task Login(bool otp = false)
    {
        stub.Ok(new { token = "ACCESS-TOKEN", refreshToken = "REFRESH-TOKEN", emailVerify = otp });
        if (otp) stub.Ok(true);
        await cloud.Bootstrap("private@example.org", "PRIVATE-PASS", default);
    }

    [Fact]
    public async Task OnlyVerifiedTokensAreDurableAndOtpIsThrottled()
    {
        await Login(true);
        Assert.Equal("awaiting_otp", cloud.Auth.State);
        Assert.Null(store.Load().Token);
        Assert.DoesNotContain("private@example.org", stub.Requests[0].Body);
        Assert.DoesNotContain("PRIVATE-PASS", stub.Requests[0].Body);
        Assert.Null(stub.Requests[0].Token);
        Assert.Equal("ACCESS-TOKEN", stub.Requests[1].Token);
        Assert.Equal(429, (await Assert.ThrowsAsync<CloudError>(() => cloud.Bootstrap("a", "b", default))).Status);
        stub.Ok(false);
        Assert.Equal("invalid_code", (await Assert.ThrowsAsync<CloudError>(() => cloud.Verify("1234", default))).Code);
        stub.Ok(true);
        await cloud.Verify("  1234 ", default);
        Assert.Equal("1234", JsonDocument.Parse(stub.Requests.Last().Body).RootElement.GetProperty("authCode").GetString());
        Assert.Equal("ACCESS-TOKEN", store.Load().Token);
        Assert.Equal("authenticated", cloud.Auth.State);
        var file = Path.Combine(directory, "session.json");
        Assert.DoesNotContain("private@example.org", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)384, File.GetUnixFileMode(file));
            Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(directory));
        }
        Assert.Throws<IOException>(() => new PrivateStore(directory));
    }

    [Fact]
    public async Task LocalOtpExpiryStopsVerification()
    {
        await Login(true);
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("expired_code", (await Assert.ThrowsAsync<CloudError>(() => cloud.Verify("1234", default))).Code);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentReadersRotateOnceAndPersistOpaqueIdentity()
    {
        await Login();
        stub.Fail("APP_1_1_02_004");
        stub.Ok(new { token = "ROTATED", refreshToken = "NEW_REFRESH" });
        for (int i = 0; i < 2; i++) { stub.Ok(Fleet); stub.Ok(Condition); }
        var snapshots = await Task.WhenAll(cloud.Poll(default), cloud.Poll(default));
        Assert.Equal(1, cloud.Auth.Renewals);
        Assert.Equal("NEW_REFRESH", store.Load().RefreshToken);
        Assert.Equal("ACCESS-TOKEN", stub.Requests[2].Token);
        Assert.All(stub.Requests.Skip(3), r => Assert.Equal("ROTATED", r.Token));
        var state = Assert.Single(snapshots[0].States);
        Assert.Equal(state.VehicleId, snapshots[1].States.Single().VehicleId);
        Assert.Equal(store.Load().Vehicles["987654321"].ToString("N"), state.VehicleId);
        Assert.Equal(0, state.BatteryPercent);
        Assert.False(state.IsOnline);
        Assert.True(state.IsCharging);
        Assert.True(state.IsPluggedIn);
        Assert.Null(state.RemainingChargeTimeMinutes);
        Assert.Equal(2.47, state.FrontLeftTirePressureBar);
        Assert.True(state.IsRearLeftDoorOpen);
        Assert.True(state.IsRearRightWindowOpen);
        Assert.Equal(-2.2, state.CabinTemperatureCelsius);
        Assert.Null(state.OutsideTemperatureCelsius);
        Assert.DoesNotContain("charging/start", snapshots[0].Vehicles.Single().Capabilities.Commands);
        Assert.Empty(Telemetry.Describe(state, false).Capabilities.Commands);
        Assert.Contains("vechileCriteria", stub.Requests.Last().Body);
        var report = Contract.Serialize(cloud.Stats.Report(time.GetUtcNow(), time.GetUtcNow(), true, null,
            cloud.Auth, true, cloud.Latest, new Dictionary<string, LastCommand>(), false));
        foreach (var secret in new[] { "987654321", "SECRET-VIN", "PRIVATE-NAME", "52.11111", "13.22222",
            "latitude", "private@example.org", "ROTATED", "REFRESH-TOKEN", "012345", "PRIVATE-PASS" })
            Assert.DoesNotContain(secret, report);
        Assert.DoesNotContain("987654321", Contract.Manifest("home", cloud.Latest));
    }

    private MazdaClient TrustedClient() =>
        new(http, http, store, time, passcode: "012345", email: "private@example.org", password: "PRIVATE-PASS");

    private void RejectRefresh()
    {
        stub.Fail("APP_1_1_02_004");
        stub.Fail("DENIED");
    }

    [Fact]
    public async Task TrustedDeviceRenewsAndReplaysReadWithoutRevokingVehicles()
    {
        await Login();
        var client = TrustedClient();
        var expirations = 0;
        client.SessionExpired = () => { expirations++; return Task.CompletedTask; };
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var original = Assert.Single((await client.Poll(default)).Vehicles);
        RejectRefresh();
        stub.Ok(new { token = "TRUSTED", refreshToken = "NEW_REFRESH", emailVerify = false });
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var current = Assert.Single((await client.Poll(default)).Vehicles);
        Assert.Equal(original.VehicleId, current.VehicleId);
        Assert.Equal(original.Capabilities.Commands, current.Capabilities.Commands);
        Assert.Equal(0, expirations);
        Assert.Equal("authenticated", client.Auth.State);
        Assert.Equal(1, client.Auth.Renewals);
        Assert.Equal("NEW_REFRESH", store.Load().RefreshToken);
        Assert.Equal(8, stub.Requests.Count);
        Assert.EndsWith("/refresh-token", stub.Requests[4].Path);
        var login = stub.Requests[5];
        Assert.EndsWith("/login/email-pass-in/v2", login.Path);
        Assert.Null(login.Token);
        Assert.Single(stub.DeviceIds.Distinct());
        Assert.Equal(JsonSerializer.Deserialize<JsonElement>(stub.Requests[0].Body).GetProperty("pubKey").GetString(),
            JsonSerializer.Deserialize<JsonElement>(login.Body).GetProperty("pubKey").GetString());
        Assert.Equal(stub.Requests[3].Path, stub.Requests[6].Path);
        Assert.All(stub.Requests.Skip(6), request => Assert.Equal("TRUSTED", request.Token));
        Assert.DoesNotContain(stub.Requests, r => r.Path.Contains("send-email"));
    }

    [Theory]
    [InlineData("challenge", "credentials_rejected")]
    [InlineData("missing-flag", "credentials_rejected")]
    [InlineData("bad-tokens", "credentials_rejected")]
    [InlineData("denied", "credentials_rejected")]
    [InlineData("APP_1_1_02_005", "session_displaced")]
    public async Task UntrustedLoginExpiresWithoutOtpOrStartupRetry(string response, string reason)
    {
        await Login();
        var client = TrustedClient();
        RejectRefresh();
        switch (response)
        {
            case "challenge": stub.Ok(new { token = "PENDING", refreshToken = "PENDING_REFRESH", emailVerify = true }); break;
            case "missing-flag": stub.Ok(new { token = "PENDING", refreshToken = "PENDING_REFRESH" }); break;
            case "bad-tokens": stub.Ok(new { token = " ", refreshToken = "BAD", emailVerify = false }); break;
            default: stub.Fail(response); break;
        }
        Assert.Equal(reason, (await Assert.ThrowsAsync<CloudError>(() => client.Poll(default))).Code);
        Assert.Equal("session_expired", client.Auth.State);
        Assert.Null(store.Load().Token);
        Assert.Null(store.Load().RefreshToken);
        time.Advance(TimeSpan.FromHours(1));
        var restarted = TrustedClient();
        Assert.Equal(reason, restarted.Auth.ErrorCode);
        await Assert.ThrowsAsync<CloudError>(() => restarted.Poll(default));
        Assert.Equal(4, stub.Requests.Count);
        Assert.DoesNotContain(stub.Requests, r => r.Path.Contains("send-email"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisplacementNeverTriggersTrustedLogin(bool duringRefresh)
    {
        await Login();
        var client = TrustedClient();
        if (duringRefresh) stub.Fail("APP_1_1_02_004");
        stub.Fail("APP_1_1_02_005");
        await Assert.ThrowsAsync<CloudError>(() => client.Poll(default));
        Assert.Equal("session_expired", client.Auth.State);
        Assert.Equal("session_displaced", client.Auth.ErrorCode);
        Assert.Equal(duringRefresh ? 3 : 2, stub.Requests.Count);
        Assert.Null(store.Load().ReloginRetryAfter);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public async Task SilentLoginCooldownSurvivesRestart(int minutes)
    {
        await Login();
        RejectRefresh();
        stub.Ok(new { token = "NEW", refreshToken = "NEW_REFRESH", emailVerify = false });
        stub.Ok(Fleet);
        stub.Ok(Condition);
        await TrustedClient().Poll(default);
        Assert.Equal(time.GetUtcNow().AddMinutes(10), store.Load().ReloginRetryAfter);
        time.Advance(TimeSpan.FromMinutes(minutes));
        var restarted = TrustedClient();
        RejectRefresh();
        if (minutes < 10)
        {
            await Assert.ThrowsAsync<CloudError>(() => restarted.Poll(default));
            Assert.Equal("session_expired", restarted.Auth.State);
            Assert.Equal(8, stub.Requests.Count);
        }
        else
        {
            stub.Ok(new { token = "NEXT", refreshToken = "NEXT_REFRESH", emailVerify = false });
            stub.Ok(Fleet);
            stub.Ok(Condition);
            await restarted.Poll(default);
            Assert.Equal("NEXT", store.Load().Token);
        }
    }

    [Theory]
    [InlineData(true, "session_displaced")]
    [InlineData(false, "credentials_rejected")]
    public async Task SessionRejectionIsTerminalEvenAfterRestart(bool displaced, string reason)
    {
        await Login();
        stub.Fail(displaced ? "APP_1_1_02_005" : "APP_1_1_02_004");
        if (!displaced) stub.Fail("DENIED");
        await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default));
        var restored = new MazdaClient(http, http, store, time);
        Assert.Equal("session_expired", restored.Auth.State);
        Assert.Equal(reason, restored.Auth.ErrorCode);
        await Assert.ThrowsAsync<CloudError>(() => restored.Poll(default));
        Assert.Equal(displaced ? 2 : 3, stub.Requests.Count);
    }

    [Fact]
    public async Task CooldownCoversAllRequestsAndTimesOutWithoutRelogin()
    {
        await Login();
        stub.Responses.Enqueue(() => new(HttpStatusCode.TooManyRequests)
        { Headers = { RetryAfter = new(TimeSpan.FromMinutes(42)) } });
        await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default));
        time.Advance(TimeSpan.FromMinutes(41));
        await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default));
        Assert.Equal(2, stub.Requests.Count);
        time.Advance(TimeSpan.FromMinutes(1));
        stub.Responses.Enqueue(() => throw new TaskCanceledException());
        Assert.Equal("upstream_unavailable", (await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default))).Code);
        Assert.Equal("authenticated", cloud.Auth.State);
        Assert.Equal(3, stub.Requests.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed-primary")]
    [InlineData("malformed-fallback")]
    [InlineData("unavailable")]
    [InlineData("timeout")]
    public async Task UnconfirmedEmptyDiscoveryPreservesLastFleet(string failure)
    {
        await Login();
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var original = await cloud.Poll(default);
        if (failure == "missing") stub.Responses.Enqueue(() => new(HttpStatusCode.NotFound));
        else if (failure == "malformed-primary") stub.Ok(new { });
        else stub.Ok(Array.Empty<object>());
        if (failure == "malformed-fallback") stub.Ok(new { });
        else if (failure == "unavailable") stub.Responses.Enqueue(() => new(HttpStatusCode.BadGateway));
        else if (failure == "timeout") stub.Responses.Enqueue(() => throw new TaskCanceledException());
        else stub.Ok(Array.Empty<object>());
        await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default));
        Assert.Same(original, cloud.Latest);
    }

    [BrokerFact]
    public async Task WorkerRetiresLastVehicleOnConfirmedEmptyFleetAndRediscoversIt()
    {
        await Login();
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge(BrokerFailureTests.Port, cloud.Execute);
        using var worker = new BridgeWorker(cloud, mqtt, time, fixture.Gate);
        stub.Ok(Fleet);
        stub.Ok(Condition);
        stub.Ok(Array.Empty<object>());
        stub.Ok(Array.Empty<object>());
        stub.Ok(Fleet);
        stub.Ok(Condition);

        using var stop = new CancellationTokenSource();
        var broker = mqtt.RunAsync(stop.Token);
        await BrokerFailureTests.WaitReady(mqtt);
        var loop = worker.Loop(stop.Token);
        async Task<TimeSpan> ScheduledDelay()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var report = JsonSerializer.SerializeToElement(worker.Report(), Contract.Json);
                var due = report.GetProperty("nextPollAt").Deserialize<DateTimeOffset?>();
                if (due > time.GetUtcNow()) return due.Value - time.GetUtcNow();
                await Task.Delay(10, timeout.Token);
            }
        }

        try
        {
            Assert.Equal(TimeSpan.FromMinutes(15), await ScheduledDelay());
            Assert.Null(worker.Reason);
            var id = Assert.Single(cloud.Latest.Vehicles).VehicleId;
            var prefix = $"mazda/v1/{id}/";
            var before = await BrokerFailureTests.Retained();
            Assert.Contains("52.11111", before[prefix + "state"]);
            Assert.True(before.ContainsKey(prefix + "availability"));

            time.Advance(TimeSpan.FromMinutes(15));
            var retry = await ScheduledDelay();
            Assert.InRange(retry.TotalMinutes, 10, 11);
            Assert.Equal("discovery_pending", worker.Reason);
            Assert.Empty(cloud.Latest.Vehicles);
            Assert.Empty(cloud.Latest.States);
            Assert.Empty(mqtt.States);
            var empty = await BrokerFailureTests.Retained();
            Assert.False(empty.ContainsKey(prefix + "state"));
            Assert.False(empty.ContainsKey(prefix + "availability"));
            Assert.Empty(JsonSerializer.Deserialize<JsonElement>(empty["mazda/v1/bridges/home/manifest"])
                .GetProperty("vehicles").EnumerateArray());
            var count = stub.Requests.Count;
            await Assert.ThrowsAsync<FormatException>(() => cloud.Execute(new(id, Guid.NewGuid(), "refresh"),
                () => Task.CompletedTask, default));
            Assert.Equal(count, stub.Requests.Count);

            time.Advance(retry);
            Assert.Equal(TimeSpan.FromMinutes(15), await ScheduledDelay());
            Assert.Null(worker.Reason);
            var restored = Assert.Single(cloud.Latest.Vehicles);
            Assert.Equal(id, restored.VehicleId);
            Assert.Contains("refresh", restored.Capabilities.Commands);
            var fresh = await BrokerFailureTests.Retained();
            Assert.True(fresh.ContainsKey(prefix + "state"));
            Assert.Contains("\"apiReachable\":true", fresh[prefix + "availability"]);
            Assert.Equal(1, cloud.Auth.Logins);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(loop, broker).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task EmptyFleetAndTransientDiscoveryKeepRetryingBeyondFiveFailures()
    {
        await Login();
        for (int i = 1; i <= 8; i++)
        {
            if (i % 2 == 0)
            {
                stub.Ok(Array.Empty<object>());
                stub.Ok(Array.Empty<object>());
                Assert.Empty((await cloud.Poll(default)).Vehicles);
            }
            else
            {
                stub.Responses.Enqueue(() => new(HttpStatusCode.BadGateway));
                await Assert.ThrowsAsync<CloudError>(() => cloud.Poll(default));
            }
            var delay = BridgeWorker.Backoff(i);
            var expected = Math.Min(60, 10 << (i - 1));
            Assert.InRange(delay.TotalMinutes, expected, expected + 1);
            time.Advance(delay);
        }
        stub.Ok(Fleet);
        stub.Ok(Condition);
        Assert.Single((await cloud.Poll(default)).Vehicles);
        Assert.Equal(1, cloud.Auth.Logins);
    }

    [Theory]
    [InlineData("unlock", "control/doors", "open=true&rcToken=RC&seriralNo=ABC&vehicleId=987654321")]
    [InlineData("charge-limit", "charge/percentage", "chargePercentageMax=75&seriralNo=ABC&vehicleId=987654321")]
    [InlineData("refresh", "control/condition-inquiry", "seriralNo=ABC&vehicleId=987654321")]
    [InlineData("climate/start", "control/air-conditioner", "enabled=true&runTime=15&seriralNo=ABC&targetTemp=215&vehicleId=987654321")]
    public async Task ControlSignatureMatchesIndependentCanonicalVector(string action, string path, string canonical)
    {
        await Login();
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var id = (await cloud.Poll(default)).Vehicles.Single().VehicleId;
        if (action == "unlock") { stub.Ok(new { retryQuantity = 3 }); stub.Ok(new { rcToken = "RC" }); }
        using var key = store.Load().OpenKey();
        var serial = WireCrypto.Encrypt(" ABC ", WireCrypto.Encode(key.ExportSubjectPublicKeyInfo()));
        Assert.Equal(76, serial.IndexOf('\n'));
        Assert.EndsWith("\n", serial);
        stub.Ok(serial);
        stub.Ok(new { commandId = "cloud-command" });
        stub.Ok(new { resultCode = 1201 });
        stub.Ok(Condition);
        var accepted = 0;
        await cloud.Execute(new(id, Guid.NewGuid(), action, 21.5, false, 75), () => { accepted++; return Task.CompletedTask; }, default);
        Assert.Equal(1, accepted);
        var submit = Assert.Single(stub.Requests, r => r.Path.EndsWith(path));
        var sign = JsonDocument.Parse(submit.Body).RootElement.GetProperty("sign").GetString();
        Assert.True(key.VerifyData(Encoding.UTF8.GetBytes(canonical), Convert.FromBase64String(sign!),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.DoesNotContain("012345", string.Join("", stub.Requests.Select(r => r.Body)));
    }

    [Fact]
    public async Task WorkerRecoversAfterEightFailuresAndOnlyRequestsCachedConditions()
    {
        await Login();
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge();
        using var worker = new BridgeWorker(cloud, mqtt, time, fixture.Gate);
        using var cts = new CancellationTokenSource();
        for (int i = 0; i < 8; i++) stub.Responses.Enqueue(() => new(HttpStatusCode.ServiceUnavailable));
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var loop = worker.Loop(cts.Token);
        try
        {
            for (int i = 0; i <= 8; i++)
            {
                var now = time.GetUtcNow();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                DateTimeOffset? due;
                do
                {
                    await Task.Delay(5, deadline.Token);
                    due = JsonSerializer.SerializeToElement(worker.Report(), Contract.Json)
                        .GetProperty("nextPollAt").Deserialize<DateTimeOffset?>();
                } while (due == null || due <= now);
                if (i == 8)
                {
                    Assert.Equal(TimeSpan.FromMinutes(15), due - now);
                    Assert.Single(mqtt.States);
                    Assert.DoesNotContain(stub.Requests, r => r.Path.Contains("control"));
                    break;
                }
                var minimum = Math.Min(60, 10 << i);
                Assert.InRange((due.Value - now).TotalMinutes, minimum, minimum + 1);
                time.Advance(due.Value - now);
            }
        }
        finally
        {
            await cts.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredSubmitRotatesTokenWithoutReplayingControl(bool trustedLogin)
    {
        await Login();
        var client = trustedLogin ? TrustedClient() : cloud;
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var id = (await client.Poll(default)).Vehicles.Single().VehicleId;
        using var key = store.Load().OpenKey();
        stub.Ok(WireCrypto.Encrypt("ABC", WireCrypto.Encode(key.ExportSubjectPublicKeyInfo())));
        stub.Fail("APP_1_1_02_004");
        if (trustedLogin) stub.Fail("DENIED");
        stub.Ok(new { token = "ROTATED", refreshToken = "NEW_REFRESH", emailVerify = false });
        await Assert.ThrowsAsync<CloudError>(() => client.Execute(new(id, Guid.NewGuid(), "refresh"),
            () => throw new InvalidOperationException(), default));
        Assert.Single(stub.Requests, r => r.Path.EndsWith("condition-inquiry"));
        Assert.Equal("ROTATED", store.Load().Token);
    }

    [Fact]
    public async Task DefrostIsASeparateSignedOperationWithOneAcceptance()
    {
        await Login();
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var id = (await cloud.Poll(default)).Vehicles.Single().VehicleId;
        using var key = store.Load().OpenKey();
        foreach (var serial in new[] { "AIR", "DEFROST" })
        {
            stub.Ok(WireCrypto.Encrypt(serial, WireCrypto.Encode(key.ExportSubjectPublicKeyInfo())));
            stub.Ok(new { commandId = serial });
            stub.Ok(new { resultCode = 0 });
        }
        stub.Ok(Condition);
        var accepted = 0;
        await cloud.Execute(new(id, Guid.NewGuid(), "climate/start", 23, true), () => { accepted++; return Task.CompletedTask; }, default);
        Assert.Equal(1, accepted);
        var submit = Assert.Single(stub.Requests, r => r.Path.EndsWith("control/defrost"));
        Assert.Contains("\"enabled\":true", submit.Body);
        Assert.Contains("\"seriralNo\":\"DEFROST\"", submit.Body);
    }

    [BrokerFact]
    public async Task CommandDisplacementImmediatelyRevokesControlsAndRequiresFreshDiscovery()
    {
        await Login();
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge(BrokerFailureTests.Port, cloud.Execute);
        using var worker = new BridgeWorker(cloud, mqtt, time, fixture.Gate);
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var snapshot = await cloud.Poll(default);
        var id = snapshot.Vehicles.Single().VehicleId;
        await mqtt.UpdateSnapshotAsync(snapshot, default);
        using var stop = new CancellationTokenSource();
        var run = mqtt.RunAsync(stop.Token);
        try
        {
            await BrokerFailureTests.WaitReady(mqtt);
            var command = new VehicleCommand(id, Guid.NewGuid(), "refresh");
            stub.Fail("APP_1_1_02_005");
            await Assert.ThrowsAsync<CloudError>(() => cloud.Execute(command, () => Task.CompletedTask, default));
            Assert.Equal("session_expired", worker.Reason);
            var retained = await BrokerFailureTests.Retained();
            Assert.Equal("{\"apiReachable\":false,\"dataFreshness\":\"stale\"}", retained[$"mazda/v1/{id}/availability"]);
            Assert.Empty(JsonSerializer.Deserialize<JsonElement>(retained["mazda/v1/bridges/home/manifest"])
                .GetProperty("vehicles")[0].GetProperty("capabilities").GetProperty("commands").EnumerateArray());
            time.Advance(TimeSpan.FromHours(1));
            Assert.Single(stub.Requests, r => r.Path.EndsWith("email-pass-in/v2"));
            await Login();
            Assert.Equal("discovery_pending", worker.Reason);
            var count = stub.Requests.Count;
            await Assert.ThrowsAsync<FormatException>(() => cloud.Execute(command, () => Task.CompletedTask, default));
            Assert.Equal(count, stub.Requests.Count);
            stub.Ok(Fleet);
            stub.Ok(Condition);
            var refreshed = await cloud.Poll(default);
            Assert.Contains("refresh", refreshed.Vehicles.Single().Capabilities.Commands);
            await mqtt.UpdateSnapshotAsync(refreshed, default);
            Assert.Contains("\"apiReachable\":true", (await BrokerFailureTests.Retained())[$"mazda/v1/{id}/availability"]);
        }
        finally { await stop.CancelAsync(); await run; }
    }

    [BrokerFact]
    public async Task PartialCommandObservationRevokesDefrostInCloudAndRetainedManifest()
    {
        await Login();
        stub.Ok(Fleet);
        stub.Ok(Condition);
        var initial = await cloud.Poll(default);
        var id = initial.Vehicles.Single().VehicleId;
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge(BrokerFailureTests.Port);
        await mqtt.UpdateSnapshotAsync(initial, default);
        using var key = store.Load().OpenKey();
        stub.Ok(WireCrypto.Encrypt("ABC", WireCrypto.Encode(key.ExportSubjectPublicKeyInfo())));
        stub.Ok(new { commandId = "accepted" });
        stub.Ok(new { resultCode = 0 });
        stub.Ok(new { hvac = new { acStatus = 1, remoteTemp = 220 } });
        var partial = await cloud.Execute(new(id, Guid.NewGuid(), "refresh"), () => Task.CompletedTask, default);
        await mqtt.PublishObservedStateAsync(partial!, default);
        var caps = cloud.Latest.Vehicles.Single().Capabilities;
        Assert.False(caps.Climate!.SupportsDefrost);
        Assert.DoesNotContain("lock", caps.Commands);
        Assert.DoesNotContain("charge-limit", caps.Commands);
        var count = stub.Requests.Count;
        foreach (var preset in new[] { true, false })
            await Assert.ThrowsAsync<FormatException>(() => cloud.Execute(new(id, Guid.NewGuid(), "climate/start", 22, preset),
                () => Task.CompletedTask, default));
        Assert.Equal(count, stub.Requests.Count);
        using var stop = new CancellationTokenSource();
        var run = mqtt.RunAsync(stop.Token);
        try
        {
            await BrokerFailureTests.WaitReady(mqtt);
            var manifest = (await BrokerFailureTests.Retained())["mazda/v1/bridges/home/manifest"];
            var retained = JsonSerializer.Deserialize<JsonElement>(manifest).GetProperty("vehicles")[0]
                .GetProperty("capabilities").Deserialize<VehicleCapabilities>(Contract.Json)!;
            Assert.Equal(caps.Commands, retained.Commands);
            Assert.False(retained.Climate!.SupportsDefrost);
            stub.Ok(WireCrypto.Encrypt("DEF", WireCrypto.Encode(key.ExportSubjectPublicKeyInfo())));
            stub.Ok(new { commandId = "second" });
            stub.Ok(new { resultCode = 0 });
            stub.Ok(Condition);
            var complete = await cloud.Execute(new(id, Guid.NewGuid(), "refresh"), () => Task.CompletedTask, default);
            await mqtt.PublishObservedStateAsync(complete!, default);
            Assert.True(cloud.Latest.Vehicles.Single().Capabilities.Climate!.SupportsDefrost);
            var restored = (await BrokerFailureTests.Retained())["mazda/v1/bridges/home/manifest"];
            Assert.Contains("\"supportsDefrost\":true", restored);
        }
        finally { await stop.CancelAsync(); await run; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatusAndBootstrapRoutesAreJsonOnlyAndRedacted(bool enabled)
    {
        var client = new MazdaClient(http, http, store, time, enabled);
        using var fixture = new CommandFixture();
        using var mqtt = fixture.Bridge();
        using var worker = new BridgeWorker(client, mqtt, time, fixture.Gate);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        StatusPage.Map(app, worker, client);
        await app.StartAsync();
        using var web = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await web.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await web.GetAsync("/health/ready")).StatusCode);
        if (enabled)
        {
            foreach (var route in new[] { "/api/auth/request-otp", "/api/auth/verify-otp" })
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "1234" });
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await web.PostAsync(route, form)).StatusCode);
                using var foreign = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(new { code = "1234" }) };
                foreign.Headers.Add("Origin", "https://foreign.invalid");
                Assert.Equal(HttpStatusCode.Forbidden, (await web.SendAsync(foreign)).StatusCode);
                using var crossSite = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(new { code = "1234" }) };
                crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
                Assert.Equal(HttpStatusCode.Forbidden, (await web.SendAsync(crossSite)).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await web.PostAsync(route, new StringContent("[", Encoding.UTF8, "application/json"))).StatusCode);
            }
            Assert.Empty(stub.Requests);
            stub.Ok(new { token = "SECRET-ACCESS", refreshToken = "SECRET-REFRESH", emailVerify = true });
            stub.Ok(true);
            await client.Bootstrap("private@example.org", "SECRET-PASS", default);
            stub.Ok(true);
            var verified = await web.PostAsJsonAsync("/api/auth/verify-otp", new { code = " 41235 " });
            Assert.Equal("{\"state\":\"authenticated\"}", await verified.Content.ReadAsStringAsync());
            stub.Ok(Fleet);
            stub.Ok(Condition);
            await client.Poll(default);
        }
        else
        {
            foreach (var path in new[] { "request-otp", "verify-otp" })
            {
                var response = await web.PostAsync("/api/auth/" + path, null);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal("{\"errorCode\":\"http_otp_disabled\"}", await response.Content.ReadAsStringAsync());
            }
            Assert.Empty(stub.Requests);
        }
        var status = await web.GetAsync("/api/status");
        Assert.True(status.Headers.CacheControl!.NoStore);
        Assert.Equal("application/json", status.Content.Headers.ContentType!.MediaType);
        var json = await status.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private@example.org", json);
        Assert.DoesNotContain("SECRET", json);
        Assert.DoesNotContain("latitude", json);
        Assert.DoesNotContain("987654321", json);
        Assert.DoesNotContain("52.11111", json);
        var document = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(enabled ? 1 : 0, document.GetProperty("vehicleCount").GetInt32());
        Assert.Equal(18, document.EnumerateObject().Count());
        await app.StopAsync();
    }

    public void Dispose()
    {
        http.Dispose();
        store.Dispose();
        Directory.Delete(directory, true);
    }

    private sealed class Stub : HttpMessageHandler
    {
        internal readonly List<string> DeviceIds = [];
        internal readonly Queue<Func<HttpResponseMessage>> Responses = new();
        internal readonly List<(string Path, string Body, string? Token)> Requests = [];
        internal void Ok(object data) => Responses.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        internal void Fail(string code) => Responses.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = false, code }) });
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            Assert.Equal("cma-m.iov.changanauto.com.de", request.RequestUri!.Host);
            Assert.Equal("cma", request.Headers.GetValues("appid").Single());
            Assert.False(request.Headers.Contains("X-Tsp-User-Token"));
            DeviceIds.Add(request.Headers.GetValues("deviceid").Single());
            Requests.Add((request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(ct),
                request.Headers.TryGetValues("authorization", out var tokens) ? tokens.Single() : null));
            return Responses.Dequeue()();
        }
    }
}
