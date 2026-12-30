using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MazdaBridge.Mqtt;
using MQTTnet;
using Xunit;

namespace MazdaBridge.Tests;

[Collection("Loopback broker")]
public sealed class BrokerFailureTests
{
    internal static int Port => int.Parse(Environment.GetEnvironmentVariable("MAZDA_TEST_MQTT_PORT")!);

    internal static async Task<ConcurrentDictionary<string, string>> Retained()
    {
        using var observer = new MqttClientFactory().CreateMqttClient();
        var messages = new ConcurrentDictionary<string, string>();
        var barrier = $"mazda/v1/test/{Guid.NewGuid():N}";
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        observer.ApplicationMessageReceivedAsync += args =>
        {
            var message = args.ApplicationMessage;
            if (message.Retain) messages[message.Topic] = Encoding.UTF8.GetString(message.Payload.ToArray());
            if (message.Topic == barrier) received.TrySetResult();
            return Task.CompletedTask;
        };
        await observer.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", Port).Build());
        await observer.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("mazda/v1/#").Build());
        await observer.PublishAsync(BrokerTests.Message(barrier, "end", false));
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await observer.DisconnectAsync();
        return messages;
    }

    internal static async Task WaitReady(MqttBridge bridge)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!bridge.IsConnected) await Task.Delay(10, deadline.Token);
    }

    [BrokerFact]
    public async Task RetirementWhileDisconnectedSurvivesProcessRestartAndRemovesRetainedGps()
    {
        using var fixture = new CommandFixture();
        const string prefix = "mazda/v1/example-ev/";
        using (var original = fixture.Bridge(Port))
        {
            await original.UpdateSnapshotAsync(TestVehicle.Snapshot(), default);
            using var stop = new CancellationTokenSource();
            var run = original.RunAsync(stop.Token);
            try
            {
                await WaitReady(original);
                var published = await Retained();
                Assert.Contains("latitude", published[prefix + "state"]);
                Assert.True(published.ContainsKey(prefix + "availability"));
            }
            finally { await stop.CancelAsync(); await run; }
        }
        using (var disconnected = fixture.Bridge(Port))
            await disconnected.UpdateSnapshotAsync(new([], []), default);
        Assert.Contains("example-ev", new RetainedFleet(fixture.Directory).Pending);
        if (!OperatingSystem.IsWindows())
            Assert.Equal((UnixFileMode)384, File.GetUnixFileMode(Path.Combine(fixture.Directory, "retained-fleet.json")));
        using var restarted = fixture.Bridge(Port);
        using var ending = new CancellationTokenSource();
        var reconnected = restarted.RunAsync(ending.Token);
        try
        {
            await WaitReady(restarted);
            var fresh = await Retained();
            Assert.False(fresh.ContainsKey(prefix + "state"));
            Assert.False(fresh.ContainsKey(prefix + "availability"));
            Assert.Empty(new RetainedFleet(fixture.Directory).Pending);
        }
        finally { await ending.CancelAsync(); await reconnected; }
        Assert.Equal("offline", (await Retained())["mazda/v1/bridges/home/availability"]);
    }

    [Fact]
    public void ReappearingVehicleCancelsOnlyItsOwnPendingDeletion()
    {
        using var fixture = new CommandFixture();
        var fleet = new RetainedFleet(fixture.Directory);
        fleet.Reconcile(["one", "two"]);
        fleet.Reconcile([]);
        fleet.Reconcile(["two"]);
        Assert.Equal("one", Assert.Single(new RetainedFleet(fixture.Directory).Pending));
    }

    // MQTT 5 test peer provides negative acknowledgements unavailable on the
    // anonymous Mosquitto fixture. Check wire reason 0x04, not just local state.
    [Theory]
    [InlineData(0x87)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DeniedSubscriptionOrPublicationDisconnectsWithRetainedWill(int grant)
    {
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        using var fixture = new CommandFixture();
        // Simulate an earlier process that published the vehicle before shutdown.
        new RetainedFleet(fixture.Directory).Reconcile(["example-ev"]);
        using var bridge = fixture.Bridge(((IPEndPoint)peer.LocalEndpoint).Port);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var run = bridge.RunAsync(stop.Token);
        try
        {
            using var connection = await peer.AcceptTcpClientAsync(stop.Token);
            var stream = connection.GetStream();
            async Task<byte[]> Packet(int expected)
            {
                var one = new byte[1];
                await stream.ReadExactlyAsync(one, stop.Token);
                Assert.Equal(expected, one[0] >> 4);
                var length = 0;
                for (int shift = 0; shift < 28; shift += 7)
                {
                    await stream.ReadExactlyAsync(one, stop.Token);
                    length |= (one[0] & 127) << shift;
                    if (one[0] < 128) break;
                }
                var bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, stop.Token);
                return bytes;
            }
            var connect = await Packet(1);
            Assert.Contains("offline", Encoding.UTF8.GetString(connect));
            Assert.Equal(0x24, connect[7] & 0x24);
            await stream.WriteAsync(new byte[] { 0x20, 3, 0, 0, 0 }, stop.Token);
            var subscribe = await Packet(8);
            await stream.WriteAsync(new byte[] { 0x90, 4, subscribe[0], subscribe[1], 0, (byte)grant }, stop.Token);
            if (grant == 1)
            {
                for (int i = 0; i < 2; i++)
                {
                    var publish = await Packet(3);
                    int id = 2 + BinaryPrimitives.ReadUInt16BigEndian(publish);
                    await stream.WriteAsync(new byte[] { 0x40, 2, publish[id], publish[id + 1] }, stop.Token);
                }
                await WaitReady(bridge);
                var update = bridge.UpdateSnapshotAsync(new([], []), stop.Token);
                var first = await Packet(3);
                Assert.Contains("example-ev/state", Encoding.UTF8.GetString(first));
                int firstId = 2 + BinaryPrimitives.ReadUInt16BigEndian(first);
                await stream.WriteAsync(new byte[] { 0x40, 2, first[firstId], first[firstId + 1] }, stop.Token);
                var rejected = await Packet(3);
                Assert.Contains("example-ev/availability", Encoding.UTF8.GetString(rejected));
                int offset = 2 + BinaryPrimitives.ReadUInt16BigEndian(rejected);
                await stream.WriteAsync(new byte[] { 0x40, 4, rejected[offset], rejected[offset + 1], 0x87, 0 }, stop.Token);
                await update;
                Assert.Contains("example-ev", new RetainedFleet(fixture.Directory).Pending);
            }
            var disconnect = await Packet(14);
            Assert.Equal(4, disconnect[0]);
            Assert.False(bridge.IsConnected);
        }
        finally { await stop.CancelAsync(); await run; }
    }
}
