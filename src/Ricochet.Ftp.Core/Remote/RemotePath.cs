namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// Remote paths: absolute, forward slashes, no trailing slash except the root.
/// </summary>
/// <remarks>
/// <see cref="System.IO.Path"/> would turn these into Windows paths, which is
/// wrong for every server this app talks to, so remote paths get their own
/// small set of helpers.
/// </remarks>
public static class RemotePath
{
    public const string Root = "/";

    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Root;

        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return Root + string.Join('/', parts);
    }

    public static string Combine(string parent, string name)
    {
        var left = Normalize(parent);
        return Normalize(left == Root ? Root + name : left + "/" + name);
    }

    public static string Parent(string path)
    {
        var normal = Normalize(path);
        if (normal == Root) return Root;
        var cut = normal.LastIndexOf('/');
        return cut <= 0 ? Root : normal[..cut];
    }

    public static string Name(string path)
    {
        var normal = Normalize(path);
        if (normal == Root) return string.Empty;
        return normal[(normal.LastIndexOf('/') + 1)..];
    }

    /// <summary>The folders from the root down, for the breadcrumb bar:
    /// "/var/www" gives ("/", "/"), ("var", "/var"), ("www", "/var/www").</summary>
    public static IReadOnlyList<(string Name, string Path)> Segments(string path)
    {
        var normal = Normalize(path);
        var result = new List<(string, string)> { ("/", Root) };
        var walked = string.Empty;
        foreach (var part in normal.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            walked += "/" + part;
            result.Add((part, walked));
        }
        return result;
    }

    /// <summary>The path of <paramref name="path"/> below <paramref name="root"/>,
    /// with forward slashes and no leading slash.</summary>
    public static string Relative(string root, string path)
    {
        var r = Normalize(root);
        var p = Normalize(path);
        if (r == Root) return p.TrimStart('/');
        if (p == r) return string.Empty;
        return p.StartsWith(r + "/", StringComparison.Ordinal) ? p[(r.Length + 1)..] : p.TrimStart('/');
    }
}
