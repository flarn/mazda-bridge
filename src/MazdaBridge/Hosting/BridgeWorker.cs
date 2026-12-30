using MazdaBridge.Mazda;
using MazdaBridge.Mqtt;

namespace MazdaBridge.Hosting;

internal sealed class BridgeWorker : BackgroundService
{
    private readonly MazdaClient cloud;
    private readonly MqttBridge mqtt;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim backendGate;
    private readonly DateTimeOffset started;

    public BridgeWorker(MazdaClient cloud, MqttBridge mqtt, TimeProvider time, SemaphoreSlim backendGate)
    {
        this.cloud = cloud;
        this.mqtt = mqtt;
        this.time = time;
        this.backendGate = backendGate;
        started = time.GetUtcNow();
        cloud.SessionExpired = async () =>
        {
            stale = true;
            discovered = false;
            Interlocked.Exchange(ref next, 0);
            await mqtt.SessionExpiredAsync();
        };
    }
    private readonly SemaphoreSlim signal = new(0);
    private volatile bool discovered;
    private volatile bool stale;
    private long next;
    internal string? Reason => cloud.Auth.State != "authenticated" ? cloud.Auth.State :
        !discovered ? "discovery_pending" : !mqtt.IsConnected ? "mqtt_disconnected" : null;

    internal void Wake()
    {
        discovered = false;
        signal.Release();
    }
    internal object Report() => cloud.Stats.Report(started, time.GetUtcNow(), mqtt.IsConnected,
        Interlocked.Read(ref next) is > 0 and long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null,
        cloud.Auth, discovered && cloud.Controls && cloud.Auth.State == "authenticated", cloud.Latest, mqtt.LastCommands, stale || cloud.Auth.State != "authenticated");
    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromMinutes(Math.Min(60, 10 * Math.Pow(2, Math.Clamp(failures - 1, 0, 3))) + Random.Shared.NextDouble());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var broker = mqtt.RunAsync(cts.Token);
        var poll = Loop(cts.Token);
        await Task.WhenAny(broker, poll);
        await cts.CancelAsync();
        await Task.WhenAll(broker, poll);
    }

    internal async Task Loop(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            if (cloud.Auth.State != "authenticated")
            {
                Interlocked.Exchange(ref next, 0);
                await signal.WaitAsync(ct);
                continue;
            }
            var delay = TimeSpan.FromMinutes(15);
            await backendGate.WaitAsync(ct);
            try
            {
                var snapshot = await cloud.Poll(ct);
                if (snapshot.Vehicles.Count == 0) discovered = false;
                await mqtt.UpdateSnapshotAsync(snapshot, ct);
                discovered = snapshot.Vehicles.Count > 0;
                stale = false;
                if (discovered) failures = 0;
                else delay = Backoff(++failures);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                stale = true;
                await mqtt.ApiFailedAsync(ct);
                delay = Backoff(++failures);
            }
            finally { backendGate.Release(); }
            if (cloud.Auth.State != "authenticated") continue;
            var now = time.GetUtcNow();
            if (cloud.Cooldown is { } until && until > now + delay) delay = until - now;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timer = Task.Delay(delay, time, wait.Token);
            Interlocked.Exchange(ref next, (now + delay).UtcTicks);
            await Task.WhenAny(timer, signal.WaitAsync(wait.Token));
            await wait.CancelAsync();
        }
    }
}
