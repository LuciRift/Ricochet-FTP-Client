using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Design;

/// <summary>Segoe Fluent Icons glyphs for files, folders and protocols.</summary>
public static class Glyphs
{
    /// <summary>A Segoe Fluent Icons glyph by code point. Written as numbers
    /// because private-use characters are invisible in most editors.</summary>
    public static string Code(int point) => char.ConvertFromUtf32(point);

    public static readonly string Folder = Code(0xE8B7);
    public static readonly string File = Code(0xE8A5);
    public static readonly string Link = Code(0xE71B);
    public static readonly string Upload = Code(0xE898);
    public static readonly string Download = Code(0xE896);

    public static string For(RemoteEntryKind kind, string name)
    {
        if (kind == RemoteEntryKind.Directory) return Folder;
        if (kind == RemoteEntryKind.Link) return Link;
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" or ".ico" or ".avif" => Code(0xEB9F),
            ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" => Code(0xE714),
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => Code(0xE8D6),
            ".zip" or ".gz" or ".tgz" or ".tar" or ".7z" or ".rar" or ".bz2" or ".xz" => Code(0xF012),
            ".pdf" => Code(0xEA90),
            ".html" or ".htm" or ".css" or ".js" or ".ts" or ".php" or ".py" or ".rb" or ".cs" or ".java"
                or ".json" or ".xml" or ".yml" or ".yaml" or ".sh" or ".sql" or ".go" or ".rs" => Code(0xE943),
            _ => File,
        };
    }

    public static string For(Site site) => site.Protocol switch
    {
        Protocol.Sftp => Code(0xE72E),
        Protocol.Ftp when site.Encryption != FtpEncryption.None => Code(0xE72E),
        Protocol.Ftp => Code(0xE774),
        Protocol.WebDav => Code(0xE753),
        Protocol.S3 => Code(0xE7B8),
        _ => File,
    };
}
