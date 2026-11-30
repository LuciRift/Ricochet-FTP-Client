using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;
using WebDav;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// WebDAV (Nextcloud, ownCloud, Apache mod_dav, IIS) through WebDav.Client.
/// </summary>
/// <remarks>
/// Paths given to this adapter are below the site's base path, so "/" is
/// e.g. <c>/remote.php/dav/files/me</c> on the server. Downloads resume with
/// an HTTP Range header; uploads can't resume, because PUT has no standard
/// way to append.
/// </remarks>
public sealed class WebDavFileSystem : IRemoteFileSystem
{
    private readonly Site _site;
    private readonly KnownHosts _knownHosts;
    private readonly IHostTrustPrompt _prompt;
    private readonly HttpClient _http;
    private readonly WebDavClient _client;
    private readonly string _basePath;
    private bool _connected;

    public WebDavFileSystem(Site site, string? password, KnownHosts knownHosts, IHostTrustPrompt prompt)
    {
        _site = site;
        _knownHosts = knownHosts;
        _prompt = prompt;
        _basePath = RemotePath.Normalize(site.BasePath);

        var handler = new HttpClientHandler
        {
            PreAuthenticate = true,
            ServerCertificateCustomValidationCallback = ValidateCertificate,
        };
        if (site.Auth != AuthKind.Anonymous)
        {
            handler.Credentials = new NetworkCredential(site.User, password ?? string.Empty);
        }

        var scheme = site.Secure ? "https" : "http";
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"{scheme}://{site.Host}:{site.EffectivePort}"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client = new WebDavClient(_http);
    }

    public RemoteCapabilities Capabilities => RemoteCapabilities.ResumeDownload | RemoteCapabilities.RenameDirectory;

    public bool IsConnected => _connected;

    public string HomePath => RemotePath.Root;

    public async Task ConnectAsync(CancellationToken cancel)
    {
        // HTTP has no session; a PROPFIND on the root proves the address and
        // the login are both right. Run off the caller's thread because the
        // certificate prompt blocks.
        var response = await Task.Run(
            () => _client.Propfind(ToUri(RemotePath.Root), new PropfindParameters
            {
                ApplyTo = ApplyTo.Propfind.ResourceOnly,
                CancellationToken = cancel,
            }), cancel).ConfigureAwait(false);
        Ensure(response, "connect");
        _connected = true;
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        var response = await _client.Propfind(ToUri(normal), new PropfindParameters
        {
            ApplyTo = ApplyTo.Propfind.ResourceAndChildren,
            CancellationToken = cancel,
        }).ConfigureAwait(false);
        Ensure(response, "list " + normal);

        var self = ToUri(normal).TrimEnd('/');
        return response.Resources
            .Where(resource => !string.Equals(
                Uri.UnescapeDataString(resource.Uri ?? string.Empty).TrimEnd('/'),
                Uri.UnescapeDataString(self),
                StringComparison.Ordinal))
            .Select(ToEntry)
            .ToList();
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        var response = await _client.Propfind(ToUri(normal), new PropfindParameters
        {
            ApplyTo = ApplyTo.Propfind.ResourceOnly,
            CancellationToken = cancel,
        }).ConfigureAwait(false);
        if (response.StatusCode == 404) return null;
        Ensure(response, "read " + normal);
        var resource = response.Resources.FirstOrDefault();
        return resource is null ? null : ToEntry(resource) with { FullPath = normal, Name = RemotePath.Name(normal) };
    }

