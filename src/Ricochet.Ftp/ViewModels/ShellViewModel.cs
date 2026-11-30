using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Editing;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Storage;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Design;
using Ricochet.Ftp.Services;

namespace Ricochet.Ftp.ViewModels;

/// <summary>
/// Everything the window shows, and the services behind it.
/// </summary>
/// <remarks>
/// No DI container, as in the support console: the shell builds its
/// services once and hands them to the pages' view models. Every view model
/// takes the UI dispatcher as an <c>Action&lt;Action&gt;</c> so it can be
/// tested without a window.
/// </remarks>
public sealed class ShellViewModel : Observable, IAsyncDisposable
{
    private readonly Action<Action> _ui;
    private string _connection = "Not connected";
    private bool _live;
    private string _activeSite = "No site open";
    private string _speed = "Idle";
    private string _speedDetail = "Nothing transferring";
    private string _updateNotice = string.Empty;

    public ShellViewModel(Action<Action> ui, AppPaths? paths = null)
    {
        _ui = ui;
        Paths = paths ?? AppPaths.Default;
        Log.UseFolder(Paths.Logs);
        Log.Info($"Ricochet FTP {Version} starting");

        Preferences = Preferences.Load(Paths);
        Secrets = new WindowsCredentialStore();
        KnownHosts = new KnownHosts(Paths.KnownHosts);
        Store = new SiteStore(Paths.Sites, Secrets);
        Prompt = new PromptViewModel(ui);
        Factory = new RemoteFileSystemFactory(Secrets, KnownHosts, Prompt);
        Pool = new ConnectionPool(Factory);
        Queue = new TransferQueue(Pool)
        {
            Parallelism = Preferences.Parallelism,
            DefaultPolicy = Preferences.DefaultConflict,
            ResumeEnabled = Preferences.Resume,
            AskConflict = Prompt.AskConflictAsync,
        };
        Editor = new RemoteEditor(Pool, Paths.EditCache);
        Sounds = new SoundService
        {
            Muted = Preferences.Muted,
            Volume = Preferences.Volume,
            OnlyWhenUnfocused = Preferences.OnlyWhenUnfocused,
        };
        foreach (var (name, on) in Preferences.Sounds)
        {
            if (Enum.TryParse<Sound>(name, out var sound)) Sounds.Enabled[sound] = on;
        }
        Updates = new UpdateService();

        Transfers = new TransfersViewModel(this, ui);
        Sites = new SitesViewModel(this, ui);
        Sync = new SyncViewModel(this, ui);
        Settings = new SettingsViewModel(this, ui);

        Sites.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SitesViewModel.Current) or nameof(SitesViewModel.Selected)) UpdateConnection();
        };

        Queue.Start();
        ApplyUpdate = new AsyncCommand(Updates.ApplyAsync, () => Updates.HasDownloaded);
    }

    public AppPaths Paths { get; }

    public Preferences Preferences { get; }

    public ICredentialStore Secrets { get; }

    public KnownHosts KnownHosts { get; }

    public SiteStore Store { get; }

    public PromptViewModel Prompt { get; }

    public IRemoteFileSystemFactory Factory { get; }

    public ConnectionPool Pool { get; }

    public TransferQueue Queue { get; }

    public RemoteEditor Editor { get; }

    public SoundService Sounds { get; }

    public UpdateService Updates { get; }

    public SitesViewModel Sites { get; }

    public TransfersViewModel Transfers { get; }

    public SyncViewModel Sync { get; }

    public SettingsViewModel Settings { get; }

    public static string Version =>
        typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>The status pill's words for the selected site.</summary>
    public string Connection
    {
        get => _connection;
        private set => Set(ref _connection, value);
    }

    public bool Live
    {
        get => _live;
        private set => Set(ref _live, value);
    }

    public string ActiveSite
    {
        get => _activeSite;
        private set => Set(ref _activeSite, value);
    }

    /// <summary>The rail's readout: total speed across every transfer.</summary>
    public string Speed
    {
        get => _speed;
        private set => Set(ref _speed, value);
    }

    public string SpeedDetail
    {
        get => _speedDetail;
        private set => Set(ref _speedDetail, value);
    }

    public string UpdateNotice
    {
        get => _updateNotice;
        private set
        {
            if (Set(ref _updateNotice, value)) Raise(nameof(HasUpdate));
        }
    }

    public bool HasUpdate => UpdateNotice.Length > 0;

    public AsyncCommand ApplyUpdate { get; }

    public void SavePreferences()
    {
        try
        {
            Preferences.Save(Paths);
        }
        catch (IOException ex)
        {
            Log.Warn("Couldn't save preferences: " + ex.Message);
        }
    }

    /// <summary>Four times a second from the window's timer.</summary>
    public void Tick()
    {
        Transfers.Refresh();

        var speed = Transfers.TotalSpeed;
        var active = Queue.ActiveCount;
        Speed = active == 0 ? "Idle" : speed > 1 ? Humanise.Speed(speed) : "Starting…";
        SpeedDetail = active == 0
            ? "Nothing transferring"
            : Humanise.Count(active, "transfer", "transfers") + " in the queue";
    }

    /// <summary>Every few seconds: relative times and idle connections.</summary>
    public void SlowTick()
    {
        Sites.Tick();
        _ = Pool.TrimAsync();
    }

    public async Task StartAsync()
    {
        if (!Preferences.CheckForUpdates) return;
        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await CheckForUpdatesAsync(quiet: true).ConfigureAwait(false);
    }

    public async Task<string> CheckForUpdatesAsync(bool quiet)
    {
        var status = await Updates.CheckAndDownloadAsync().ConfigureAwait(false);
        _ui(() =>
        {
            if (Updates.HasDownloaded)
            {
                UpdateNotice = $"Ricochet FTP {Updates.AvailableVersion} is ready. Restart to update.";
                ApplyUpdate.Refresh();
            }
        });
        if (!quiet) Log.Info("Update check: " + status);
        return status;
    }

    internal void UpdateConnection()
    {
        var session = Sites.Current;
        if (session is null)
        {
            Connection = "Not connected";
            Live = false;
            ActiveSite = Sites.Selected?.Name ?? "No site open";
            return;
        }
        ActiveSite = session.Site.Name;
        Connection = session.StateLabel;
        Live = session.IsConnected;
    }

    public async ValueTask DisposeAsync()
    {
        await Sites.DisposeAsync().ConfigureAwait(false);
        await Editor.DisposeAsync().ConfigureAwait(false);
        await Queue.DisposeAsync().ConfigureAwait(false);
        await Pool.DisposeAsync().ConfigureAwait(false);
        Sounds.Dispose();
    }
}
