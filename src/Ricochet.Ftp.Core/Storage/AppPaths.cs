namespace Ricochet.Ftp.Core.Storage;

/// <summary>Where the app keeps its files: <c>%LOCALAPPDATA%\LuciRift\RicochetFTP</c>.</summary>
/// <remarks>
/// Deliberately not inside the install folder (<c>%LOCALAPPDATA%\RicochetFTP</c>),
/// and not under <c>%LOCALAPPDATA%\Ricochet</c>: installers own those folders
/// and delete them whole on uninstall, which would take saved sites with them.
/// </remarks>
public sealed class AppPaths
{
    public AppPaths(string? root = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuciRift", "RicochetFTP");
    }

    public static AppPaths Default { get; } = CreateDefault();

    public string Root { get; }

    public string Sites => Path.Combine(Root, "sites.json");

    public string Preferences => Path.Combine(Root, "preferences.json");

    public string KnownHosts => Path.Combine(Root, "known_hosts.json");

    public string Logs => Path.Combine(Root, "logs");

    /// <summary>Remote files open for editing are downloaded here.</summary>
    public string EditCache => Path.Combine(Path.GetTempPath(), "Ricochet", "edit");

    private static AppPaths CreateDefault()
    {
        var paths = new AppPaths();
        var old = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ricochet", "FTP");
        MigrateFrom(old, paths);
        return paths;
    }

    /// <summary>
    /// Copies files from the folder early builds used, once, if the new
    /// folder has no sites yet. The old files are left where they are.
    /// </summary>
    internal static void MigrateFrom(string oldRoot, AppPaths paths)
    {
        try
        {
            if (File.Exists(paths.Sites) || !Directory.Exists(oldRoot)) return;
            Directory.CreateDirectory(paths.Root);
            foreach (var name in new[] { "sites.json", "preferences.json", "known_hosts.json" })
            {
                var from = Path.Combine(oldRoot, name);
                var to = Path.Combine(paths.Root, name);
                if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to);
            }
        }
        catch (IOException)
        {
            // Starting with no sites is better than not starting.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
