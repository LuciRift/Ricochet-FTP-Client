using System.Collections.Concurrent;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// Connected file systems kept for reuse, one per transfer worker.
/// </summary>
/// <remarks>
/// Logging in is often the slowest part of moving a small file, so a worker
/// hands its connection back when it finishes and the next transfer to the
/// same site picks it up. Connections idle for more than two minutes are
/// closed by <see cref="TrimAsync"/>, because many servers drop them anyway.
/// </remarks>
public sealed class ConnectionPool(IRemoteFileSystemFactory factory) : IAsyncDisposable
{
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<Guid, ConcurrentBag<(IRemoteFileSystem Fs, DateTimeOffset Since)>> _idle = new();

    public async Task<IRemoteFileSystem> RentAsync(Site site, CancellationToken cancel)
    {
        if (_idle.TryGetValue(site.Id, out var bag))
        {
            while (bag.TryTake(out var entry))
            {
                if (entry.Fs.IsConnected) return entry.Fs;
                await entry.Fs.DisposeAsync().ConfigureAwait(false);
            }
        }

        var fs = factory.Create(site);
        try
        {
            await fs.ConnectAsync(cancel).ConfigureAwait(false);
            return fs;
        }
        catch
        {
            await fs.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Return(Site site, IRemoteFileSystem fs)
    {
        if (!fs.IsConnected)
        {
            _ = fs.DisposeAsync();
            return;
        }
        _idle.GetOrAdd(site.Id, _ => []).Add((fs, DateTimeOffset.Now));
    }

    /// <summary>Closes a connection that failed mid-transfer rather than
    /// handing it to the next one.</summary>
    public static async Task DiscardAsync(IRemoteFileSystem fs)
    {
        try
        {
            await fs.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // It is being thrown away because it is broken.
        }
    }

    public async Task TrimAsync()
    {
        var now = DateTimeOffset.Now;
        foreach (var (id, bag) in _idle)
        {
            var keep = new List<(IRemoteFileSystem, DateTimeOffset)>();
            while (bag.TryTake(out var entry))
            {
                if (now - entry.Since > IdleLimit || !entry.Fs.IsConnected) await DiscardAsync(entry.Fs).ConfigureAwait(false);
                else keep.Add(entry);
            }
            foreach (var entry in keep) bag.Add(entry);
        }
    }

    /// <summary>Drops every idle connection to one site, after its details change.</summary>
    public async Task ForgetAsync(Guid siteId)
    {
        if (_idle.TryRemove(siteId, out var bag))
        {
            while (bag.TryTake(out var entry)) await DiscardAsync(entry.Fs).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _idle.Keys.ToList()) await ForgetAsync(id).ConfigureAwait(false);
    }
}
