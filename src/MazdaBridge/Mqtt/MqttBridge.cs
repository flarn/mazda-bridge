using System.Buffers;
using System.Text;
using System.Threading.Channels;
using MazdaBridge.Domain;
using MazdaBridge.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace MazdaBridge.Mqtt;

internal sealed class MqttBridge : IDisposable
{
    private readonly BridgeOptions options;
    private readonly ILogger<MqttBridge> logger;
    private readonly TimeProvider time;
    private readonly CommandProcessor commands;
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    private readonly SemaphoreSlim publishing = new(1, 1);
    private readonly Dictionary<string, string> retained = [];
    private readonly Dictionary<string, VehicleMetadata> vehicles = [];
    private readonly Dictionary<string, VehicleState> states = [];
    private readonly Channel<(VehicleCommand Command, long Generation, long ReceivedAt)> incoming = Channel.CreateBounded<(VehicleCommand, long, long)>(64);
    private long generation;
    private volatile bool ready;
    private volatile bool authInvalid;
    private readonly RetainedFleet fleet;
    private string BridgeTopic => $"{Contract.Prefix}/bridges/{options.BridgeId}";
    internal IReadOnlyDictionary<string, VehicleState> States => states;
    internal System.Collections.Concurrent.ConcurrentDictionary<string, LastCommand> LastCommands { get; } = new();
    internal bool IsConnected => ready && client.IsConnected;

    internal MqttBridge(BridgeOptions options, CommandProcessor commands, ILogger<MqttBridge> logger, TimeProvider time)
    {
        this.options = options;
        fleet = new(options.DataDirectory);
        this.commands = commands;
        this.logger = logger;
        this.time = time;
        retained[BridgeTopic + "/manifest"] = Contract.Manifest(options.BridgeId, new([], []));
        client.ApplicationMessageReceivedAsync += ReceivedAsync;
        client.DisconnectedAsync += _ =>
        {
            ready = false;
            Interlocked.Increment(ref generation);
            logger.LogInformation("MQTT disconnected");
            return Task.CompletedTask;
        };
    }

