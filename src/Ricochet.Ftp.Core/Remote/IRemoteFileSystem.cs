namespace Ricochet.Ftp.Core.Remote;

/// <summary>What a protocol can do beyond the basics every adapter supports.</summary>
[Flags]
public enum RemoteCapabilities
{
    None = 0,
    /// <summary>A download can continue from a byte offset.</summary>
    ResumeDownload = 1,
    /// <summary>An upload can continue from what is already on the server.</summary>
    ResumeUpload = 2,
    /// <summary>The modified time of a remote file can be set after upload.</summary>
    SetModified = 4,
    /// <summary>Entries carry Unix permissions.</summary>
    Permissions = 8,
    /// <summary>Folders can be renamed in one operation (S3 cannot).</summary>
    RenameDirectory = 16,
}

/// <summary>
/// One connection to one server, whatever the protocol.
/// </summary>
/// <remarks>
/// <para>
/// A connection does one thing at a time. FTP can't run two commands on one
/// control channel, and the other protocols are written to the same rule so
/// callers never need to know which one they hold. Parallel transfers each
/// take their own connection from <see cref="ConnectionPool"/>.
/// </para>
/// <para>
/// Paths are always absolute, use forward slashes, and start at "/". See
/// <see cref="RemotePath"/>.
/// </para>
/// </remarks>
public interface IRemoteFileSystem : IAsyncDisposable
{
    RemoteCapabilities Capabilities { get; }

    bool IsConnected { get; }

    /// <summary>Where a session should start when the site names no folder.</summary>
    string HomePath { get; }

    Task ConnectAsync(CancellationToken cancel);

    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel);

    /// <summary>The entry at <paramref name="path"/>, or null when nothing is there.</summary>
    Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel);

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="path"/>.
    /// </summary>
    /// <param name="source">Positioned at its start. When resuming, the adapter seeks it.</param>
    /// <param name="resume">Continue from the remote file's current size, when
    /// <see cref="RemoteCapabilities.ResumeUpload"/> is set; otherwise overwrite.</param>
    /// <param name="progress">Receives the bytes written by this call so far,
    /// not counting anything skipped by resuming.</param>
    Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel);

    /// <summary>Copies the remote file into <paramref name="destination"/>,
    /// starting at <paramref name="offset"/> bytes in.</summary>
    Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel);

    Task CreateDirectoryAsync(string path, CancellationToken cancel);

    Task DeleteFileAsync(string path, CancellationToken cancel);

    /// <summary>Deletes a folder and everything in it.</summary>
    Task DeleteDirectoryAsync(string path, CancellationToken cancel);

    Task RenameAsync(string from, string to, CancellationToken cancel);

    Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel);
}
