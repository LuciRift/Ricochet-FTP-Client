using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// FTP, FTPES and FTPS through FluentFTP.
/// </summary>
/// <remarks>
/// A certificate that Windows trusts connects without asking. One that it
/// doesn't (self-signed, which is most small hosts) is shown to the user by
/// SHA-256 fingerprint and pinned in known_hosts once they accept it, the same
/// way an SSH host key is.
/// </remarks>
public sealed class FtpFileSystem : IRemoteFileSystem
{
    private readonly Site _site;
    private readonly AsyncFtpClient _client;
    private readonly KnownHosts _knownHosts;
    private readonly IHostTrustPrompt _prompt;

    public FtpFileSystem(Site site, string? password, KnownHosts knownHosts, IHostTrustPrompt prompt)
    {
        _site = site;
        _knownHosts = knownHosts;
        _prompt = prompt;

        var anonymous = site.Auth == AuthKind.Anonymous;
        _client = new AsyncFtpClient(
            site.Host,
            anonymous ? "anonymous" : site.User,
            anonymous ? "ricochet@" : password ?? string.Empty,
            site.EffectivePort);

        _client.Config.EncryptionMode = site.Encryption switch
        {
            FtpEncryption.Implicit => FtpEncryptionMode.Implicit,
            FtpEncryption.Explicit => FtpEncryptionMode.Explicit,
            _ => FtpEncryptionMode.None,
        };
        _client.Config.DataConnectionType = site.Passive ? FtpDataConnectionType.AutoPassive : FtpDataConnectionType.AutoActive;
        _client.Config.ConnectTimeout = 15000;
        _client.Config.ReadTimeout = 30000;
        _client.Config.DataConnectionConnectTimeout = 15000;
        _client.Config.DataConnectionReadTimeout = 30000;
        _client.Config.RetryAttempts = 1;
        _client.ValidateCertificate += OnValidateCertificate;
    }

    public RemoteCapabilities Capabilities =>
        RemoteCapabilities.ResumeDownload | RemoteCapabilities.ResumeUpload | RemoteCapabilities.SetModified
        | RemoteCapabilities.Permissions | RemoteCapabilities.RenameDirectory;

    public bool IsConnected => _client.IsConnected;

    public string HomePath { get; private set; } = RemotePath.Root;