    public async Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel)
    {
        await using var counted = new ProgressStream(source, progress);
        var response = await _client.PutFile(ToUri(path), counted, new PutFileParameters
        {
            CancellationToken = cancel,
        }).ConfigureAwait(false);
        Ensure(response, "upload " + path);
    }

    public async Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel)
    {
        var headers = offset > 0
            ? new List<KeyValuePair<string, string>> { new("Range", $"bytes={offset}-") }
            : [];
        using var response = await _client.GetRawFile(ToUri(path), new GetFileParameters
        {
            Headers = headers,
            CancellationToken = cancel,
        }).ConfigureAwait(false);
        Ensure(response, "download " + path);

        // A server that ignored the Range header sent the whole file; skip
        // what is already on disk rather than writing it twice.
        if (offset > 0 && response.StatusCode == 200)
        {
            await SkipAsync(response.Stream, offset, cancel).ConfigureAwait(false);
        }
        await ProgressStream.CopyAsync(response.Stream, destination, progress, cancel).ConfigureAwait(false);
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        if (normal == RemotePath.Root) return;
        if (await StatAsync(normal, cancel).ConfigureAwait(false) is not null) return;
        await CreateDirectoryAsync(RemotePath.Parent(normal), cancel).ConfigureAwait(false);
        var response = await _client.Mkcol(ToUri(normal) + "/", new MkColParameters { CancellationToken = cancel }).ConfigureAwait(false);
        Ensure(response, "create " + normal);
    }

    public async Task DeleteFileAsync(string path, CancellationToken cancel)
    {
        var response = await _client.Delete(ToUri(path), new DeleteParameters { CancellationToken = cancel }).ConfigureAwait(false);
        Ensure(response, "delete " + path);
    }

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancel)
    {
        // DELETE on a collection removes it and everything below it.
        var response = await _client.Delete(ToUri(path) + "/", new DeleteParameters { CancellationToken = cancel }).ConfigureAwait(false);
        Ensure(response, "delete " + path);
    }

    public async Task RenameAsync(string from, string to, CancellationToken cancel)
    {
        var response = await _client.Move(ToUri(from), ToUri(to), new MoveParameters
        {
            Overwrite = false,
            CancellationToken = cancel,
        }).ConfigureAwait(false);
        Ensure(response, "rename " + from);
    }

    public Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel) =>
        // getlastmodified is a live property servers compute; it can't be set.
        Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _http.Dispose();
        _connected = false;
        return ValueTask.CompletedTask;
    }

    private string ToUri(string path)
    {
        var full = RemotePath.Normalize(_basePath == RemotePath.Root
            ? path
            : _basePath + "/" + RemotePath.Normalize(path).TrimStart('/'));
        return string.Join('/', full.Split('/').Select(Uri.EscapeDataString));
    }

    private RemoteEntry ToEntry(WebDavResource resource)
    {
        var serverPath = RemotePath.Normalize(Uri.UnescapeDataString(
            Uri.TryCreate(resource.Uri, UriKind.Absolute, out var absolute) ? absolute.AbsolutePath : resource.Uri ?? string.Empty));
        var local = RemotePath.Normalize("/" + RemotePath.Relative(_basePath, serverPath));
        return new RemoteEntry(
            RemotePath.Name(local),
            local,
            resource.IsCollection ? RemoteEntryKind.Directory : RemoteEntryKind.File,
            resource.ContentLength ?? 0,
            resource.LastModifiedDate is { } stamp ? new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc)) : null);
    }

    private bool ValidateCertificate(
        HttpRequestMessage request,
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
        System.Security.Cryptography.X509Certificates.X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null) return false;
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var detail = $"Issued to {certificate.Subject}\nIssued by {certificate.Issuer}\n"
            + $"Valid {certificate.NotBefore:d} to {certificate.NotAfter:d}\nProblem: {errors}";
        return _knownHosts.Verify(
            _prompt, $"{_site.Host}:{_site.EffectivePort}", HostKeyKind.Tls, "SHA-256", fingerprint, detail);
    }

    private static async Task SkipAsync(Stream stream, long count, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancel).ConfigureAwait(false);
            if (read == 0) break;
            count -= read;
        }
    }

    private static void Ensure(WebDavResponse response, string what)
    {
        if (response.IsSuccessful) return;
        var reason = response.StatusCode switch
        {
            401 => "the user name or password was refused",
            403 => "the server doesn't allow it",
            404 => "it isn't there",
            405 => "the server doesn't support that here",
            507 => "the server is out of space",
            _ => $"HTTP {response.StatusCode} {response.Description}",
        };
        throw new IOException($"Couldn't {what}: {reason}.");
    }
}
