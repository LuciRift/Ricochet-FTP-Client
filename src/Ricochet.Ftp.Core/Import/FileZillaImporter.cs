using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Import;

/// <summary>A site read from FileZilla, with its password if FileZilla had one in plain base64.</summary>
public sealed record ImportedSite(Site Site, string? Password, string? Warning);

public sealed record ImportResult(IReadOnlyList<ImportedSite> Sites, IReadOnlyList<string> Skipped);

/// <summary>
/// Reads FileZilla's Site Manager file, <c>%APPDATA%\FileZilla\sitemanager.xml</c>.
/// </summary>
/// <remarks>
/// <para>
/// FileZilla stores passwords base64-encoded unless a master password is
/// set, in which case they are encrypted and can't be read here; those sites
/// come across without a password and say so. Passwords that can be read go
/// straight into Credential Manager rather than sites.json.
/// </para>
/// <para>
/// Folders in the Site Manager become the site's group, joined with " / "
/// when nested.
/// </para>
/// </remarks>
public static class FileZillaImporter
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla", "sitemanager.xml");

    public static ImportResult ReadFile(string path) => Parse(XDocument.Load(path));

    public static ImportResult Parse(string xml) => Parse(XDocument.Parse(xml));

    private static ImportResult Parse(XDocument document)
    {
        var sites = new List<ImportedSite>();
        var skipped = new List<string>();
        var servers = document.Root?.Element("Servers");
        if (servers is not null) Walk(servers, [], sites, skipped);
        return new ImportResult(sites, skipped);
    }

    private static void Walk(XElement container, List<string> folders, List<ImportedSite> sites, List<string> skipped)
    {
        foreach (var element in container.Elements())
        {
            if (element.Name == "Folder")
            {
                // The folder's name is its own text, beside the child elements.
                var name = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
                Walk(element, [.. folders, name], sites, skipped);
            }
            else if (element.Name == "Server")
            {
                var imported = ReadServer(element, folders, out var reason);
                if (imported is not null) sites.Add(imported);
                else skipped.Add(reason!);
            }
        }
    }

    private static ImportedSite? ReadServer(XElement server, List<string> folders, out string? reason)
    {
        string Text(string name) => server.Element(name)?.Value.Trim() ?? string.Empty;
        int Number(string name, int fallback) =>
            int.TryParse(Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

        var name = string.Concat(server.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (name.Length == 0) name = Text("Name");
        var host = Text("Host");
        if (name.Length == 0) name = host;

        var site = new Site
        {
            Name = name,
            Host = host,
            Port = Number("Port", 0),
            User = Text("User"),
            Group = folders.Count > 0 ? string.Join(" / ", folders) : null,
            Notes = Text("Comments") is { Length: > 0 } comments ? comments : null,
            LocalPath = Text("LocalDir") is { Length: > 0 } localDir ? localDir : null,
            RemotePath = DecodeRemoteDir(Text("RemoteDir")),
        };

        // FileZilla's protocol numbers.
        switch (Number("Protocol", 0))
        {
            case 0: site.Protocol = Protocol.Ftp; site.Encryption = FtpEncryption.Explicit; break;
            case 1: site.Protocol = Protocol.Sftp; break;
            case 3: site.Protocol = Protocol.Ftp; site.Encryption = FtpEncryption.Implicit; break;
            case 4: site.Protocol = Protocol.Ftp; site.Encryption = FtpEncryption.Explicit; break;
            case 6: site.Protocol = Protocol.Ftp; site.Encryption = FtpEncryption.None; break;
            default:
                reason = $"{name}: a FileZilla Pro protocol this importer doesn't read.";
                return null;
        }

        if (site.Port == Site.DefaultPort(site.Protocol, site.Encryption, site.Secure)) site.Port = 0;
        if (Text("PasvMode") == "MODE_ACTIVE") site.Passive = false;

        string? password = null;
        string? warning = null;
        switch (Number("Logontype", 1))
        {
            case 0:
                site.Auth = AuthKind.Anonymous;
                break;
            case 5:
                site.Auth = AuthKind.PrivateKey;
                site.KeyPath = Text("Keyfile") is { Length: > 0 } key ? key : null;
                break;
            case 2:
            case 3:
                // "Ask for password" and "Interactive": nothing saved to bring across.
                site.Auth = AuthKind.Password;
                warning = "FileZilla asks for this password each time; enter it once here.";
                break;
            default:
                site.Auth = AuthKind.Password;
                break;
        }

        var pass = server.Element("Pass");
        if (pass is not null && site.Auth == AuthKind.Password)
        {
            var encoding = pass.Attribute("encoding")?.Value;
            if (encoding == "base64")
            {
                try
                {
                    password = Encoding.UTF8.GetString(Convert.FromBase64String(pass.Value.Trim()));
                }
                catch (FormatException)
                {
                    warning = "The saved password couldn't be read.";
                }
            }
            else if (encoding == "crypt")
            {
                warning = "FileZilla encrypted this password with its master password; enter it once here.";
            }
            else if (pass.Value.Length > 0)
            {
                password = pass.Value;
            }
        }

        reason = null;
        return new ImportedSite(site, password, warning);
    }

    /// <summary>
    /// Decodes FileZilla's remote path format.
    /// </summary>
    /// <remarks>
    /// "1 0 4 home 4 user" is server type 1 (Unix), an empty prefix (length
    /// 0), then length-prefixed segments "home" and "user", giving
    /// "/home/user". Lengths count characters, so a segment may contain
    /// spaces.
    /// </remarks>
    internal static string? DecodeRemoteDir(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var position = 0;
        int? ReadNumber()
        {
            while (position < value.Length && value[position] == ' ') position++;
            var start = position;
            while (position < value.Length && char.IsAsciiDigit(value[position])) position++;
            if (start == position) return null;
            var number = int.Parse(value.AsSpan(start, position - start), CultureInfo.InvariantCulture);
            if (position < value.Length && value[position] == ' ') position++;
            return number;
        }

        string? ReadSegment(int length)
        {
            if (position + length > value.Length) return null;
            var segment = value.Substring(position, length);
            position += length;
            return segment;
        }

        if (ReadNumber() is null) return null;
        var prefixLength = ReadNumber();
        if (prefixLength is null) return null;
        if (prefixLength > 0 && ReadSegment(prefixLength.Value) is null) return null;

        var parts = new List<string>();
        while (position < value.Length)
        {
            var length = ReadNumber();
            if (length is null) break;
            var segment = ReadSegment(length.Value);
            if (segment is null) break;
            parts.Add(segment);
        }

        return "/" + string.Join('/', parts);
    }
}