    public async Task ConnectAsync(CancellationToken cancel)
    {
        // Off the calling thread: the certificate callback may block while
        // the user decides, and that must never be the UI thread.
        await Task.Run(async () =>
        {
            await _client.Connect(cancel).ConfigureAwait(false);
            HomePath = RemotePath.Normalize(await _client.GetWorkingDirectory(cancel).ConfigureAwait(false));
        }, cancel).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel)
    {
        var items = await _client.GetListing(RemotePath.Normalize(path), FtpListOption.AllFiles, cancel).ConfigureAwait(false);
        return items
            .Where(item => item.Name is not ("." or ".."))
            .Select(item => ToEntry(item, path))
            .ToList();
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        if (normal == RemotePath.Root)
        {
            return new RemoteEntry("/", "/", RemoteEntryKind.Directory, 0, null);
        }

        // Folders first: some servers answer SIZE for a folder too, which
        // would make FileExists report it as a file.
        if (await _client.DirectoryExists(normal, cancel).ConfigureAwait(false))
        {
            return new RemoteEntry(RemotePath.Name(normal), normal, RemoteEntryKind.Directory, 0, null);
        }

        if (await _client.FileExists(normal, cancel).ConfigureAwait(false))
        {
            var size = await _client.GetFileSize(normal, -1, cancel).ConfigureAwait(false);
            DateTimeOffset? modified = null;
            try
            {
                var stamp = await _client.GetModifiedTime(normal, cancel).ConfigureAwait(false);
                if (stamp != DateTime.MinValue) modified = new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc));
            }
            catch (FluentFTP.Exceptions.FtpCommandException)
            {
                // MDTM is optional; a server without it just gives no date.
            }
            return new RemoteEntry(RemotePath.Name(normal), normal, RemoteEntryKind.File, Math.Max(size, 0), modified);
        }

        return null;
    }

    public async Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel)
    {
        var report = progress is null ? null : new InlineProgress<FtpProgress>(p => progress.Report(p.TransferredBytes));
        var status = await _client.UploadStream(
            source,
            RemotePath.Normalize(path),
            resume ? FtpRemoteExists.Resume : FtpRemoteExists.Overwrite,
            createRemoteDir: true,
            report,
            cancel).ConfigureAwait(false);
        if (status == FtpStatus.Failed) throw new IOException($"The server refused the upload to {path}.");
    }

    public async Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel)
    {
        var report = progress is null ? null : new InlineProgress<FtpProgress>(p => progress.Report(p.TransferredBytes));
        var ok = await _client.DownloadStream(destination, RemotePath.Normalize(path), offset, report, cancel).ConfigureAwait(false);
        if (!ok) throw new IOException($"The server refused the download of {path}.");
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancel) =>
        _client.CreateDirectory(RemotePath.Normalize(path), force: true, cancel);

    public Task DeleteFileAsync(string path, CancellationToken cancel) =>
        _client.DeleteFile(RemotePath.Normalize(path), cancel);

    public Task DeleteDirectoryAsync(string path, CancellationToken cancel) =>
        _client.DeleteDirectory(RemotePath.Normalize(path), cancel);

    public Task RenameAsync(string from, string to, CancellationToken cancel) =>
        _client.Rename(RemotePath.Normalize(from), RemotePath.Normalize(to), cancel);

    public async Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel)
    {
        try
        {
            await _client.SetModifiedTime(RemotePath.Normalize(path), modified.UtcDateTime, cancel).ConfigureAwait(false);
        }
        catch (FluentFTP.Exceptions.FtpCommandException)
        {
            // MFMT is an extension; keeping the time is nice, not required.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected) await _client.Disconnect().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already gone.
        }
        _client.Dispose();
    }

    private void OnValidateCertificate(FluentFTP.Client.BaseClient.BaseFtpClient control, FtpSslValidationEventArgs e)
    {
        if (e.PolicyErrors == SslPolicyErrors.None)
        {
            e.Accept = true;
            return;
        }

        if (e.Certificate is null)
        {
            e.Accept = false;
            return;
        }

        using var certificate = new X509Certificate2(e.Certificate);
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var detail = $"Issued to {certificate.Subject}\nIssued by {certificate.Issuer}\n"
            + $"Valid {certificate.NotBefore:d} to {certificate.NotAfter:d}\nProblem: {e.PolicyErrors}";
        e.Accept = _knownHosts.Verify(
            _prompt, $"{_site.Host}:{_site.EffectivePort}", HostKeyKind.Tls, "SHA-256", fingerprint, detail);
    }

    private static RemoteEntry ToEntry(FtpListItem item, string parent)
    {
        var kind = item.Type switch
        {
            FtpObjectType.Directory => RemoteEntryKind.Directory,
            FtpObjectType.Link => RemoteEntryKind.Link,
            _ => RemoteEntryKind.File,
        };
        // A link to a folder is browsed like a folder.
        if (kind == RemoteEntryKind.Link && item.LinkObject?.Type == FtpObjectType.Directory) kind = RemoteEntryKind.Directory;

        DateTimeOffset? modified = item.Modified == DateTime.MinValue
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(item.Modified, DateTimeKind.Utc));

        var permissions = string.IsNullOrWhiteSpace(item.RawPermissions)
            ? null
            : item.RawPermissions.Length == 10 ? item.RawPermissions[1..] : item.RawPermissions;

        return new RemoteEntry(
            item.Name,
            RemotePath.Combine(parent, item.Name),
            kind,
            Math.Max(item.Size, 0),
            modified,
            permissions,
            string.IsNullOrWhiteSpace(item.RawOwner) ? null : item.RawOwner);
    }
}
