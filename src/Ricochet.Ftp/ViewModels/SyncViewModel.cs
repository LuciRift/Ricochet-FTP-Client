using System.Collections.ObjectModel;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Sync;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Design;

namespace Ricochet.Ftp.ViewModels;

/// <summary>One row of a sync preview.</summary>
public sealed class PlanRow(SyncPlanItem item) : Observable
{
    private bool _include = item.Action != SyncAction.None;

    public SyncPlanItem Item { get; } = item;

    public string Path => Item.RelativePath;

    public string Glyph => Item.IsDirectory ? Glyphs.Folder : Glyphs.For(RemoteEntryKind.File, Item.RelativePath);

    public bool Include
    {
        get => _include;
        set => Set(ref _include, value);
    }

    public bool CanInclude => Item.Action != SyncAction.None;

    public string ActionLabel => Item.Action switch
    {
        SyncAction.Upload => "Upload",
        SyncAction.Download => "Download",
        SyncAction.DeleteRemote => "Delete on server",
        SyncAction.DeleteLocal => "Delete here",
        _ => "Leave",
    };

    public string Tone => Item.Action switch
    {
        SyncAction.Upload or SyncAction.Download => "accent",
        SyncAction.DeleteRemote or SyncAction.DeleteLocal => "bad",
        _ => "muted",
    };

    public string Reason => Item.Status switch
    {
        CompareStatus.OnlyLocal => "Only on this PC",
        CompareStatus.OnlyRemote => "Only on the server",
        CompareStatus.LocalNewer => "Newer on this PC",
        CompareStatus.RemoteNewer => "Newer on the server",
        CompareStatus.Different when Item.Local?.IsDirectory != Item.Remote?.IsDirectory => "File on one side, folder on the other",
        CompareStatus.Different => "Different size",
        _ => "Same",
    };

    public string LocalLabel => Describe(Item.Local);

    public string RemoteLabel => Describe(Item.Remote);

    private static string Describe(TreeEntry? entry) =>
        entry is null ? "—" : entry.IsDirectory ? "Folder" : $"{Humanise.Bytes(entry.Size)} · {Humanise.Modified(entry.Modified)}";
}

/// <summary>
/// The Sync page: compare a local folder with a remote one, preview, then run.
/// </summary>
public sealed class SyncViewModel : Observable
{
    private readonly ShellViewModel _shell;
    private readonly Action<Action> _ui;
    private Site? _site;
    private string _remotePath = "/";
    private string _localPath = string.Empty;
    private int _directionIndex;
    private bool _comparing;
    private bool _running;
    private string _progress = string.Empty;
    private string _problem = string.Empty;
    private string _info = string.Empty;
    private CancellationTokenSource? _cancel;

    public SyncViewModel(ShellViewModel shell, Action<Action> ui)
    {
        _shell = shell;
        _ui = ui;
        RefreshSites();
        Compare = new AsyncCommand(CompareAsync, () => CanCompare);
        Run = new AsyncCommand(RunAsync, () => Rows.Any(r => r.Include) && !_comparing && !_running);
        Stop = new Command(() => _cancel?.Cancel());
        SelectAll = new Command(() => SetAll(true));
        SelectNone = new Command(() => SetAll(false));
    }

    public ObservableCollection<Site> SiteOptions { get; } = [];

    public ObservableCollection<PlanRow> Rows { get; } = [];

    public AsyncCommand Compare { get; }

    public AsyncCommand Run { get; }

    public Command Stop { get; }

    public Command SelectAll { get; }

    public Command SelectNone { get; }

    public static IReadOnlyList<string> Directions { get; } =
    (string[])[
        "This PC → server",
        "Server → this PC",
        "Mirror to server (deletes extras there)",
        "Mirror to this PC (deletes extras here)",
    ];

    public Site? SelectedSite
    {
        get => _site;
        set
        {
            if (!Set(ref _site, value)) return;
            if (value is not null)
            {
                RemotePath = value.RemotePath ?? "/";
                if (!string.IsNullOrWhiteSpace(value.LocalPath)) LocalPath = value.LocalPath;
            }
            Compare.Refresh();
        }
    }

    public string RemotePath
    {
        get => _remotePath;
        set
        {
            if (Set(ref _remotePath, value)) Compare.Refresh();
        }
    }

    public string LocalPath
    {
        get => _localPath;
        set
        {
            if (Set(ref _localPath, value)) Compare.Refresh();
        }
    }

    public int DirectionIndex
    {
        get => _directionIndex;
        set
        {
            if (Set(ref _directionIndex, value))
            {
                Rows.Clear();
                Raise(nameof(HasPlan));
                Raise(nameof(PlanSummary));
                Raise(nameof(IsMirror));
                Run.Refresh();
            }
        }
    }

    public SyncDirection Direction => (SyncDirection)Math.Max(0, _directionIndex);

