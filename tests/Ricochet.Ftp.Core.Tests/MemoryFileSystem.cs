using System.Collections.Concurrent;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Tests;

/// <summary>A server in memory, shared by every connection to it.</summary>
public sealed class MemoryServer
{
    public ConcurrentDictionary<string, (byte[] Data, DateTimeOffset Modified)> Files { get; } = new();

    public ConcurrentDictionary<string, bool> Folders { get; } = new(new[] { new KeyValuePair<string, bool>("/", true) });

    public RemoteCapabilities Capabilities { get; set; } =
        RemoteCapabilities.ResumeDownload | RemoteCapabilities.ResumeUpload | RemoteCapabilities.SetModified;

    /// <summary>Fail this many upload/download calls with an IOException before succeeding.</summary>
    public int FailNextTransfers;

    /// <summary>Delay per 64 KB chunk, so tests can pause mid-transfer.</summary>
    public TimeSpan ChunkDelay { get; set; } = TimeSpan.Zero;

    public int Connections;

    public void AddFile(string path, byte[] data, DateTimeOffset? modified = null)
    {
        var normal = RemotePath.Normalize(path);
        Files[normal] = (data, modified ?? DateTimeOffset.UtcNow);
        var parent = RemotePath.Parent(normal);
        while (true)
        {
            Folders[parent] = true;
            if (parent == "/") break;
            parent = RemotePath.Parent(parent);
        }
    }
}

public sealed class MemoryFileSystem(MemoryServer server) : IRemoteFileSystem
{
    public RemoteCapabilities Capabilities => server.Capabilities;

    public bool IsConnected { get; private set; }

    public string HomePath => "/";

    public Task ConnectAsync(CancellationToken cancel)
    {
        Interlocked.Increment(ref server.Connections);
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        var entries = new List<RemoteEntry>();
        entries.AddRange(server.Folders.Keys
            .Where(f => f != "/" && RemotePath.Parent(f) == normal)
            .Select(f => new RemoteEntry(RemotePath.Name(f), f, RemoteEntryKind.Directory, 0, null)));
        entries.AddRange(server.Files
            .Where(f => RemotePath.Parent(f.Key) == normal)
            .Select(f => new RemoteEntry(RemotePath.Name(f.Key), f.Key, RemoteEntryKind.File, f.Value.Data.Length, f.Value.Modified)));
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(entries);
    }

    public Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        if (server.Files.TryGetValue(normal, out var file))
        {
            return Task.FromResult<RemoteEntry?>(new RemoteEntry(
                RemotePath.Name(normal), normal, RemoteEntryKind.File, file.Data.Length, file.Modified));
        }
        if (server.Folders.ContainsKey(normal))
        {
            return Task.FromResult<RemoteEntry?>(new RemoteEntry(RemotePath.Name(normal), normal, RemoteEntryKind.Directory, 0, null));
        }
        return Task.FromResult<RemoteEntry?>(null);
    }

    public async Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel)
    {
        MaybeFail();
        var normal = RemotePath.Normalize(path);
        var buffer = new MemoryStream();
        if (resume && server.Files.TryGetValue(normal, out var existing))
        {
            buffer.Write(existing.Data);
            source.Seek(existing.Data.Length, SeekOrigin.Begin);
        }
        await CopyAsync(source, buffer, progress, cancel);
        server.AddFile(normal, buffer.ToArray());
    }

    public async Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel)
    {
        MaybeFail();
        var data = server.Files[RemotePath.Normalize(path)].Data;
        using var source = new MemoryStream(data, (int)offset, data.Length - (int)offset);
        await CopyAsync(source, destination, progress, cancel);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        while (normal != "/")
        {
            server.Folders[normal] = true;
            normal = RemotePath.Parent(normal);
        }
        return Task.CompletedTask;
    }

    public Task DeleteFileAsync(string path, CancellationToken cancel)
    {
        server.Files.TryRemove(RemotePath.Normalize(path), out _);
        return Task.CompletedTask;
    }

    public Task DeleteDirectoryAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        foreach (var key in server.Files.Keys.Where(k => k.StartsWith(normal + "/", StringComparison.Ordinal))) server.Files.TryRemove(key, out _);
        foreach (var key in server.Folders.Keys.Where(k => k == normal || k.StartsWith(normal + "/", StringComparison.Ordinal))) server.Folders.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task RenameAsync(string from, string to, CancellationToken cancel)
    {
        if (server.Files.TryRemove(RemotePath.Normalize(from), out var file)) server.AddFile(to, file.Data, file.Modified);
        return Task.CompletedTask;
    }

    public Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        if (server.Files.TryGetValue(normal, out var file)) server.Files[normal] = (file.Data, modified);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }

    private void MaybeFail()
    {
        if (Interlocked.Decrement(ref server.FailNextTransfers) >= 0)
        {
            IsConnected = false;
            throw new IOException("Simulated dropped connection.");
        }
    }

    private async Task CopyAsync(Stream from, Stream to, IProgress<long>? progress, CancellationToken cancel)
    {
        var buffer = new byte[64 * 1024];
        long moved = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, cancel)) > 0)
        {
            if (server.ChunkDelay > TimeSpan.Zero) await Task.Delay(server.ChunkDelay, cancel);
            await to.WriteAsync(buffer.AsMemory(0, read), cancel);
            moved += read;
            progress?.Report(moved);
        }
    }
}

public sealed class MemoryFactory(MemoryServer server) : IRemoteFileSystemFactory
{
    public IRemoteFileSystem Create(Site site, string? secretOverride = null) => new MemoryFileSystem(server);
}