    internal async Task UpdateSnapshotAsync(BridgeSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Vehicles.Any(x => !Contract.ValidId(x.VehicleId) || string.IsNullOrWhiteSpace(x.IdentityKey)) ||
            snapshot.Vehicles.Select(x => x.VehicleId).Distinct().Count() != snapshot.Vehicles.Count ||
            snapshot.Vehicles.Select(x => x.IdentityKey).Distinct().Count() != snapshot.Vehicles.Count)
            throw new FormatException("Invalid normalized vehicle metadata");
        foreach (var state in snapshot.States)
        {
            var info = snapshot.Vehicles.SingleOrDefault(x => x.VehicleId == state.VehicleId);
            if (info is null || info.IdentityKey != state.IdentityKey) throw new FormatException("State does not match vehicle identity");
            Contract.ValidateState(state);
        }
        await publishing.WaitAsync(cancellationToken);
        try
        {
            foreach (var info in snapshot.Vehicles)
                if (vehicles.TryGetValue(info.VehicleId, out var previous) && previous.IdentityKey != info.IdentityKey)
                    throw new FormatException("Vehicle topic identity was reassigned");
            var active = snapshot.Vehicles.Select(v => v.VehicleId).ToHashSet();
            fleet.Reconcile(active);
            foreach (var oldId in vehicles.Keys.Except(active).ToArray())
            {
                retained.Remove($"{Contract.Prefix}/{oldId}/state");
                retained.Remove($"{Contract.Prefix}/{oldId}/availability");
                vehicles.Remove(oldId);
                states.Remove(oldId);
                LastCommands.TryRemove(oldId, out _);
            }
            foreach (var info in snapshot.Vehicles)
            {
                vehicles[info.VehicleId] = info;
                var freshness = snapshot.States.FirstOrDefault(x => x.VehicleId == info.VehicleId) is { } current
                    ? RequestStats.Freshness(current, time.GetUtcNow()) : "unknown";
                retained[$"{Contract.Prefix}/{info.VehicleId}/availability"] = Contract.Serialize(new VehicleAvailability(true, freshness));
            }
            retained[BridgeTopic + "/manifest"] = Contract.Manifest(options.BridgeId, snapshot);
            foreach (var state in snapshot.States) CacheState(state);
            authInvalid = false;
            await PublishCacheAsync(cancellationToken);
        }
        finally { publishing.Release(); }
    }

    internal async Task SessionExpiredAsync()
    {
        authInvalid = true;
        Interlocked.Increment(ref generation);
        await publishing.WaitAsync();
        try
        {
            foreach (var (id, info) in vehicles.ToArray())
            {
                vehicles[id] = info.Revoke();
                retained[$"{Contract.Prefix}/{id}/availability"] = Contract.Serialize(new VehicleAvailability(false, "stale"));
            }
            retained[BridgeTopic + "/manifest"] = Contract.Manifest(options.BridgeId, new(vehicles.Values.ToArray(), []));
            await PublishCacheAsync(CancellationToken.None);
        }
        finally { publishing.Release(); }
    }

    internal async Task ApiFailedAsync(CancellationToken cancellationToken, string? vehicleId = null)
    {
        await publishing.WaitAsync(cancellationToken);
        try
        {
            foreach (var id in vehicles.Keys.Where(id => vehicleId is null || id == vehicleId))
            {
                var topic = $"{Contract.Prefix}/{id}/availability";
                retained[topic] = Contract.Serialize(new VehicleAvailability(false, "stale"));
                await PublishIfConnectedAsync(topic, retained[topic], true, cancellationToken);
            }
        }
        finally { publishing.Release(); }
    }

    internal async Task PublishObservedStateAsync(VehicleState state, CancellationToken cancellationToken)
    {
        Contract.ValidateState(state);
        await publishing.WaitAsync(cancellationToken);
        try
        {
            if (authInvalid) return;
            var info = vehicles[state.VehicleId];
            using var document = System.Text.Json.JsonDocument.Parse(Contract.Serialize(state));
            var fields = document.RootElement.EnumerateObject()
                .Where(p => p.Value.ValueKind != System.Text.Json.JsonValueKind.Null &&
                    p.Name is not ("vehicleId" or "identityKey" or "bridgeUpdatedAt"))
                .Select(p => p.Name).Union(info.Capabilities.StateFields).ToArray();
            CacheState(state);
            vehicles[state.VehicleId] = info.Observe(state, fields);
            retained[$"{Contract.Prefix}/{state.VehicleId}/availability"] = Contract.Serialize(new VehicleAvailability(true, RequestStats.Freshness(state, time.GetUtcNow())));
            retained[BridgeTopic + "/manifest"] = Contract.Manifest(options.BridgeId, new(vehicles.Values.ToArray(), states.Values.ToArray()));
            await PublishCacheAsync(cancellationToken);
        }
        finally { publishing.Release(); }
    }

    private void CacheState(VehicleState state)
    {
        if (!vehicles.TryGetValue(state.VehicleId, out var vehicle) || vehicle.IdentityKey != state.IdentityKey)
            throw new FormatException("State does not match vehicle identity");
        Contract.ValidateState(state);
        states[state.VehicleId] = state;
        retained[$"{Contract.Prefix}/{state.VehicleId}/state"] = Contract.Serialize(state);
    }

    private Task ReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        if (args.ApplicationMessage.Retain)
        {
            logger.LogWarning("Retained control rejected");
            return Task.CompletedTask;
        }
        try
        {
            if (args.ApplicationMessage.Payload.Length > 4096) throw new FormatException("Command payload too large");
            var command = Contract.ParseCommand(args.ApplicationMessage.Topic, args.ApplicationMessage.Payload.ToArray());
            if (authInvalid || !ready || !incoming.Writer.TryWrite((command, Interlocked.Read(ref generation), time.GetTimestamp())))
                logger.LogWarning("Command not queued: bridge disconnected or command queue full");
        }
        catch (FormatException) { logger.LogWarning("Malformed MQTT command rejected"); }
        return Task.CompletedTask;
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        var processing = ProcessCommandsAsync(cancellationToken);
        var mqttOptions = new MqttClientOptionsBuilder().WithClientId("mazda-bridge-" + options.BridgeId)
            .WithTcpServer(options.Host, options.Port).WithCleanSession()
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithTimeout(TimeSpan.FromSeconds(10)).WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithWillTopic(BridgeTopic + "/availability").WithWillPayload("offline")
            .WithWillRetain().WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (options.Username is not null) mqttOptions.WithCredentials(options.Username, options.Password);
        if (options.Tls) mqttOptions.WithTlsOptions(tls => tls.UseTls());
        var failures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await client.ConnectAsync(mqttOptions.Build(), cancellationToken);
                    var subscription = await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                        .WithTopicFilter(filter => filter.WithTopic($"{Contract.Prefix}/+/command/#")
                            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainAsPublished())
                        .Build(), cancellationToken);
                    if (subscription.Items.Count != 1 || subscription.Items.Single().ResultCode != MqttClientSubscribeResultCode.GrantedQoS1)
                        throw new IOException("Command subscription was not granted at QoS 1");
                    await publishing.WaitAsync(cancellationToken);
                    try
                    {
                        if (!await PublishCacheAsync(cancellationToken)) throw new IOException("Cache publication failed");
                        if (!await PublishIfConnectedAsync(BridgeTopic + "/availability", "online", true, cancellationToken))
                            throw new IOException("Bridge availability was not acknowledged");
                        ready = client.IsConnected;
                    }
                    finally { publishing.Release(); }
                    failures = 0;
                    logger.LogInformation("MQTT connected");
                    while (client.IsConnected)
                    {
                        if (processing.IsCompleted) await processing;
                        await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Never include MQTT exception text (broker credentials/URL).
                    logger.LogWarning("MQTT operation failed: {FailureType}", error.GetType().Name);
                    if (client.IsConnected) await DisconnectAsync(withWill: true);
                    if (processing.IsFaulted) throw;
                }
                ready = false;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * Math.Pow(2, Math.Min(failures++, 5)), 60)), time, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            ready = false;
            incoming.Writer.TryComplete();
            await processing;
            if (client.IsConnected)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var acknowledged = false;
                try { acknowledged = await PublishIfConnectedAsync(BridgeTopic + "/availability", "offline", true, closing.Token); }
                catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
                finally { if (client.IsConnected) await DisconnectAsync(withWill: !acknowledged); }
            }
        }
    }

    private async Task ProcessCommandsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (command, receivedGeneration, receivedAt) in incoming.Reader.ReadAllAsync(cancellationToken))
            {
                if (authInvalid || receivedGeneration != Interlocked.Read(ref generation)) continue;
                VehicleMetadata? vehicle;
                await publishing.WaitAsync(cancellationToken);
                try { vehicle = vehicles.GetValueOrDefault(command.VehicleId); }
                finally { publishing.Release(); }
                // Vehicle ids are globally unique across bridges on a broker.
                // A command owned by another bridge must receive no reply here.
                if (vehicle is null) continue;
                await commands.ProcessAsync(command, vehicle,
                    result =>
                    {
                        LastCommands[command.VehicleId] = new(result.Command, result.Status, time.GetUtcNow());
                        return PublishIfConnectedAsync($"{Contract.Prefix}/{command.VehicleId}/command-result",
                            Contract.Serialize(result), false, cancellationToken);
                    },
                    state => PublishObservedStateAsync(state, cancellationToken), cancellationToken,
                    commands.Timeout - time.GetElapsedTime(receivedAt));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task<bool> PublishCacheAsync(CancellationToken cancellationToken)
    {
        if (!client.IsConnected) return false;
        if (fleet.Pending.Count > 0)
        {
            foreach (var id in fleet.Pending)
                foreach (var suffix in new[] { "state", "availability" })
                    if (!await PublishIfConnectedAsync($"{Contract.Prefix}/{id}/{suffix}", "", true, cancellationToken)) return false;
            fleet.AcknowledgeDeletions();
        }
        foreach (var (topic, payload) in retained)
            if (!await PublishIfConnectedAsync(topic, payload, true, cancellationToken)) return false;
        return true;
    }

    private async Task<bool> PublishIfConnectedAsync(string topic, string payload, bool retain, CancellationToken cancellationToken)
    {
        if (!client.IsConnected) return false;
        try
        {
            var result = await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic)
                .WithPayload(Encoding.UTF8.GetBytes(payload)).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainFlag(retain).Build(), cancellationToken);
            if (!result.IsSuccess) throw new IOException("Broker rejected publication");
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("MQTT publish failed: {FailureType}; retained data will replay after reconnect", error.GetType().Name);
            ready = false;
            await DisconnectAsync(withWill: true);
            return false;
        }
    }

    private async Task DisconnectAsync(bool withWill)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await client.DisconnectAsync(new MqttClientDisconnectOptions
            {
                Reason = withWill ? MqttClientDisconnectOptionsReason.DisconnectWithWillMessage : MqttClientDisconnectOptionsReason.NormalDisconnection
            }, timeout.Token);
        }
        catch (Exception error) { logger.LogWarning("MQTT disconnect failed: {FailureType}", error.GetType().Name); }
    }

    public void Dispose() { client.Dispose(); publishing.Dispose(); }
}
