using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// SFTP through SSH.NET, with password or private-key login.
/// </summary>
/// <remarks>
/// The host key is pinned on first connect (see <see cref="KnownHosts"/>).
/// Transfers are copied by hand through <see cref="SftpFileStream"/> rather
/// than with the library's upload helpers, because that is the way to resume
/// from an offset in both directions.
/// </remarks>
public sealed class SftpFileSystem : IRemoteFileSystem
{
    private readonly Site _site;
    private readonly SftpClient _client;
    private readonly KnownHosts _knownHosts;
    private readonly IHostTrustPrompt _prompt;
    private readonly List<IDisposable> _keys = [];

    public SftpFileSystem(Site site, string? secret, KnownHosts knownHosts, IHostTrustPrompt prompt)
    {
        _site = site;
        _knownHosts = knownHosts;
        _prompt = prompt;

        var methods = new List<AuthenticationMethod>();
        if (site.Auth == AuthKind.PrivateKey && !string.IsNullOrWhiteSpace(site.KeyPath))
        {
            var key = string.IsNullOrEmpty(secret)
                ? new PrivateKeyFile(site.KeyPath)
                : new PrivateKeyFile(site.KeyPath, secret);
            _keys.Add(key);
            methods.Add(new PrivateKeyAuthenticationMethod(site.User, key));
        }
        else
        {
            var password = secret ?? string.Empty;
            methods.Add(new PasswordAuthenticationMethod(site.User, password));

            // Many servers only offer keyboard-interactive for passwords.
            var interactive = new KeyboardInteractiveAuthenticationMethod(site.User);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = password;
            };
            methods.Add(interactive);
        }

        var connection = new ConnectionInfo(site.Host, site.EffectivePort, site.User, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _client = new SftpClient(connection)
        {
            OperationTimeout = TimeSpan.FromSeconds(60),
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        _client.HostKeyReceived += OnHostKey;
    }

    public RemoteCapabilities Capabilities =>
        RemoteCapabilities.ResumeDownload | RemoteCapabilities.ResumeUpload | RemoteCapabilities.SetModified
        | RemoteCapabilities.Permissions | RemoteCapabilities.RenameDirectory;

    public bool IsConnected => _client.IsConnected;

    public string HomePath { get; private set; } = RemotePath.Root;

    public async Task ConnectAsync(CancellationToken cancel)
    {
        // Synchronous connect on a pool thread, so the host-key prompt (which
        // blocks inside the callback) can never land on the UI thread.
        await Task.Run(() =>
        {
            _client.Connect();
            HomePath = RemotePath.Normalize(_client.WorkingDirectory);
        }, cancel).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel)
    {
        var result = new List<RemoteEntry>();
        await foreach (var file in _client.ListDirectoryAsync(RemotePath.Normalize(path), cancel).ConfigureAwait(false))
        {
            if (file.Name is "." or "..") continue;
            result.Add(ToEntry(file));
        }
        return result;
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        try
        {
            var file = await _client.GetAsync(normal, cancel).ConfigureAwait(false);
            return ToEntry(file);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        long offset = 0;
        if (resume)
        {
            var existing = await StatAsync(normal, cancel).ConfigureAwait(false);
            if (existing is { IsDirectory: false } && existing.Size <= source.Length) offset = existing.Size;
        }

        var mode = offset > 0 ? FileMode.OpenOrCreate : FileMode.Create;
        await using var remote = await _client.OpenAsync(normal, mode, FileAccess.Write, cancel).ConfigureAwait(false);
        if (offset > 0)
        {
            remote.Seek(offset, SeekOrigin.Begin);
            source.Seek(offset, SeekOrigin.Begin);
        }
        await ProgressStream.CopyAsync(source, remote, progress, cancel).ConfigureAwait(false);
        await remote.FlushAsync(cancel).ConfigureAwait(false);
    }

    public async Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel)
    {
        await using var remote = await _client.OpenAsync(RemotePath.Normalize(path), FileMode.Open, FileAccess.Read, cancel).ConfigureAwait(false);
        if (offset > 0) remote.Seek(offset, SeekOrigin.Begin);
        await ProgressStream.CopyAsync(remote, destination, progress, cancel).ConfigureAwait(false);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancel) =>
        CreateDirectoriesAsync(RemotePath.Normalize(path), cancel);

    public Task DeleteFileAsync(string path, CancellationToken cancel) =>
        _client.DeleteFileAsync(RemotePath.Normalize(path), cancel);

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        foreach (var entry in await ListAsync(normal, cancel).ConfigureAwait(false))
        {
            if (entry.Kind == RemoteEntryKind.Directory) await DeleteDirectoryAsync(entry.FullPath, cancel).ConfigureAwait(false);
            else await _client.DeleteFileAsync(entry.FullPath, cancel).ConfigureAwait(false);
        }
        await _client.DeleteDirectoryAsync(normal, cancel).ConfigureAwait(false);
    }

    public Task RenameAsync(string from, string to, CancellationToken cancel) =>
        _client.RenameFileAsync(RemotePath.Normalize(from), RemotePath.Normalize(to), cancel);

    public Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel) =>
        Task.Run(() => _client.SetLastWriteTimeUtc(RemotePath.Normalize(path), modified.UtcDateTime), cancel);

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected) _client.Disconnect();
        }
        catch (Exception)
        {
            // Already gone.
        }
        _client.Dispose();
        foreach (var key in _keys) key.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task CreateDirectoriesAsync(string path, CancellationToken cancel)
    {
        if (path == RemotePath.Root) return;
        if (await _client.ExistsAsync(path, cancel).ConfigureAwait(false)) return;
        await CreateDirectoriesAsync(RemotePath.Parent(path), cancel).ConfigureAwait(false);
        await _client.CreateDirectoryAsync(path, cancel).ConfigureAwait(false);
    }

    private void OnHostKey(object? sender, HostKeyEventArgs e)
    {
        e.CanTrust = _knownHosts.Verify(
            _prompt,
            $"{_site.Host}:{_site.EffectivePort}",
            HostKeyKind.Ssh,
            e.HostKeyName,
            "SHA256:" + e.FingerPrintSHA256,
            $"{e.HostKeyName}, {e.KeyLength} bits");
    }

    private static RemoteEntry ToEntry(ISftpFile file)
    {
        var kind = file.IsDirectory ? RemoteEntryKind.Directory
            : file.IsSymbolicLink ? RemoteEntryKind.Link
            : RemoteEntryKind.File;
        var permissions = string.Concat(
            file.OwnerCanRead ? 'r' : '-', file.OwnerCanWrite ? 'w' : '-', file.OwnerCanExecute ? 'x' : '-',
            file.GroupCanRead ? 'r' : '-', file.GroupCanWrite ? 'w' : '-', file.GroupCanExecute ? 'x' : '-',
            file.OthersCanRead ? 'r' : '-', file.OthersCanWrite ? 'w' : '-', file.OthersCanExecute ? 'x' : '-');
        return new RemoteEntry(
            file.Name,
            RemotePath.Normalize(file.FullName),
            kind,
            file.IsDirectory ? 0 : file.Length,
            new DateTimeOffset(DateTime.SpecifyKind(file.LastWriteTimeUtc, DateTimeKind.Utc)),
            permissions,
            file.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