    public bool IsMirror => Direction is SyncDirection.MirrorUpload or SyncDirection.MirrorDownload;

    public bool Comparing
    {
        get => _comparing;
        private set
        {
            if (!Set(ref _comparing, value)) return;
            Raise(nameof(Busy));
            Compare.Refresh();
            Run.Refresh();
        }
    }

    public bool Busy => _comparing || _running;

    public string Progress
    {
        get => _progress;
        private set => Set(ref _progress, value);
    }

    public string Problem
    {
        get => _problem;
        private set
        {
            if (Set(ref _problem, value)) Raise(nameof(HasProblem));
        }
    }

    public bool HasProblem => Problem.Length > 0;

    public string Info
    {
        get => _info;
        private set
        {
            if (Set(ref _info, value)) Raise(nameof(HasInfo));
        }
    }

    public bool HasInfo => Info.Length > 0;

    public bool HasPlan => Rows.Count > 0;

    public bool ShowEmpty => Rows.Count == 0 && !_comparing;

    public string PlanSummary
    {
        get
        {
            var included = Rows.Where(r => r.Include).ToList();
            var moves = included.Count(r => r.Item.Action is SyncAction.Upload or SyncAction.Download && !r.Item.IsDirectory);
            var deletes = included.Count(r => r.Item.Action is SyncAction.DeleteLocal or SyncAction.DeleteRemote);
            var bytes = included.Sum(r => r.Item.Action == SyncAction.Upload ? r.Item.Local?.Size ?? 0 : r.Item.Action == SyncAction.Download ? r.Item.Remote?.Size ?? 0 : 0);
            return $"{Humanise.Count(moves, "file to copy", "files to copy")} ({Humanise.Bytes(bytes)}) · {Humanise.Count(deletes, "delete", "deletes")} · {Rows.Count(r => !r.CanInclude)} left alone";
        }
    }

    private bool CanCompare => _site is not null && Directory.Exists(_localPath) && !_comparing && !_running;

