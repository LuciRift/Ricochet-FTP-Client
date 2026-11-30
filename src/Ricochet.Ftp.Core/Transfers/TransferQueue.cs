using System.Net.Sockets;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Transfers;

/// <summary>
/// Moves files in the background, a few at a time.
/// </summary>
/// <remarks>
/// <para>
/// A scheduler starts up to <see cref="Parallelism"/> workers, each with its
/// own connection from the <see cref="ConnectionPool"/>. Folders are expanded
/// when a worker reaches them, not when they are queued, so dropping a huge
/// folder appears in the queue straight away.
/// </para>
/// <para>
/// Failures that look temporary (a dropped connection, a timeout, an FTP 4xx
/// reply) are retried with growing waits, resuming where the protocol
/// allows. Anything else fails at once with the reason shown on the row.
/// </para>
/// <para>
/// Events fire on worker threads. The UI marshals them itself.
/// </para>
/// </remarks>
public sealed class TransferQueue : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9)];

    private readonly ConnectionPool _pool;
    private readonly object _gate = new();
    private readonly List<TransferItem> _items = [];
    private readonly HashSet<Guid> _running = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _askGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;
    private ConflictPolicy? _remembered;
    private int _parallelism = 3;

    public TransferQueue(ConnectionPool pool)
    {
        _pool = pool;
    }

    /// <summary>Raised when an item joins the queue.</summary>
    public event Action<TransferItem>? Added;

    /// <summary>Raised when an item changes state (not on every byte).</summary>
    public event Action<TransferItem>? Changed;

    /// <summary>Raised when the last running item finishes and nothing is queued.</summary>
    public event Action? Drained;

    /// <summary>Asked when a destination exists and the policy is
    /// <see cref="ConflictPolicy.Ask"/>. Unset means skip.</summary>
    public Func<ConflictQuestion, Task<ConflictAnswer>>? AskConflict { get; set; }

    public int Parallelism
    {
        get => _parallelism;
        set
        {
            _parallelism = Math.Clamp(value, 1, 10);
            _signal.Release();
        }
    }

    public ConflictPolicy DefaultPolicy { get; set; } = ConflictPolicy.Ask;

    /// <summary>Continue a paused or retried transfer from where it stopped.</summary>
    public bool ResumeEnabled { get; set; } = true;

    public int MaxAttempts { get; set; } = 3;

    /// <summary>Waits between retries. Tests shorten them.</summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = attempt => Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];

    public IReadOnlyList<TransferItem> Items
    {
        get
        {
            lock (_gate) return _items.ToList();
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate) return _items.Count(i => i.State is TransferState.Queued or TransferState.Running);
        }
    }

    public void Start()
    {
        _loop ??= Task.Run(SchedulerAsync);
    }

    public TransferItem Enqueue(TransferRequest request) => EnqueueMany([request])[0];

    public IReadOnlyList<TransferItem> EnqueueMany(IEnumerable<TransferRequest> requests, Guid? parent = null)
    {
        var added = new List<TransferItem>();
        lock (_gate)
        {
            foreach (var request in requests)
            {
                var item = new TransferItem(
                    request.Site, request.Direction, request.LocalPath,
                    Remote.RemotePath.Normalize(request.RemotePath), request.IsDirectory, request.Size)
                {
                    Policy = request.Policy,
                    ParentId = parent,
                };
                _items.Add(item);
                added.Add(item);
            }
        }
        foreach (var item in added) Added?.Invoke(item);
        _signal.Release();
        return added;
    }

    public void Pause(TransferItem item)
    {
        lock (_gate)
        {
            if (item.State == TransferState.Queued)
            {
                item.State = TransferState.Paused;
            }
            else if (item.State == TransferState.Running)
            {
                item.PauseRequested = true;
                item.Cancel?.Cancel();
                return;
            }
            else
            {
                return;
            }
        }
        Changed?.Invoke(item);
    }

    public void Resume(TransferItem item)
    {
        lock (_gate)
        {
            if (item.State != TransferState.Paused) return;
            item.State = TransferState.Queued;
        }
        Changed?.Invoke(item);
        _signal.Release();
    }

    public void Cancel(TransferItem item)
    {
        lock (_gate)
        {
            if (item.IsFinished) return;
            if (item.State == TransferState.Running)
            {
                item.PauseRequested = false;
                item.Cancel?.Cancel();
                return;
            }
            item.State = TransferState.Cancelled;
            item.FinishedAt = DateTimeOffset.Now;
        }
        Changed?.Invoke(item);
        CheckDrained();
    }

    public void Retry(TransferItem item)
    {
        lock (_gate)
        {
            if (item.State is not (TransferState.Failed or TransferState.Cancelled)) return;
            item.State = TransferState.Queued;
            item.Error = null;
            item.Attempts = 0;
            item.FinishedAt = null;
        }
        Changed?.Invoke(item);
        _signal.Release();
    }

    public void PauseAll()
    {
        foreach (var item in Items.Where(i => i.State is TransferState.Queued or TransferState.Running)) Pause(item);
    }

    public void ResumeAll()
    {
        foreach (var item in Items.Where(i => i.State == TransferState.Paused)) Resume(item);
    }

    public void RetryFailed()
    {
        foreach (var item in Items.Where(i => i.State == TransferState.Failed)) Retry(item);
    }

    /// <summary>Removes finished rows and returns them.</summary>
    public IReadOnlyList<TransferItem> ClearFinished()
    {
        lock (_gate)
        {
            var finished = _items.Where(i => i.IsFinished).ToList();
            _items.RemoveAll(i => i.IsFinished);
            return finished;
        }
    }

    /// <summary>Finishes when nothing is queued or running. For tests and for
    /// sync, which waits for its uploads before reporting.</summary>
    public async Task WaitIdleAsync(CancellationToken cancel = default)
    {
        while (ActiveCount > 0)
        {
            await Task.Delay(50, cancel).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        lock (_gate)
        {
            foreach (var item in _items.Where(i => i.State == TransferState.Running)) item.Cancel?.Cancel();
        }
        _signal.Release();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        }
    }

    private async Task SchedulerAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            await _signal.WaitAsync(_shutdown.Token).ConfigureAwait(false);

            while (true)
            {
                TransferItem? next;
                lock (_gate)
                {
                    if (_running.Count >= _parallelism) break;
                    next = _items.FirstOrDefault(i => i.State == TransferState.Queued && !_running.Contains(i.Id));
                    if (next is null) break;
                    _running.Add(next.Id);
                    next.State = TransferState.Running;
                    next.StartedAt ??= DateTimeOffset.Now;
                    next.Cancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    next.PauseRequested = false;
                }
                Changed?.Invoke(next);
                _ = Task.Run(() => RunAsync(next));
            }
        }
    }

    private async Task RunAsync(TransferItem item)
    {
        var cancel = item.Cancel!.Token;
        IRemoteFileSystem? fs = null;
        var keepConnection = false;
        try
        {
            fs = await _pool.RentAsync(item.Site, cancel).ConfigureAwait(false);

            if (item.IsDirectory)
            {
                await ExpandAsync(fs, item, cancel).ConfigureAwait(false);
                Finish(item, TransferState.Done);
            }
            else
            {
                var outcome = item.Direction == TransferDirection.Upload
                    ? await UploadAsync(fs, item, cancel).ConfigureAwait(false)
                    : await DownloadAsync(fs, item, cancel).ConfigureAwait(false);
                Finish(item, outcome);
            }
            keepConnection = true;
        }
        catch (OperationCanceledException) when (item.PauseRequested)
        {
            Finish(item, TransferState.Paused);
        }
        catch (OperationCanceledException)
        {
            Finish(item, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            item.Attempts++;
            Log.Warn($"Transfer of {item.Name} failed (attempt {item.Attempts}): {ex.Message}");
            if (IsTransient(ex) && item.Attempts < MaxAttempts && !_shutdown.IsCancellationRequested)
            {
                item.Error = $"Retrying: {ex.Message}";
                Changed?.Invoke(item);
                try
                {
                    await Task.Delay(RetryDelay(item.Attempts), cancel).ConfigureAwait(false);
                    Finish(item, TransferState.Queued);
                }
                catch (OperationCanceledException)
                {
                    Finish(item, item.PauseRequested ? TransferState.Paused : TransferState.Cancelled);
                }
            }
            else
            {
                item.Error = Describe(ex);
                Finish(item, TransferState.Failed);
            }
        }
        finally
        {
            if (fs is not null)
            {
                // A connection interrupted mid-transfer may be left with a
                // half-read reply on it; it is safer to log in again.
                if (keepConnection) _pool.Return(item.Site, fs);
                else await ConnectionPool.DiscardAsync(fs).ConfigureAwait(false);
            }
            lock (_gate) _running.Remove(item.Id);
            _signal.Release();
            CheckDrained();
        }
    }

    private void Finish(TransferItem item, TransferState state)
    {
        lock (_gate)
        {
            item.State = state;
            item.ResetSpeed();
            item.Cancel?.Dispose();
            item.Cancel = null;
            if (state is TransferState.Done or TransferState.Skipped)
            {
                item.Error = null;
            }
            item.FinishedAt = state is TransferState.Queued or TransferState.Paused ? null : DateTimeOffset.Now;
        }
        Changed?.Invoke(item);
    }

    private void CheckDrained()
    {
        bool idle;
        lock (_gate) idle = _running.Count == 0 && !_items.Any(i => i.State == TransferState.Queued);
        if (!idle) return;
        _remembered = null;
        Drained?.Invoke();
    }

    private async Task ExpandAsync(IRemoteFileSystem fs, TransferItem item, CancellationToken cancel)
    {
        var children = new List<TransferRequest>();
        if (item.Direction == TransferDirection.Upload)
        {
            await fs.CreateDirectoryAsync(item.RemotePath, cancel).ConfigureAwait(false);
            var folder = new DirectoryInfo(item.LocalPath);
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                var remote = Remote.RemotePath.Combine(item.RemotePath, entry.Name);
                children.Add(entry is DirectoryInfo
                    ? new TransferRequest(item.Site, item.Direction, entry.FullName, remote, true, 0, item.Policy)
                    : new TransferRequest(item.Site, item.Direction, entry.FullName, remote, false, ((FileInfo)entry).Length, item.Policy));
            }
        }
        else
        {
            Directory.CreateDirectory(item.LocalPath);
            foreach (var entry in await fs.ListAsync(item.RemotePath, cancel).ConfigureAwait(false))
            {
                var local = Path.Combine(item.LocalPath, LocalSafe(entry.Name));
                children.Add(new TransferRequest(
                    item.Site, item.Direction, local, entry.FullPath, entry.IsDirectory, entry.Size, item.Policy));
            }
        }
        if (children.Count > 0) EnqueueMany(children, item.Id);
    }

    private async Task<TransferState> UploadAsync(IRemoteFileSystem fs, TransferItem item, CancellationToken cancel)
    {
        var local = new FileInfo(item.LocalPath);
        if (!local.Exists) throw new FileNotFoundException($"{item.LocalPath} is no longer there.");
        item.SetSize(local.Length);

        var resume = false;
        var existing = await fs.StatAsync(item.RemotePath, cancel).ConfigureAwait(false);
        if (existing is { IsDirectory: false })
        {
            var canResume = fs.Capabilities.HasFlag(RemoteCapabilities.ResumeUpload) && existing.Size < local.Length;
            var interrupted = ResumeEnabled && canResume && item.Transferred > 0;
            var choice = interrupted
                ? ConflictPolicy.Resume
                : await DecideAsync(item, item.RemotePath, existing.Size, existing.Modified, local.Length, local.LastWriteTimeUtc, canResume)
                    .ConfigureAwait(false);

            switch (choice)
            {
                case ConflictPolicy.Skip:
                    return TransferState.Skipped;
                case ConflictPolicy.Rename:
                    item.RemotePath = await UniqueRemoteAsync(fs, item.RemotePath, cancel).ConfigureAwait(false);
                    break;
                case ConflictPolicy.Resume:
                    resume = canResume;
                    break;
            }
        }

        var start = resume ? existing!.Size : 0;
        item.Report(start);
        await using (var stream = new FileStream(local.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024, useAsync: true))
        {
            await fs.UploadAsync(stream, item.RemotePath, resume, new InlineProgress<long>(n => item.Report(start + n)), cancel)
                .ConfigureAwait(false);
        }
        item.Report(local.Length);

        if (fs.Capabilities.HasFlag(RemoteCapabilities.SetModified))
        {
            await fs.SetModifiedAsync(item.RemotePath, local.LastWriteTimeUtc, cancel).ConfigureAwait(false);
        }
        return TransferState.Done;
    }

    private async Task<TransferState> DownloadAsync(IRemoteFileSystem fs, TransferItem item, CancellationToken cancel)
    {
        var remote = await fs.StatAsync(item.RemotePath, cancel).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"{item.RemotePath} is no longer on the server.");
        item.SetSize(remote.Size);

        long offset = 0;
        var local = new FileInfo(item.LocalPath);
        if (local.Exists)
        {
            var canResume = fs.Capabilities.HasFlag(RemoteCapabilities.ResumeDownload) && local.Length < remote.Size;
            var interrupted = ResumeEnabled && canResume && item.Transferred > 0;
            var choice = interrupted
                ? ConflictPolicy.Resume
                : await DecideAsync(item, item.LocalPath, local.Length, local.LastWriteTimeUtc, remote.Size, remote.Modified, canResume)
                    .ConfigureAwait(false);

            switch (choice)
            {
                case ConflictPolicy.Skip:
                    return TransferState.Skipped;
                case ConflictPolicy.Rename:
                    item.LocalPath = UniqueLocal(item.LocalPath);
                    break;
                case ConflictPolicy.Resume when canResume:
                    offset = local.Length;
                    break;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(item.LocalPath)!);
        item.Report(offset);
        await using (var stream = new FileStream(
            item.LocalPath, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 256 * 1024, useAsync: true))
        {
            await fs.DownloadAsync(item.RemotePath, stream, offset, new InlineProgress<long>(n => item.Report(offset + n)), cancel)
                .ConfigureAwait(false);
        }
        item.Report(remote.Size);

        if (remote.Modified is { } modified)
        {
            try
            {
                File.SetLastWriteTimeUtc(item.LocalPath, modified.UtcDateTime);
            }
            catch (IOException)
            {
                // Keeping the server's date is a nicety.
            }
        }
        return TransferState.Done;
    }

    private async Task<ConflictPolicy> DecideAsync(
        TransferItem item,
        string destination,
        long existingSize,
        DateTimeOffset? existingModified,
        long incomingSize,
        DateTimeOffset? incomingModified,
        bool canResume)
    {
        var policy = item.Policy ?? _remembered ?? DefaultPolicy;

        if (policy == ConflictPolicy.Ask)
        {
            // One question at a time, and a second worker waiting here picks
            // up "apply to all" from the first.
            await _askGate.WaitAsync().ConfigureAwait(false);
            try
            {
                policy = _remembered ?? ConflictPolicy.Ask;
                if (policy == ConflictPolicy.Ask)
                {
                    if (AskConflict is null) return ConflictPolicy.Skip;
                    var answer = await AskConflict(new ConflictQuestion(
                        item, destination, existingSize, existingModified, incomingSize, incomingModified, canResume)).ConfigureAwait(false);
                    if (answer.ApplyToAll) _remembered = answer.Choice;
                    policy = answer.Choice;
                }
            }
            finally
            {
                _askGate.Release();
            }
        }

        return Resolve(policy, existingModified, incomingModified, canResume);
    }

    /// <summary>Turns a policy into what actually happens to one file.</summary>
    internal static ConflictPolicy Resolve(
        ConflictPolicy policy,
        DateTimeOffset? existingModified,
        DateTimeOffset? incomingModified,
        bool canResume) => policy switch
    {
        ConflictPolicy.OverwriteIfNewer =>
            existingModified is { } existing && incomingModified is { } incoming
                && incoming <= existing + TimeSpan.FromSeconds(2)
                ? ConflictPolicy.Skip
                : ConflictPolicy.Overwrite,
        ConflictPolicy.Resume => canResume ? ConflictPolicy.Resume : ConflictPolicy.Overwrite,
        ConflictPolicy.Ask => ConflictPolicy.Skip,
        _ => policy,
    };

    private static async Task<string> UniqueRemoteAsync(IRemoteFileSystem fs, string path, CancellationToken cancel)
    {
        var parent = Remote.RemotePath.Parent(path);
        var name = Remote.RemotePath.Name(path);
        for (var n = 1; n < 1000; n++)
        {
            var candidate = Remote.RemotePath.Combine(parent, Numbered(name, n));
            if (await fs.StatAsync(candidate, cancel).ConfigureAwait(false) is null) return candidate;
        }
        throw new IOException($"Couldn't find a free name for {name}.");
    }

    internal static string UniqueLocal(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        for (var n = 1; n < 1000; n++)
        {
            var candidate = Path.Combine(folder, Numbered(name, n));
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException($"Couldn't find a free name for {name}.");
    }

    /// <summary>"report.pdf" becomes "report (1).pdf".</summary>
    internal static string Numbered(string name, int n)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? $"{name[..dot]} ({n}){name[dot..]}" : $"{name} ({n})";
    }

    /// <summary>Replaces characters Windows won't allow in a file name.</summary>
    public static string LocalSafe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return safe.Length == 0 ? "_" : safe;
    }

    public static bool IsTransient(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => false,
        FluentFTP.Exceptions.FtpAuthenticationException => false,
        FluentFTP.Exceptions.FtpCommandException ftp => ftp.CompletionCode?.StartsWith('4') == true,
        Renci.SshNet.Common.SshAuthenticationException => false,
        Renci.SshNet.Common.SftpPermissionDeniedException => false,
        Renci.SshNet.Common.SftpPathNotFoundException => false,
        Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException => true,
        SocketException or TimeoutException => true,
        HttpRequestException => true,
        IOException => true,
        _ => ex.InnerException is not null && IsTransient(ex.InnerException),
    };

    public static string Describe(Exception ex) => ex switch
    {
        FluentFTP.Exceptions.FtpAuthenticationException => "The server refused the user name or password.",
        Renci.SshNet.Common.SshAuthenticationException => "The server refused the login.",
        Renci.SshNet.Common.SftpPermissionDeniedException => "Permission denied on the server.",
        UnauthorizedAccessException => "Windows denied access to the local file.",
        _ => ex.Message,
    };
}
