using MazdaBridge.Mazda;
using System.Text.Json;

namespace MazdaBridge.Hosting;

internal sealed class PrivateStore : IDisposable
{
    private readonly FileStream lease;
    private readonly string path;
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal PrivateStore(string directory)
    {
        if (OperatingSystem.IsWindows()) throw new IOException();
        directory = Path.GetFullPath(directory);
        if (directory == "/" || new DirectoryInfo(directory).LinkTarget != null) throw new IOException();
        Directory.CreateDirectory(directory, Owner | UnixFileMode.UserExecute);
        File.SetUnixFileMode(directory, Owner | UnixFileMode.UserExecute);
        lease = new(Path.Combine(directory, "bridge.lock"), new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = Owner
        });
        path = Path.Combine(directory, "session.json");
    }

    internal Session Load()
    {
        try { return JsonSerializer.Deserialize<Session>(File.ReadAllBytes(path)) ?? throw new IOException(); }
        catch (FileNotFoundException) { return new(); }
    }

    internal void Save(Session session) => WriteAtomic(path, session);

    internal static void WriteAtomic<T>(string path, T value)
    {
        if (OperatingSystem.IsWindows()) throw new IOException();
        var temp = path + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = Owner
            }))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public void Dispose() => lease.Dispose();
}