    public void RefreshSites()
    {
        var keep = _site?.Id;
        SiteOptions.Clear();
        foreach (var site in _shell.Store.All.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)) SiteOptions.Add(site);
        if (keep is { } id) _site = SiteOptions.FirstOrDefault(s => s.Id == id);
        Raise(nameof(SelectedSite));
    }

    private void SetAll(bool on)
    {
        foreach (var row in Rows.Where(r => r.CanInclude)) row.Include = on;
        Raise(nameof(PlanSummary));
        Run.Refresh();
    }

    internal void IncludeChanged()
    {
        Raise(nameof(PlanSummary));
        Run.Refresh();
    }

    private async Task CompareAsync()
    {
        if (_site is null) return;
        Problem = string.Empty;
        Info = string.Empty;
        Rows.Clear();
        Comparing = true;
        Raise(nameof(ShowEmpty));
        _cancel = new CancellationTokenSource();
        var site = _site;
        var remoteRoot = Core.Remote.RemotePath.Normalize(_remotePath);
        var localRoot = _localPath;
        var hidden = _shell.Preferences.ShowHidden;

        IRemoteFileSystem? fs = null;
        try
        {
            Progress = $"Connecting to {site.Name}…";
            fs = await _shell.Pool.RentAsync(site, _cancel.Token);
            Progress = "Reading this PC's folder…";
            var local = await Task.Run(() => FolderCompare.WalkLocal(localRoot, hidden), _cancel.Token);
            Progress = "Reading the server's folder…";
            var remote = await FolderCompare.WalkRemoteAsync(
                fs, remoteRoot,
                new InlineProgress<int>(n => _ui(() => Progress = $"Reading the server's folder… {n:N0} items so far")),
                _cancel.Token, hidden);
            _shell.Pool.Return(site, fs);
            fs = null;

            var plan = FolderCompare.Plan(local, remote, Direction);
            foreach (var item in plan)
            {
                var row = new PlanRow(item);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(PlanRow.Include)) IncludeChanged();
                };
                Rows.Add(row);
            }
            Info = plan.Count == 0
                ? $"Already in step: {Humanise.Count(local.Count, "item", "items")} here, {remote.Count:N0} on the server, nothing to do."
                : $"Compared {local.Count:N0} items here with {remote.Count:N0} on the server.";
            Log.Info($"Sync compare {localRoot} ⇄ {site.Name}:{remoteRoot}: {plan.Count} differences");
        }
        catch (OperationCanceledException)
        {
            Info = "Compare stopped.";
        }
        catch (Exception ex)
        {
            Problem = "Couldn't compare: " + TransferQueue.Describe(ex);
        }
        finally
        {
            if (fs is not null) await ConnectionPool.DiscardAsync(fs);
            Progress = string.Empty;
            Comparing = false;
            Raise(nameof(HasPlan));
            Raise(nameof(ShowEmpty));
            Raise(nameof(PlanSummary));
            Run.Refresh();
        }
    }

    private async Task RunAsync()
    {
        if (_site is null) return;
        var site = _site;
        var chosen = Rows.Where(r => r.Include).Select(r => r.Item).ToList();
        var deletes = chosen.Where(i => i.Action is SyncAction.DeleteLocal or SyncAction.DeleteRemote).ToList();

        if (deletes.Count > 0)
        {
            var sure = await _shell.Prompt.ConfirmAsync(
                "SYNC",
                $"Delete {Humanise.Count(deletes.Count, "item", "items")}?",
                Direction == SyncDirection.MirrorUpload
                    ? "These are on the server but not on this PC. Mirroring deletes them from the server, and that can't be undone."
                    : "These are on this PC but not on the server. Mirroring moves them to the Recycle Bin, so you can get them back from there.",
                "Delete and sync",
                danger: true,
                detail: string.Join('\n', deletes.Take(12).Select(d => d.RelativePath)) + (deletes.Count > 12 ? $"\n… and {deletes.Count - 12} more" : string.Empty));
            if (!sure) return;
        }

        _running = true;
        Raise(nameof(Busy));
        Compare.Refresh();
        Run.Refresh();
        Problem = string.Empty;
        var remoteRoot = Core.Remote.RemotePath.Normalize(_remotePath);
        IRemoteFileSystem? fs = null;
        try
        {
            fs = await _shell.Pool.RentAsync(site, CancellationToken.None);

            // Deletes and new folders first, directly; then every file copy
            // goes through the queue so it shows on the Transfers page.
            foreach (var item in deletes)
            {
                Progress = $"Deleting {item.RelativePath}…";
                if (item.Action == SyncAction.DeleteRemote)
                {
                    var path = Core.Remote.RemotePath.Combine(remoteRoot, item.RelativePath);
                    if (item.IsDirectory) await fs.DeleteDirectoryAsync(path, CancellationToken.None);
                    else await fs.DeleteFileAsync(path, CancellationToken.None);
                }
                else
                {
                    // Local deletes go to the Recycle Bin, never straight to nothing.
                    var path = Path.Combine(_localPath, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    if (item.IsDirectory)
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                            path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    else
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                            path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                }
            }

            foreach (var item in chosen.Where(i => i.IsDirectory && i.Action is SyncAction.Upload or SyncAction.Download)
                .OrderBy(i => i.RelativePath.Length))
            {
                if (item.Action == SyncAction.Upload)
                {
                    await fs.CreateDirectoryAsync(Core.Remote.RemotePath.Combine(remoteRoot, item.RelativePath), CancellationToken.None);
                }
                else
                {
                    Directory.CreateDirectory(Path.Combine(_localPath, item.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                }
            }

            // Uploads into folders that already exist remotely still need
            // their parents when the plan has only the files.
            foreach (var parent in chosen
                .Where(i => !i.IsDirectory && i.Action == SyncAction.Upload)
                .Select(i => Core.Remote.RemotePath.Parent(Core.Remote.RemotePath.Combine(remoteRoot, i.RelativePath)))
                .Distinct()
                .Where(p => p != remoteRoot))
            {
                await fs.CreateDirectoryAsync(parent, CancellationToken.None);
            }

            _shell.Pool.Return(site, fs);
            fs = null;

            var requests = chosen
                .Where(i => !i.IsDirectory && i.Action is SyncAction.Upload or SyncAction.Download)
                .Select(i => new TransferRequest(
                    site,
                    i.Action == SyncAction.Upload ? TransferDirection.Upload : TransferDirection.Download,
                    Path.Combine(_localPath, i.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                    Core.Remote.RemotePath.Combine(remoteRoot, i.RelativePath),
                    false,
                    (i.Action == SyncAction.Upload ? i.Local?.Size : i.Remote?.Size) ?? 0,
                    ConflictPolicy.Overwrite))
                .ToList();
            _shell.Queue.EnqueueMany(requests);

            Rows.Clear();
            Info = $"Sync started: {Humanise.Count(requests.Count, "file", "files")} queued"
                + (deletes.Count > 0 ? $", {Humanise.Count(deletes.Count, "item", "items")} deleted" : string.Empty)
                + ". Follow progress on the Transfers page.";
            Log.Info($"Sync ran: {requests.Count} transfers, {deletes.Count} deletes");
        }
        catch (Exception ex)
        {
            Problem = "Sync stopped: " + TransferQueue.Describe(ex);
        }
        finally
        {
            if (fs is not null) await ConnectionPool.DiscardAsync(fs);
            Progress = string.Empty;
            _running = false;
            Raise(nameof(Busy));
            Raise(nameof(HasPlan));
            Raise(nameof(ShowEmpty));
            Raise(nameof(PlanSummary));
            Compare.Refresh();
            Run.Refresh();
        }
    }
}
