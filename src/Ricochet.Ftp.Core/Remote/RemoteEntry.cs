namespace Ricochet.Ftp.Core.Remote;

public enum RemoteEntryKind
{
    File,
    Directory,
    Link,
}

/// <summary>One thing in a remote folder listing.</summary>
/// <param name="Permissions">A Unix mode string such as "rwxr-xr-x", or null
/// when the protocol has no such idea.</param>
public sealed record RemoteEntry(
    string Name,
    string FullPath,
    RemoteEntryKind Kind,
    long Size,
    DateTimeOffset? Modified,
    string? Permissions = null,
    string? Owner = null)
{
    public bool IsDirectory => Kind == RemoteEntryKind.Directory;

    public bool IsHidden => Name.StartsWith('.');
}
