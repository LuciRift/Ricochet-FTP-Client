using Ricochet.Ftp.Core.Remote;

namespace Ricochet.Ftp.Core.Sync;

/// <summary>One file or folder found while walking a tree.</summary>
/// <param name="RelativePath">Below the compared root, forward slashes, no leading slash.</param>
public sealed record TreeEntry(string RelativePath, bool IsDirectory, long Size, DateTimeOffset? Modified);

public enum SyncDirection
{
    /// <summary>Send what is new or changed locally. Never deletes.</summary>
    Upload,
    /// <summary>Fetch what is new or changed remotely. Never deletes.</summary>
    Download,
    /// <summary>Make the remote folder match the local one, deleting extras on the server.</summary>
    MirrorUpload,
    /// <summary>Make the local folder match the remote one, deleting extras locally.</summary>
    MirrorDownload,
}

public enum CompareStatus
{
    Same,
    OnlyLocal,
    OnlyRemote,
    LocalNewer,
    RemoteNewer,
    /// <summary>Same time but a different size, or a file on one side and a folder on the other.</summary>
    Different,
}

public enum SyncAction
{
    None,
    Upload,
    Download,
    DeleteRemote,
    DeleteLocal,
}

public sealed record SyncPlanItem(
    string RelativePath,
    bool IsDirectory,
    TreeEntry? Local,
    TreeEntry? Remote,
    CompareStatus Status,
    SyncAction Action);

/// <summary>
/// Compares a local folder with a remote one and works out what to move.
/// </summary>
/// <remarks>
/// <para>
/// Files are matched by relative path and compared by size and modified time.
/// Times within <c>tolerance</c> count as equal, because plain FTP listings
/// only give minutes and FAT drives round to two seconds. When either side
/// has no time at all, equal sizes count as the same file.
/// </para>
/// <para>
/// The plan is a preview. Nothing changes until the user runs it, and only
/// the mirror directions ever delete anything.
/// </para>
/// </remarks>
public static class FolderCompare
{
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromSeconds(2);

    public static IReadOnlyList<SyncPlanItem> Plan(
        IEnumerable<TreeEntry> local,
        IEnumerable<TreeEntry> remote,
        SyncDirection direction,
        TimeSpan? tolerance = null)
    {
        var window = tolerance ?? DefaultTolerance;
        var localMap = local.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);
        var remoteMap = remote.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);

        var items = new List<SyncPlanItem>();
        foreach (var path in localMap.Keys.Union(remoteMap.Keys).Order(StringComparer.Ordinal))
        {
            localMap.TryGetValue(path, out var l);
            remoteMap.TryGetValue(path, out var r);
            var status = Compare(l, r, window);
            // Identical files and folders need nothing and would bury the
            // rows that do.
            if (status == CompareStatus.Same) continue;
            var isDirectory = (l ?? r)!.IsDirectory;
            items.Add(new SyncPlanItem(path, isDirectory, l, r, status, ActionFor(status, direction, l, r)));
        }

        return DropBelowDeletedFolders(items);
    }

    internal static CompareStatus Compare(TreeEntry? local, TreeEntry? remote, TimeSpan tolerance)
    {
        if (local is null) return CompareStatus.OnlyRemote;
        if (remote is null) return CompareStatus.OnlyLocal;
        if (local.IsDirectory != remote.IsDirectory) return CompareStatus.Different;
        if (local.IsDirectory) return CompareStatus.Same;

        if (local.Modified is { } lt && remote.Modified is { } rt)
        {
            var gap = lt - rt;
            if (gap > tolerance) return CompareStatus.LocalNewer;
            if (gap < -tolerance) return CompareStatus.RemoteNewer;
            return local.Size == remote.Size ? CompareStatus.Same : CompareStatus.Different;
        }

        return local.Size == remote.Size ? CompareStatus.Same : CompareStatus.Different;
    }

    internal static SyncAction ActionFor(CompareStatus status, SyncDirection direction, TreeEntry? local, TreeEntry? remote)
    {
        // A file on one side and a folder on the other can't be resolved by
        // copying; the user has to sort that out.
        if (status == CompareStatus.Different && local is not null && remote is not null && local.IsDirectory != remote.IsDirectory)
        {
            return SyncAction.None;
        }

        return (direction, status) switch
        {
            (_, CompareStatus.Same) => SyncAction.None,

            (SyncDirection.Upload, CompareStatus.OnlyLocal or CompareStatus.LocalNewer or CompareStatus.Different) => SyncAction.Upload,
            (SyncDirection.Upload, _) => SyncAction.None,

            (SyncDirection.Download, CompareStatus.OnlyRemote or CompareStatus.RemoteNewer or CompareStatus.Different) => SyncAction.Download,
            (SyncDirection.Download, _) => SyncAction.None,

            (SyncDirection.MirrorUpload, CompareStatus.OnlyRemote) => SyncAction.DeleteRemote,
            (SyncDirection.MirrorUpload, _) => SyncAction.Upload,

            (SyncDirection.MirrorDownload, CompareStatus.OnlyLocal) => SyncAction.DeleteLocal,
            (SyncDirection.MirrorDownload, _) => SyncAction.Download,

            _ => SyncAction.None,
        };
    }

    /// <summary>A deleted folder takes its contents with it, so those rows
    /// would only be noise (and errors when run).</summary>
    private static List<SyncPlanItem> DropBelowDeletedFolders(List<SyncPlanItem> items)
    {
        var deleted = items
            .Where(i => i.IsDirectory && i.Action is SyncAction.DeleteLocal or SyncAction.DeleteRemote)
            .Select(i => i.RelativePath + "/")
            .ToList();
        if (deleted.Count == 0) return items;
        return items.Where(i => !deleted.Any(prefix => i.RelativePath.StartsWith(prefix, StringComparison.Ordinal))).ToList();
    }

    public static List<TreeEntry> WalkLocal(string root, bool includeHidden = true)
    {
        var result = new List<TreeEntry>();
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists) return result;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = includeHidden ? FileAttributes.System : FileAttributes.System | FileAttributes.Hidden,
        };
        foreach (var info in rootInfo.EnumerateFileSystemInfos("*", options))
        {
            var relative = Path.GetRelativePath(rootInfo.FullName, info.FullName).Replace('\\', '/');
            result.Add(info is FileInfo file
                ? new TreeEntry(relative, false, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero))
                : new TreeEntry(relative, true, 0, null));
        }
        return result;
    }

    public static async Task<List<TreeEntry>> WalkRemoteAsync(
        IRemoteFileSystem fs,
        string root,
        IProgress<int>? found,
        CancellationToken cancel,
        bool includeHidden = true)
    {
        var result = new List<TreeEntry>();
        var normalRoot = RemotePath.Normalize(root);
        var pending = new Stack<string>();
        pending.Push(normalRoot);

        while (pending.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var folder = pending.Pop();
            foreach (var entry in await fs.ListAsync(folder, cancel).ConfigureAwait(false))
            {
                if (!includeHidden && entry.IsHidden) continue;
                if (entry.Kind == RemoteEntryKind.Link) continue;
                var relative = RemotePath.Relative(normalRoot, entry.FullPath);
                result.Add(new TreeEntry(relative, entry.IsDirectory, entry.Size, entry.Modified));
                if (entry.IsDirectory) pending.Push(entry.FullPath);
            }
            found?.Report(result.Count);
        }
        return result;
    }
}
