using System.Collections.ObjectModel;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Editing;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Design;
using Ricochet.Ftp.Services;

namespace Ricochet.Ftp.ViewModels;

public enum SessionState
{
    Idle,
    Connecting,
    Connected,
    Failed,
}

/// <summary>One entry in a remote folder.</summary>
public sealed class FileRow(RemoteEntry entry)
{
    public RemoteEntry Entry { get; } = entry;

    public string Name => Entry.Name;

    public string Glyph => Glyphs.For(Entry.Kind, Entry.Name);

    public bool IsDirectory => Entry.IsDirectory;

    public string SizeLabel => Entry.IsDirectory ? "Folder" : Humanise.Bytes(Entry.Size);

    public string ModifiedLabel => Humanise.Modified(Entry.Modified);

    public string ModifiedFull => Humanise.FullStamp(Entry.Modified);

    public string Permissions => Entry.Permissions ?? string.Empty;

    public double Dim => Entry.IsHidden ? 0.6 : 1;
}

/// <summary>One segment of the breadcrumb path bar.</summary>
public sealed class CrumbRow(string name, string path, bool isLast, BrowserViewModel owner)
{
    public string Name { get; } = name;

    public string Path { get; } = path;

    public bool IsLast { get; } = isLast;

    public bool ShowChevron => !IsLast;

    public Command Go { get; } = new(() => _ = owner.NavigateAsync(path));
}

/// <summary>
/// An open connection to one site, and the folder being looked at.
/// </summary>
/// <remarks>
/// <para>
/// The browser has its own connection, separate from the transfer queue's,
/// so listing a folder never waits behind a large upload. Operations on it
/// run one at a time.
/// </para>
/// <para>
/// When a listing fails because the connection dropped (servers time out
/// idle FTP sessions all the time), it reconnects once and tries again
/// before saying anything.
/// </para>
/// </remarks>
public sealed class BrowserViewModel : Observable, IAsyncDisposable
{
    private readonly ShellViewModel _shell;
    private readonly Action<Action> _ui;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private IRemoteFileSystem? _fs;
    private SessionState _state = SessionState.Idle;
    private string _path = RemotePath.Root;
    private bool _loading;
    private string _problem = string.Empty;
    private string _info = string.Empty;
    private string _localFolder;
    private int _refreshQueued;
    private List<RemoteEntry> _listing = [];

    public BrowserViewModel(ShellViewModel shell, Site site, Action<Action> ui)
    {
        _shell = shell;
        _ui = ui;
        Site = site;
        _localFolder = site.LocalPath
            ?? shell.Preferences.LastLocalFolder
            ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        Up = new AsyncCommand(() => NavigateAsync(RemotePath.Parent(Path)), () => IsConnected && Path != RemotePath.Root);
        Refresh = new AsyncCommand(() => NavigateAsync(Path), () => IsConnected);
        NewFolder = new AsyncCommand(NewFolderAsync, () => IsConnected);
        Reconnect = new AsyncCommand(ConnectAsync, () => _state is SessionState.Failed or SessionState.Idle);
        DismissInfo = new Command(() => Info = string.Empty);

        _shell.Queue.Changed += OnTransferChanged;
        _shell.Editor.Activity += OnEditActivity;
    }

    public Site Site { get; }

    public AsyncCommand Up { get; }

    public AsyncCommand Refresh { get; }

    public AsyncCommand NewFolder { get; }

    public AsyncCommand Reconnect { get; }

    public Command DismissInfo { get; }

    public ObservableCollection<FileRow> Entries { get; } = [];

    public ObservableCollection<CrumbRow> Crumbs { get; } = [];

