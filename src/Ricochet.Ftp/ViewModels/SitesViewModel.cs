using System.Collections.ObjectModel;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Import;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Design;

namespace Ricochet.Ftp.ViewModels;

/// <summary>A saved site in the list column.</summary>
public sealed class SiteRow : Observable
{
    private Site _site;
    private BrowserViewModel? _session;
    private string _when = string.Empty;

    public SiteRow(Site site)
    {
        _site = site;
        Tick();
    }

    public Site Site
    {
        get => _site;
        set
        {
            _site = value;
            Raise(string.Empty);
            Tick();
        }
    }

    public Guid Id => _site.Id;

    public string Name => _site.Name;

    public string Address => _site.Address;

    public string ProtocolLabel => _site.ProtocolLabel;

    public string Glyph => Glyphs.For(_site);

    public string Group => _site.Group ?? string.Empty;

    public bool HasGroup => !string.IsNullOrEmpty(_site.Group);

    public string RemoteFolderLabel => string.IsNullOrWhiteSpace(_site.RemotePath) ? "The server's home folder" : _site.RemotePath;

    public string LocalFolderLabel => string.IsNullOrWhiteSpace(_site.LocalPath) ? "Your Downloads folder" : _site.LocalPath;

    public bool HasNotes => !string.IsNullOrWhiteSpace(_site.Notes);

    public string NotesLabel => _site.Notes ?? string.Empty;

    /// <summary>The open connection to this site, if any.</summary>
    public BrowserViewModel? Session
    {
        get => _session;
        set
        {
            if (_session is not null) _session.PropertyChanged -= OnSession;
            _session = value;
            if (_session is not null) _session.PropertyChanged += OnSession;
            Raise();
            RaiseStatus();
        }
    }

    public string StatusLabel => _session?.ShortState ?? "Offline";

    public string StatusTone => _session?.Tone ?? "muted";

    public bool IsLive => _session?.IsConnected == true;

    public string When
    {
        get => _when;
        private set => Set(ref _when, value);
    }

    public void Tick() => When = Humanise.Ago(_site.LastConnected);

    public bool Matches(string filter, string tab)
    {
        var tabOk = tab switch
        {
            "ftp" => _site.Protocol == Protocol.Ftp,
            "sftp" => _site.Protocol == Protocol.Sftp,
            "cloud" => _site.Protocol is Protocol.WebDav or Protocol.S3,
            _ => true,
        };
        if (!tabOk) return false;
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return Contains(_site.Name) || Contains(_site.Host) || Contains(_site.User) || Contains(_site.Group) || Contains(_site.Bucket);

        bool Contains(string? value) => value?.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) == true;
    }

    private void OnSession(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BrowserViewModel.State) or nameof(BrowserViewModel.ShortState) or "") RaiseStatus();
    }

    private void RaiseStatus()
    {
        Raise(nameof(StatusLabel));
        Raise(nameof(StatusTone));
        Raise(nameof(IsLive));
    }
}

/// <summary>
/// The Sites page: saved sites on the left, the selected one on the right.
/// </summary>
/// <remarks>
/// Built on the support console's queue page: the list is the conversation
/// queue, the browser is the open thread. Several sites can be connected at
/// once, each with its own session; selecting a row shows its session.
/// </remarks>
public sealed class SitesViewModel : Observable, IAsyncDisposable
{
    private readonly ShellViewModel _shell;
    private readonly Action<Action> _ui;
    private string _filter = string.Empty;
    private string _tab = "all";
    private SiteRow? _selected;
    private string _notice = string.Empty;
    private string _noticeKind = "Info";

    public SitesViewModel(ShellViewModel shell, Action<Action> ui)
    {
        _shell = shell;
        _ui = ui;
        Editor = new SiteEditorViewModel(shell, this);

        foreach (var site in shell.Store.All.OrderBy(s => s.Group).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            All.Add(new SiteRow(site));
        }
        ApplyFilter();

        NewSite = new Command(() => Editor.OpenNew());
        Edit = new Command(() => { if (Selected is not null) Editor.OpenEdit(Selected.Site); }, () => Selected is not null);
        Delete = new AsyncCommand(DeleteSelectedAsync, () => Selected is not null);
        Connect = new AsyncCommand(ConnectSelectedAsync, () => Selected is not null && Selected.Session?.IsConnected != true);
        Disconnect = new AsyncCommand(DisconnectSelectedAsync, () => Selected?.Session is not null);
        ImportFileZilla = new AsyncCommand(() => ImportAsync(FileZillaImporter.DefaultPath));
        DismissNotice = new Command(() => Notice = string.Empty);
    }

