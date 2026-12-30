using System.Text.Json;
using MazdaBridge.Hosting;

namespace MazdaBridge.Mqtt;

// Record ownership before publishing. A pending ID is safe to replay even if
// only one tombstone was acknowledged before a disconnect or process crash.
internal sealed class RetainedFleet
{
    private sealed record Index(HashSet<string> Active, HashSet<string> Pending);
    private readonly string path;
    private Index index;
    internal IReadOnlySet<string> Pending => index.Pending;

    internal RetainedFleet(string directory)
    {
        path = Path.Combine(directory, "retained-fleet.json");
        try
        {
            index = JsonSerializer.Deserialize<Index>(File.ReadAllBytes(path)) ?? throw new IOException();
            if (index.Active is null || index.Pending is null || index.Active.Overlaps(index.Pending) ||
                index.Active.Concat(index.Pending).Any(id => !Contract.ValidId(id))) throw new IOException();
        }
        catch (FileNotFoundException) { index = new([], []); }
    }

    internal void Reconcile(HashSet<string> active)
    {
        if (index.Active.SetEquals(active)) return;
        Save(new(active, index.Pending.Union(index.Active).Except(active).ToHashSet()));
    }

    internal void AcknowledgeDeletions() => Save(new(index.Active, []));

    private void Save(Index next)
    {
        PrivateStore.WriteAtomic(path, next);
        index = next;
    }
}