    public SessionState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(IsConnected));
            Raise(nameof(IsConnecting));
            Raise(nameof(IsFailed));
            Raise(nameof(StateLabel));
            Raise(nameof(ShortState));
            Raise(nameof(Tone));
            Raise(nameof(ShowEmptyFolder));
            Up.Refresh();
            Refresh.Refresh();
            NewFolder.Refresh();
            Reconnect.Refresh();
        }
    }

    public bool IsConnected => _state == SessionState.Connected;

    public bool IsConnecting => _state == SessionState.Connecting;

    public bool IsFailed => _state == SessionState.Failed;

    public string StateLabel => _state switch
    {
        SessionState.Connecting => "Connecting…",
        SessionState.Connected => "Connected",
        SessionState.Failed => "Connection failed",
        _ => "Not connected",
    };

    public string ShortState => _state switch
    {
        SessionState.Connecting => "Connecting",
        SessionState.Connected => "Live",
        SessionState.Failed => "Failed",
        _ => "Offline",
    };

    public string Tone => _state switch
    {
        SessionState.Connected => "ok",
        SessionState.Failed => "bad",
        SessionState.Connecting => "accent",
        _ => "muted",
    };

    public string Path
    {
        get => _path;
        private set
        {
            if (!Set(ref _path, value) && Crumbs.Count > 0) return;
            Crumbs.Clear();
            var segments = RemotePath.Segments(value);
            for (var i = 0; i < segments.Count; i++)
            {
                Crumbs.Add(new CrumbRow(segments[i].Name, segments[i].Path, i == segments.Count - 1, this));
            }
            Up.Refresh();
        }
    }

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (Set(ref _loading, value)) Raise(nameof(ShowEmptyFolder));
        }
    }

    public bool ShowEmptyFolder => IsConnected && !Loading && Entries.Count == 0 && !HasProblem;

    public string Problem
    {
        get => _problem;
        private set
        {
            if (!Set(ref _problem, value)) return;
            Raise(nameof(HasProblem));
            Raise(nameof(ShowEmptyFolder));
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

    /// <summary>Where downloads go.</summary>
    public string LocalFolder
    {
        get => _localFolder;
        set
        {
            if (!Set(ref _localFolder, value)) return;
            _shell.Preferences.LastLocalFolder = value;
            _shell.SavePreferences();
        }
    }

    public string Summary
    {
        get
        {
            var folders = Entries.Count(e => e.IsDirectory);
            var files = Entries.Count - folders;
            var size = Entries.Where(e => !e.IsDirectory).Sum(e => e.Entry.Size);
            return $"{Humanise.Count(folders, "folder", "folders")} · {Humanise.Count(files, "file", "files")} · {Humanise.Bytes(size)}";
        }
    }

    public async Task ConnectAsync()
    {
        if (_state is SessionState.Connecting or SessionState.Connected) return;
        State = SessionState.Connecting;
        Problem = string.Empty;

        await _busy.WaitAsync();
        try
        {
            if (_fs is not null) await ConnectionPool.DiscardAsync(_fs);
            _fs = _shell.Factory.Create(Site);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await _fs.ConnectAsync(timeout.Token);
            State = SessionState.Connected;
            _shell.Sounds.Play(Sound.Connected);
            Log.Info($"Connected to {Site.Name} ({Site.ProtocolLabel} {Site.Host})");
        }
        catch (Exception ex)
        {
            State = SessionState.Failed;
            Problem = "Couldn't connect: " + TransferQueue.Describe(ex);
            _shell.Sounds.Play(Sound.Error);
            Log.Warn($"Couldn't connect to {Site.Name}: {ex.Message}");
            return;
        }
        finally
        {
            _busy.Release();
        }

        var start = string.IsNullOrWhiteSpace(Site.RemotePath) ? _fs!.HomePath : Site.RemotePath;
        await NavigateAsync(start);
    }

    public async Task NavigateAsync(string path)
    {
        if (_fs is null || !IsConnected) return;
        var target = RemotePath.Normalize(path);
        Loading = true;
        Problem = string.Empty;
        try
        {
            var listing = await RunAsync(fs => fs.ListAsync(target, CancellationToken.None));
            _listing = listing.ToList();
            Path = target;
            ShowListing();
        }
        catch (Exception ex)
        {
            Problem = $"Couldn't open {target}: {TransferQueue.Describe(ex)}";
            Log.Warn($"Listing {target} on {Site.Name} failed: {ex.Message}");
        }
        finally
        {
            Loading = false;
        }
    }

    /// <summary>Applies the hidden-files setting and sorts: folders first, then by name.</summary>
    public void ShowListing()
    {
        Entries.Clear();
        foreach (var entry in _listing
            .Where(e => _shell.Preferences.ShowHidden || !e.IsHidden)
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Entries.Add(new FileRow(entry));
        }
        Raise(nameof(Summary));
        Raise(nameof(ShowEmptyFolder));
    }

    public async Task OpenAsync(FileRow row)
    {
        if (row.IsDirectory) await NavigateAsync(row.Entry.FullPath);
        else await EditAsync(row);
    }

    public void Download(IReadOnlyList<FileRow> rows, string? into = null)
    {
        if (rows.Count == 0)
        {
            Info = "Select the files or folders to download first.";
            return;
        }
        var folder = into ?? LocalFolder;
        _shell.Queue.EnqueueMany(rows.Select(row => new TransferRequest(
            Site,
            TransferDirection.Download,
            System.IO.Path.Combine(folder, TransferQueue.LocalSafe(row.Name)),
            row.Entry.FullPath,
            row.IsDirectory,
            row.Entry.Size)));
        Info = $"Downloading {Humanise.Count(rows.Count, "item", "items")} to {folder}.";
    }

    /// <summary>Uploads local files and folders into the current folder.</summary>
    public void Upload(IEnumerable<string> localPaths)
    {
        var requests = new List<TransferRequest>();
        foreach (var local in localPaths)
        {
            var isDirectory = Directory.Exists(local);
            if (!isDirectory && !File.Exists(local)) continue;
            var name = System.IO.Path.GetFileName(local.TrimEnd('\\', '/'));
            requests.Add(new TransferRequest(
                Site,
                TransferDirection.Upload,
                local,
                RemotePath.Combine(Path, name),
                isDirectory,
                isDirectory ? 0 : new FileInfo(local).Length));
        }
        if (requests.Count == 0) return;
        _shell.Queue.EnqueueMany(requests);
        Info = $"Uploading {Humanise.Count(requests.Count, "item", "items")} to {Path}.";
    }

    public async Task EditAsync(FileRow row)
    {
        if (row.IsDirectory) return;
        if (row.Entry.Size > 50L * 1024 * 1024)
        {
            var sure = await _shell.Prompt.ConfirmAsync(
                "EDIT", $"{row.Name} is {Humanise.Bytes(row.Entry.Size)}",
                "It will be downloaded in full before it opens. Download it instead if you only want a copy.",
                "Open anyway");
            if (!sure) return;
        }
        try
        {
            Info = $"Opening {row.Name}…";
            await _shell.Editor.OpenAsync(Site, row.Entry.FullPath, CancellationToken.None);
            Info = $"{row.Name} is open. Every time you save it, it's uploaded back here.";
        }
        catch (Exception ex)
        {
            Info = string.Empty;
            Problem = $"Couldn't open {row.Name}: {TransferQueue.Describe(ex)}";
        }
    }

    public async Task RenameAsync(FileRow row)
    {
        var name = await _shell.Prompt.AskTextAsync(
            "RENAME", $"Rename {row.Name}", "Enter the new name. It stays in the same folder.", "Rename", row.Name, "New name");
        if (name is null || name == row.Name) return;
        if (name.Contains('/'))
        {
            Problem = "A name can't contain a slash.";
            return;
        }
        await OperateAsync(
            fs => fs.RenameAsync(row.Entry.FullPath, RemotePath.Combine(Path, name), CancellationToken.None),
            $"Couldn't rename {row.Name}");
    }

    public async Task DeleteAsync(IReadOnlyList<FileRow> rows)
    {
        if (rows.Count == 0) return;
        if (_shell.Preferences.ConfirmDeletes)
        {
            var folders = rows.Count(r => r.IsDirectory);
            var sure = await _shell.Prompt.ConfirmAsync(
                "DELETE",
                rows.Count == 1 ? $"Delete {rows[0].Name}?" : $"Delete {rows.Count} items?",
                "This deletes from the server and can't be undone."
                    + (folders > 0 ? " Folders are deleted with everything inside them." : string.Empty),
                "Delete",
                danger: true,
                detail: string.Join('\n', rows.Take(10).Select(r => (r.IsDirectory ? "📁 " : "   ") + r.Name))
                    + (rows.Count > 10 ? $"\n… and {rows.Count - 10} more" : string.Empty));
            if (!sure) return;
        }

        foreach (var row in rows)
        {
            var ok = await OperateAsync(
                fs => row.IsDirectory
                    ? fs.DeleteDirectoryAsync(row.Entry.FullPath, CancellationToken.None)
                    : fs.DeleteFileAsync(row.Entry.FullPath, CancellationToken.None),
                $"Couldn't delete {row.Name}",
                refresh: false);
            if (!ok) break;
        }
        Log.Info($"Deleted {rows.Count} item(s) in {Path} on {Site.Name}");
        await NavigateAsync(Path);
    }

    private async Task NewFolderAsync()
    {
        var name = await _shell.Prompt.AskTextAsync(
            "NEW FOLDER", "New folder", $"Create a folder in {Path}.", "Create", string.Empty, "Folder name");
        if (name is null) return;
        await OperateAsync(fs => fs.CreateDirectoryAsync(RemotePath.Combine(Path, name), CancellationToken.None), $"Couldn't create {name}");
    }

    private async Task<bool> OperateAsync(Func<IRemoteFileSystem, Task> work, string failure, bool refresh = true)
    {
        Problem = string.Empty;
        try
        {
            await RunAsync(async fs =>
            {
                await work(fs);
                return true;
            });
            if (refresh) await NavigateAsync(Path);
            return true;
        }
        catch (Exception ex)
        {
            Problem = $"{failure}: {TransferQueue.Describe(ex)}";
            _shell.Sounds.Play(Sound.Error);
            return false;
        }
    }

    /// <summary>Runs one operation on the browsing connection, reconnecting
    /// once if the server dropped it.</summary>
    private async Task<T> RunAsync<T>(Func<IRemoteFileSystem, Task<T>> work)
    {
        await _busy.WaitAsync();
        try
        {
            if (_fs is null) throw new InvalidOperationException("Not connected.");
            try
            {
                if (!_fs.IsConnected) await ReconnectQuietlyAsync();
                return await work(_fs);
            }
            catch (Exception ex) when (TransferQueue.IsTransient(ex) && !_fs.IsConnected)
            {
                Log.Info($"Connection to {Site.Name} dropped; reconnecting");
                await ReconnectQuietlyAsync();
                return await work(_fs);
            }
        }
        finally
        {
            _busy.Release();
        }
    }

    private async Task ReconnectQuietlyAsync()
    {
        if (_fs is not null) await ConnectionPool.DiscardAsync(_fs);
        _fs = _shell.Factory.Create(Site);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await _fs.ConnectAsync(timeout.Token);
    }

    /// <summary>Refreshes the folder when an upload into it finishes, at most
    /// once a second however many files land.</summary>
    private void OnTransferChanged(TransferItem item)
    {
        if (item.Site.Id != Site.Id || item.Direction != TransferDirection.Upload || item.State != TransferState.Done) return;
        if (RemotePath.Parent(item.RemotePath) != Path) return;
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Task.Delay(1000).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            _ui(() => _ = NavigateAsync(Path));
        }, TaskScheduler.Default);
    }

    private void OnEditActivity(EditEvent e)
    {
        if (e.Site.Id != Site.Id) return;
        _ui(() =>
        {
            switch (e.Kind)
            {
                case EditEventKind.Uploaded:
                    Info = $"Saved {RemotePath.Name(e.RemotePath)} to the server at {DateTime.Now:HH:mm:ss}.";
                    _shell.Sounds.Play(Sound.EditSaved);
                    if (RemotePath.Parent(e.RemotePath) == Path) _ = NavigateAsync(Path);
                    break;
                case EditEventKind.Failed:
                    Problem = $"Couldn't save {RemotePath.Name(e.RemotePath)} to the server: {e.Message}";
                    _shell.Sounds.Play(Sound.Error);
                    break;
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _shell.Queue.Changed -= OnTransferChanged;
        _shell.Editor.Activity -= OnEditActivity;
        var wasConnected = IsConnected;
        State = SessionState.Idle;
        if (_fs is not null) await ConnectionPool.DiscardAsync(_fs);
        _fs = null;
        if (wasConnected)
        {
            _shell.Sounds.Play(Sound.Disconnected);
            Log.Info($"Disconnected from {Site.Name}");
        }
    }
}
