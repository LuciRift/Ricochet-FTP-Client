using System.Collections.Concurrent;
using System.Diagnostics;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Editing;

public enum EditEventKind
{
    Opened,
    Uploaded,
    Failed,
}

public sealed record EditEvent(EditEventKind Kind, Site Site, string RemotePath, string? Message = null);

/// <summary>
/// "Edit" on a remote file: download it, open it in the file's usual app, and
/// upload it again every time it is saved.
/// </summary>
/// <remarks>
/// <para>
/// Editors save in different ways (write in place, write a temp file and
/// rename, write twice), so changes are debounced: the upload starts 800 ms
/// after the last change. If the editor still has the file locked, the
/// upload waits and tries again.
/// </para>
/// <para>
/// Each open file has its own folder under the edit cache, named for the site
/// and remote path, so two files called index.html on two servers never
/// collide.
/// </para>
/// </remarks>
public sealed class RemoteEditor(ConnectionPool pool, string cacheRoot) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public event Action<EditEvent>? Activity;

    /// <summary>Opens a remote file for editing and returns the local copy's path.</summary>
    public async Task<string> OpenAsync(Site site, string remotePath, CancellationToken cancel)
    {
        var key = $"{site.Id:N}|{remotePath}";
        if (_sessions.TryGetValue(key, out var existing))
        {
            Launch(existing.LocalPath);
            return existing.LocalPath;
        }

        var folder = Path.Combine(cacheRoot, site.Id.ToString("N")[..8], Hash(remotePath));
        Directory.CreateDirectory(folder);
        var local = Path.Combine(folder, Transfers.TransferQueue.LocalSafe(RemotePath.Name(remotePath)));

        var fs = await pool.RentAsync(site, cancel).ConfigureAwait(false);
        try
        {
            await using (var stream = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                await fs.DownloadAsync(remotePath, stream, 0, null, cancel).ConfigureAwait(false);
            }
            pool.Return(site, fs);
        }
        catch
        {
            await ConnectionPool.DiscardAsync(fs).ConfigureAwait(false);
            throw;
        }

        var session = new Session(this, site, remotePath, local);
        _sessions[key] = session;
        Launch(local);
        Activity?.Invoke(new EditEvent(EditEventKind.Opened, site, remotePath));
        Log.Info($"Editing {remotePath} on {site.Name}");
        return local;
    }

    public int OpenCount => _sessions.Count;

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values) await session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
    }

    private static void Launch(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private static string Hash(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..12];

    private async Task UploadAsync(Session session)
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                await using var stream = new FileStream(session.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var fs = await pool.RentAsync(session.Site, CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await fs.UploadAsync(stream, session.RemotePath, resume: false, null, CancellationToken.None).ConfigureAwait(false);
                    pool.Return(session.Site, fs);
                }
                catch
                {
                    await ConnectionPool.DiscardAsync(fs).ConfigureAwait(false);
                    throw;
                }
                Activity?.Invoke(new EditEvent(EditEventKind.Uploaded, session.Site, session.RemotePath));
                Log.Info($"Saved {session.RemotePath} back to {session.Site.Name}");
                return;
            }
            catch (IOException) when (attempt < 6)
            {
                // Usually the editor still holding the file. Wait and try again.
                await Task.Delay(500 * attempt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Activity?.Invoke(new EditEvent(EditEventKind.Failed, session.Site, session.RemotePath, ex.Message));
                Log.Error($"Couldn't save {session.RemotePath} back to {session.Site.Name}: {ex.Message}");
                return;
            }
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly RemoteEditor _owner;
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _debounce;
        private readonly SemaphoreSlim _uploading = new(1, 1);
        private DateTime _lastWrite;

        public Session(RemoteEditor owner, Site site, string remotePath, string localPath)
        {
            _owner = owner;
            Site = site;
            RemotePath = remotePath;
            LocalPath = localPath;
            _lastWrite = File.GetLastWriteTimeUtc(localPath);
            _debounce = new Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(localPath)!, Path.GetFileName(localPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => Poke();
            _watcher.Created += (_, _) => Poke();
            _watcher.Renamed += (_, _) => Poke();
        }

        public Site Site { get; }

        public string RemotePath { get; }

        public string LocalPath { get; }

        private void Poke() => _debounce.Change(800, Timeout.Infinite);

        private async Task FlushAsync()
        {
            await _uploading.WaitAsync().ConfigureAwait(false);
            try
            {
                var stamp = File.GetLastWriteTimeUtc(LocalPath);
                // Some editors touch the file on open without changing it.
                if (stamp == _lastWrite) return;
                _lastWrite = stamp;
                await _owner.UploadAsync(this).ConfigureAwait(false);
            }
            finally
            {
                _uploading.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _watcher.Dispose();
            await _debounce.DisposeAsync().ConfigureAwait(false);
        }
    }
}
