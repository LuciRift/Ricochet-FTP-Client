namespace Ricochet.Ftp.Core.Sites;

public enum Protocol
{
    Ftp,
    Sftp,
    WebDav,
    S3,
}

/// <summary>How an FTP connection is encrypted.</summary>
public enum FtpEncryption
{
    /// <summary>Plain FTP. Passwords travel in the clear.</summary>
    None,
    /// <summary>FTPES: connect on 21, then AUTH TLS. The usual choice.</summary>
    Explicit,
    /// <summary>FTPS on 990, TLS from the first byte.</summary>
    Implicit,
}

public enum AuthKind
{
    Password,
    /// <summary>SFTP private key file, with an optional passphrase.</summary>
    PrivateKey,
    Anonymous,
}

/// <summary>
/// A saved server.
/// </summary>
/// <remarks>
/// Nothing secret lives here. The password, key passphrase or S3 secret key
/// is kept in Windows Credential Manager under <see cref="SecretTarget"/>, so
/// <c>sites.json</c> can be read, copied or backed up without leaking anything.
/// </remarks>
public sealed class Site
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public Protocol Protocol { get; set; } = Protocol.Ftp;

    /// <summary>Host name or IP. For S3, the endpoint host; empty means AWS.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>0 means the protocol's default port.</summary>
    public int Port { get; set; }

    /// <summary>User name. For S3, the access key ID.</summary>
    public string User { get; set; } = string.Empty;

    public AuthKind Auth { get; set; } = AuthKind.Password;

    public string? KeyPath { get; set; }

    public FtpEncryption Encryption { get; set; } = FtpEncryption.Explicit;

    /// <summary>FTP passive mode. On by default because active mode rarely
    /// survives a home router.</summary>
    public bool Passive { get; set; } = true;

    /// <summary>HTTPS for WebDAV and S3.</summary>
    public bool Secure { get; set; } = true;

    /// <summary>The folder to open on connect.</summary>
    public string? RemotePath { get; set; }

    /// <summary>The local folder downloads go to and uploads start from.</summary>
    public string? LocalPath { get; set; }

    /// <summary>WebDAV path prefix on the server, e.g. "/remote.php/dav/files/me".</summary>
    public string? BasePath { get; set; }

    public string? Region { get; set; }

    /// <summary>S3 bucket. Empty means the root lists every bucket.</summary>
    public string? Bucket { get; set; }

    /// <summary>Path-style S3 addressing, which MinIO and most self-hosted
    /// endpoints need.</summary>
    public bool PathStyle { get; set; }

    /// <summary>A group name, e.g. the folder a FileZilla import came from.</summary>
    public string? Group { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset? LastConnected { get; set; }

    public string SecretTarget => SecretTargetFor(Id);

    public static string SecretTargetFor(Guid id) => $"Ricochet.Ftp/site/{id:N}";

    public int EffectivePort => Port > 0 ? Port : DefaultPort(Protocol, Encryption, Secure);

    public static int DefaultPort(Protocol protocol, FtpEncryption encryption, bool secure) => protocol switch
    {
        Protocol.Ftp => encryption == FtpEncryption.Implicit ? 990 : 21,
        Protocol.Sftp => 22,
        Protocol.WebDav or Protocol.S3 => secure ? 443 : 80,
        _ => 0,
    };

    /// <summary>"FTPS", "SFTP", "WebDAV" or "S3", as a chip label.</summary>
    public string ProtocolLabel => Protocol switch
    {
        Protocol.Ftp => Encryption switch
        {
            FtpEncryption.None => "FTP",
            FtpEncryption.Implicit => "FTPS",
            _ => "FTPES",
        },
        Protocol.Sftp => "SFTP",
        Protocol.WebDav => Secure ? "WebDAV" : "WebDAV (HTTP)",
        Protocol.S3 => "S3",
        _ => Protocol.ToString(),
    };

    /// <summary>"user@host:port", the way people write a server down.</summary>
    public string Address
    {
        get
        {
            var host = string.IsNullOrWhiteSpace(Host)
                ? (Protocol == Protocol.S3 ? "s3.amazonaws.com" : "(no host)")
                : Host;
            if (Protocol == Protocol.S3)
            {
                return string.IsNullOrWhiteSpace(Bucket) ? host : $"{Bucket} · {host}";
            }
            var user = Auth == AuthKind.Anonymous || string.IsNullOrWhiteSpace(User) ? string.Empty : User + "@";
            return $"{user}{host}:{EffectivePort}";
        }
    }

    public Site Clone() => (Site)MemberwiseClone();
}
