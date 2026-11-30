using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Transfers;

public enum TransferDirection
{
    Upload,
    Download,
}

public enum TransferState
{
    Queued,
    Running,
    Paused,
    Done,
    Skipped,
    Failed,
    Cancelled,
}

/// <summary>What to do when the destination already has a file of that name.</summary>
public enum ConflictPolicy
{
    Ask,
    Overwrite,
    OverwriteIfNewer,
    Resume,
    Rename,
    Skip,
}

/// <summary>
/// One file or folder to move.
/// </summary>
/// <remarks>
/// Written by a transfer worker and read by the UI's refresh timer, so the
/// numbers are plain fields updated with <see cref="Interlocked"/> or single
/// writes, and the UI copies them rather than being called back on every
/// chunk.
/// </remarks>
public sealed class TransferItem
{
    private long _transferred;
    private long _size;
    private long _sampleBytes;
    private DateTimeOffset _sampleAt;

    internal TransferItem(Site site, TransferDirection direction, string localPath, string remotePath, bool isDirectory, long size)
    {
        Site = site;
        Direction = direction;
        LocalPath = localPath;
        RemotePath = remotePath;
        IsDirectory = isDirectory;
        _size = size;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public Site Site { get; }

    public TransferDirection Direction { get; }

    public string LocalPath { get; internal set; }

    public string RemotePath { get; internal set; }

    public bool IsDirectory { get; }

    /// <summary>The folder item this was expanded from, if any.</summary>
    public Guid? ParentId { get; internal set; }

    /// <summary>Overrides the queue's conflict policy, e.g. sync always overwrites.</summary>
    public ConflictPolicy? Policy { get; internal set; }

    public TransferState State { get; internal set; } = TransferState.Queued;

    public string? Error { get; internal set; }

    public int Attempts { get; internal set; }

    public DateTimeOffset QueuedAt { get; } = DateTimeOffset.Now;

    public DateTimeOffset? StartedAt { get; internal set; }

    public DateTimeOffset? FinishedAt { get; internal set; }

    public long Size => Interlocked.Read(ref _size);

    public long Transferred => Interlocked.Read(ref _transferred);

    /// <summary>Smoothed bytes per second while running; 0 otherwise.</summary>
    public double BytesPerSecond { get; private set; }

    public string Name => IsDirectory || Direction == TransferDirection.Download
        ? Remote.RemotePath.Name(RemotePath) is { Length: > 0 } name ? name : Path.GetFileName(LocalPath)
        : Path.GetFileName(LocalPath);

    public double Fraction => Size <= 0 ? (State == TransferState.Done ? 1 : 0) : Math.Clamp((double)Transferred / Size, 0, 1);

    public TimeSpan? Eta => BytesPerSecond > 1 && Size > Transferred
        ? TimeSpan.FromSeconds((Size - Transferred) / BytesPerSecond)
        : null;

    public bool IsFinished => State is TransferState.Done or TransferState.Skipped or TransferState.Failed or TransferState.Cancelled;

    /// <summary>Set by the queue when it pauses the item, so the cancellation
    /// that follows is read as a pause rather than a cancel.</summary>
    internal bool PauseRequested { get; set; }

    internal CancellationTokenSource? Cancel { get; set; }

    internal void SetSize(long size) => Interlocked.Exchange(ref _size, size);

    internal void Report(long transferred)
    {
        Interlocked.Exchange(ref _transferred, transferred);

        var now = DateTimeOffset.Now;
        if (_sampleAt == default)
        {
            _sampleAt = now;
            _sampleBytes = transferred;
            return;
        }

        var elapsed = (now - _sampleAt).TotalSeconds;
        if (elapsed < 0.5) return;
        var rate = (transferred - _sampleBytes) / elapsed;
        // Smoothed so the number is readable rather than jumping every update.
        BytesPerSecond = BytesPerSecond <= 0 ? rate : BytesPerSecond * 0.7 + rate * 0.3;
        _sampleAt = now;
        _sampleBytes = transferred;
    }

    internal void ResetSpeed()
    {
        BytesPerSecond = 0;
        _sampleAt = default;
    }
}

/// <summary>What a caller asks the queue to move.</summary>
public sealed record TransferRequest(
    Site Site,
    TransferDirection Direction,
    string LocalPath,
    string RemotePath,
    bool IsDirectory = false,
    long Size = 0,
    ConflictPolicy? Policy = null);

/// <summary>Put to the user when a destination file already exists.</summary>
public sealed record ConflictQuestion(
    TransferItem Item,
    string Destination,
    long ExistingSize,
    DateTimeOffset? ExistingModified,
    long IncomingSize,
    DateTimeOffset? IncomingModified,
    bool CanResume);

public sealed record ConflictAnswer(ConflictPolicy Choice, bool ApplyToAll);
