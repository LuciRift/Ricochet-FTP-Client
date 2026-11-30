using Ricochet.Ftp.Core.Storage;

namespace Ricochet.Ftp.Core.Security;

public enum HostKeyKind
{
    /// <summary>An SSH host key.</summary>
    Ssh,
    /// <summary>A TLS certificate that didn't pass Windows' own checks
    /// (self-signed, expired, wrong name).</summary>
    Tls,
}

public sealed record KnownHost(string Endpoint, HostKeyKind Kind, string Algorithm, string Fingerprint, DateTimeOffset TrustedAt);

/// <summary>What the user is asked when a host identifies itself.</summary>
/// <param name="Previous">The fingerprint trusted before, when this one is
/// different. That is the case worth a loud warning.</param>
public sealed record HostKeyChallenge(
    string Endpoint,
    HostKeyKind Kind,
    string Algorithm,
    string Fingerprint,
    string? Previous,
    string? Detail = null)
{
    public bool IsChanged => Previous is not null;
}

/// <summary>Asks the user whether to trust a host. The UI implements it.</summary>
public interface IHostTrustPrompt
{
    /// <summary>True to connect and remember the key, false to refuse.</summary>
    Task<bool> ConfirmAsync(HostKeyChallenge challenge);
}

/// <summary>
/// Pinned SSH host keys and accepted TLS certificates, in <c>known_hosts.json</c>.
/// </summary>
/// <remarks>
/// Trust on first use: the first time a host is seen the user is shown its
/// fingerprint and decides. After that a matching key connects silently, and
/// a different one stops the connection and asks again with a warning,
/// because that is what a man-in-the-middle looks like.
/// </remarks>
public sealed class KnownHosts
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<KnownHost> _hosts;

    public KnownHosts(string path)
    {
        _path = path;
        _hosts = JsonFile.Read(path, () => new List<KnownHost>());
    }

    public event EventHandler? Changed;

    public IReadOnlyList<KnownHost> All
    {
        get
        {
            lock (_gate) return _hosts.ToList();
        }
    }

    public KnownHost? Find(string endpoint, HostKeyKind kind)
    {
        lock (_gate)
        {
            return _hosts.FirstOrDefault(host =>
                host.Kind == kind && string.Equals(host.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Trust(string endpoint, HostKeyKind kind, string algorithm, string fingerprint)
    {
        lock (_gate)
        {
            _hosts.RemoveAll(host =>
                host.Kind == kind && string.Equals(host.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase));
            _hosts.Add(new KnownHost(endpoint, kind, algorithm, fingerprint, DateTimeOffset.Now));
            JsonFile.Write(_path, _hosts);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Forget(string endpoint, HostKeyKind kind)
    {
        lock (_gate)
        {
            _hosts.RemoveAll(host =>
                host.Kind == kind && string.Equals(host.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase));
            JsonFile.Write(_path, _hosts);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Decides whether to trust <paramref name="fingerprint"/>, asking the
    /// user when it is new or has changed.
    /// </summary>
    /// <remarks>
    /// Blocks the calling thread while the user decides, because the SSH and
    /// TLS libraries ask from inside a synchronous callback. Adapters always
    /// connect off the UI thread, so this never blocks the window.
    /// </remarks>
    public bool Verify(
        IHostTrustPrompt prompt,
        string endpoint,
        HostKeyKind kind,
        string algorithm,
        string fingerprint,
        string? detail = null)
    {
        var known = Find(endpoint, kind);
        if (known is not null && known.Fingerprint == fingerprint) return true;

        var challenge = new HostKeyChallenge(endpoint, kind, algorithm, fingerprint, known?.Fingerprint, detail);
        var accepted = Task.Run(() => prompt.ConfirmAsync(challenge)).GetAwaiter().GetResult();
        if (accepted) Trust(endpoint, kind, algorithm, fingerprint);
        return accepted;
    }
}