    public ObservableCollection<SiteRow> All { get; } = [];

    public ObservableCollection<SiteRow> Visible { get; } = [];

    public SiteEditorViewModel Editor { get; }

    public Command NewSite { get; }

    public Command Edit { get; }

    public AsyncCommand Delete { get; }

    public AsyncCommand Connect { get; }

    public AsyncCommand Disconnect { get; }

    public AsyncCommand ImportFileZilla { get; }

    public Command DismissNotice { get; }

    public string Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value)) ApplyFilter();
        }
    }

    public string Tab
    {
        get => _tab;
        set
        {
            if (Set(ref _tab, value)) ApplyFilter();
        }
    }

    public SiteRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Raise(nameof(HasSelection));
            Raise(nameof(Current));
            Raise(nameof(ShowSiteCard));
            Raise(nameof(ShowBrowser));
            Raise(nameof(ShowNothing));
            if (Editor.IsOpen && value is not null && Editor.EditingId != value.Id) Editor.Close();
            Edit.Refresh();
            Delete.Refresh();
            Connect.Refresh();
            Disconnect.Refresh();
        }
    }

    public bool HasSelection => _selected is not null;

    /// <summary>The selected site's session, which the right-hand column shows.</summary>
    public BrowserViewModel? Current => _selected?.Session;

    public bool ShowSiteCard => _selected is not null && _selected.Session is null && !Editor.IsOpen;

    public bool ShowBrowser => _selected?.Session is not null && !Editor.IsOpen;

    public bool ShowNothing => _selected is null && !Editor.IsOpen;

    public bool ShowEmpty => Visible.Count == 0;

    public string EmptyTitle => All.Count == 0 ? "No sites yet" : "Nothing matches";

    public string EmptyMessage => All.Count == 0
        ? "Add your first server with New site, or bring your sites across from FileZilla with Import."
        : "No saved site matches that search or filter.";

    /// <summary>A page-level notice under the header (imports, errors).</summary>
    public string Notice
    {
        get => _notice;
        set
        {
            if (Set(ref _notice, value)) Raise(nameof(HasNotice));
        }
    }

    public string NoticeKind
    {
        get => _noticeKind;
        set => Set(ref _noticeKind, value);
    }

    public bool HasNotice => Notice.Length > 0;

    public int LiveCount => All.Count(row => row.IsLive);

    public void Tick()
    {
        foreach (var row in All) row.Tick();
    }

    internal void RaiseLayout()
    {
        Raise(nameof(ShowSiteCard));
        Raise(nameof(ShowBrowser));
        Raise(nameof(ShowNothing));
        Raise(nameof(Current));
        Connect.Refresh();
        Disconnect.Refresh();
        _shell.UpdateConnection();
    }

    internal void Saved(Site site)
    {
        var row = All.FirstOrDefault(r => r.Id == site.Id);
        if (row is null)
        {
            row = new SiteRow(site);
            All.Add(row);
        }
        else
        {
            row.Site = site;
        }
        ApplyFilter();
        Selected = row;
        _shell.Sync.RefreshSites();
        _ = _shell.Pool.ForgetAsync(site.Id);
    }

    private void ApplyFilter()
    {
        var keep = Selected;
        Visible.Clear();
        foreach (var row in All
            .Where(r => r.Matches(_filter, _tab))
            .OrderBy(r => r.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Visible.Add(row);
        }
        if (keep is not null && Visible.Contains(keep)) Selected = keep;
        Raise(nameof(ShowEmpty));
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyMessage));
    }

    public async Task ConnectAsync(SiteRow row)
    {
        if (row.Session is null)
        {
            row.Session = new BrowserViewModel(_shell, row.Site, _ui);
            row.Session.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(BrowserViewModel.State) or nameof(BrowserViewModel.StateLabel))
                {
                    _shell.UpdateConnection();
                    Raise(nameof(LiveCount));
                    Connect.Refresh();
                    Disconnect.Refresh();
                }
            };
        }
        RaiseLayout();
        await row.Session.ConnectAsync();
        if (row.Session?.IsConnected == true)
        {
            _shell.Store.Touch(row.Id);
            row.Site = _shell.Store.Find(row.Id) ?? row.Site;
        }
        RaiseLayout();
    }

    private Task ConnectSelectedAsync() => Selected is null ? Task.CompletedTask : ConnectAsync(Selected);

    private async Task DisconnectSelectedAsync()
    {
        var row = Selected;
        if (row?.Session is null) return;
        var session = row.Session;
        row.Session = null;
        RaiseLayout();
        await session.DisposeAsync();
    }

    private async Task DeleteSelectedAsync()
    {
        var row = Selected;
        if (row is null) return;
        var sure = await _shell.Prompt.ConfirmAsync(
            "SITE MANAGER",
            $"Delete {row.Name}?",
            "The site and its saved password are removed from this PC. Nothing on the server is touched.",
            "Delete site",
            danger: true);
        if (!sure) return;

        if (row.Session is not null) await row.Session.DisposeAsync();
        _shell.Store.Delete(row.Id);
        All.Remove(row);
        Selected = null;
        ApplyFilter();
        _shell.Sync.RefreshSites();
        Log.Info($"Deleted site {row.Name}");
    }

    /// <summary>Imports FileZilla's sites, skipping any already here with the
    /// same host, port, user and protocol.</summary>
    public async Task ImportAsync(string path)
    {
        if (!File.Exists(path))
        {
            NoticeKind = "Warn";
            Notice = $"FileZilla's site list wasn't found at {path}. Is FileZilla installed for this Windows user?";
            return;
        }

        ImportResult result;
        try
        {
            result = await Task.Run(() => FileZillaImporter.ReadFile(path));
        }
        catch (Exception ex)
        {
            NoticeKind = "Bad";
            Notice = "FileZilla's site list couldn't be read: " + ex.Message;
            return;
        }

        var existing = All.Select(r => Key(r.Site)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = result.Sites.Where(s => !existing.Contains(Key(s.Site))).ToList();
        var duplicates = result.Sites.Count - fresh.Count;

        if (fresh.Count == 0)
        {
            NoticeKind = "Info";
            Notice = result.Sites.Count == 0
                ? "FileZilla has no saved sites to import."
                : "Every site in FileZilla is already here.";
            return;
        }

        var sure = await _shell.Prompt.ConfirmAsync(
            "IMPORT",
            $"Import {Humanise.Count(fresh.Count, "site", "sites")} from FileZilla?",
            "Saved passwords move into Windows Credential Manager. FileZilla's own file isn't changed."
                + (duplicates > 0 ? $" {Humanise.Count(duplicates, "site is", "sites are")} already here and will be skipped." : string.Empty),
            "Import",
            detail: string.Join('\n', fresh.Take(12).Select(s => $"{s.Site.ProtocolLabel,-6} {s.Site.Name}"))
                + (fresh.Count > 12 ? $"\n… and {fresh.Count - 12} more" : string.Empty));
        if (!sure) return;

        _shell.Store.SaveMany(fresh.Select(s => (s.Site, s.Password)));
        foreach (var imported in fresh) All.Add(new SiteRow(imported.Site));
        ApplyFilter();
        _shell.Sync.RefreshSites();

        var needPassword = fresh.Count(s => s.Warning is not null);
        var skipped = result.Skipped.Count;
        NoticeKind = needPassword > 0 || skipped > 0 ? "Warn" : "Info";
        Notice = $"Imported {Humanise.Count(fresh.Count, "site", "sites")}."
            + (needPassword > 0 ? $" {Humanise.Count(needPassword, "needs its", "need their")} password entered once (FileZilla kept them encrypted or asked each time)." : string.Empty)
            + (skipped > 0 ? $" Skipped {Humanise.Count(skipped, "site", "sites")} using FileZilla Pro protocols." : string.Empty);
        Log.Info($"Imported {fresh.Count} sites from FileZilla");

        static string Key(Site s) => $"{s.Protocol}|{s.Host}|{s.EffectivePort}|{s.User}";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var row in All.Where(r => r.Session is not null).ToList())
        {
            var session = row.Session!;
            row.Session = null;
            await session.DisposeAsync();
        }
    }
}
