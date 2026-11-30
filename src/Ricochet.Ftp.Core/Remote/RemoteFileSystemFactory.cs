using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>Makes an unconnected <see cref="IRemoteFileSystem"/> for a site.</summary>
public interface IRemoteFileSystemFactory
{
    /// <param name="secretOverride">A password typed into the editor but not
    /// yet saved, for "Test connection". Null reads the saved one.</param>
    IRemoteFileSystem Create(Site site, string? secretOverride = null);
}

public sealed class RemoteFileSystemFactory(
    ICredentialStore secrets,
    KnownHosts knownHosts,
    IHostTrustPrompt prompt) : IRemoteFileSystemFactory
{
    public IRemoteFileSystem Create(Site site, string? secretOverride = null)
    {
        var secret = secretOverride ?? secrets.Read(site.SecretTarget)?.Secret;
        return site.Protocol switch
        {
            Protocol.Ftp => new FtpFileSystem(site, secret, knownHosts, prompt),
            Protocol.Sftp => new SftpFileSystem(site, secret, knownHosts, prompt),
            Protocol.WebDav => new WebDavFileSystem(site, secret, knownHosts, prompt),
            Protocol.S3 => new S3FileSystem(site, secret),
            _ => throw new NotSupportedException($"{site.Protocol} isn't supported."),
        };
    }
}
