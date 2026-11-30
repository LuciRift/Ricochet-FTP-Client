using System.Collections.ObjectModel;
using System.Diagnostics;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Services;

namespace Ricochet.Ftp.ViewModels;

public sealed class SoundRow(Sound sound, SettingsViewModel owner) : Observable
{
    public Sound Sound { get; } = sound;

    public string Title => SoundPalette.Label(Sound);

    public string ListenName => "Listen to " + Title;

    public bool On
    {
        get => owner.IsSoundOn(Sound);
        set
        {
            owner.SetSound(Sound, value);
            Raise();
        }
    }

    public Command Listen { get; } = new(() => owner.Preview(sound));
}

public sealed class KnownHostRow(KnownHost host, SettingsViewModel owner)
{
    public string Endpoint => host.Endpoint;

    public string Kind => host.Kind == HostKeyKind.Ssh ? $"SSH · {host.Algorithm}" : "TLS certificate";

    public string Fingerprint => host.Fingerprint;

    public string Trusted => "Trusted " + host.TrustedAt.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture);

    public Command Forget { get; } = new(() => owner.Forget(host));
}

/// <summary>The Settings page. Every change is saved straight away.</summary>
public sealed class SettingsViewModel : Observable
{
    private readonly ShellViewModel _shell;
    private readonly Action<Action> _ui;
    private string _updateStatus = string.Empty;

    public SettingsViewModel(ShellViewModel shell, Action<Action> ui)
    {
        _shell = shell;
        _ui = ui;

        foreach (var sound in Enum.GetValues<Sound>()) Sounds.Add(new SoundRow(sound, this));
        LoadHosts();
        shell.KnownHosts.Changed += (_, _) => _ui(LoadHosts);

        foreach (var line in Log.Lines) LogLines.Add(line.ToString());
        Log.Written += line => _ui(() =>
        {
            LogLines.Add(line.ToString());
            while (LogLines.Count > 200) LogLines.RemoveAt(0);
        });

        CheckUpdates = new AsyncCommand(async () =>
        {
            UpdateStatus = "Checking…";
            UpdateStatus = await _shell.CheckForUpdatesAsync(quiet: false);
        });
        OpenLogs = new Command(() => OpenFolder(_shell.Paths.Logs));
        OpenData = new Command(() => OpenFolder(_shell.Paths.Root));
    }

    public ObservableCollection<SoundRow> Sounds { get; } = [];

    public ObservableCollection<KnownHostRow> KnownHosts { get; } = [];

    public ObservableCollection<string> LogLines { get; } = [];

    public AsyncCommand CheckUpdates { get; }

    public Command OpenLogs { get; }

    public Command OpenData { get; }

    public static IReadOnlyList<string> ConflictChoices { get; } =
        (string[])["Ask me each time", "Overwrite", "Overwrite if newer", "Resume when possible", "Keep both (rename)", "Skip"];

    public double Parallelism
    {
        get => _shell.Preferences.Parallelism;
        set
        {
            var n = (int)Math.Round(value);
            if (n == _shell.Preferences.Parallelism) return;
            _shell.Preferences.Parallelism = n;
            _shell.Queue.Parallelism = n;
            Save();
            Raise();
            Raise(nameof(ParallelismLabel));
        }
    }

    public string ParallelismLabel => $"{_shell.Preferences.Parallelism} at once";

    public int ConflictIndex
    {
        get => (int)_shell.Preferences.DefaultConflict;
        set
        {
            if (value < 0) return;
            _shell.Preferences.DefaultConflict = (ConflictPolicy)value;
            _shell.Queue.DefaultPolicy = (ConflictPolicy)value;
            Save();
            Raise();
        }
    }

    public bool Resume
    {
        get => _shell.Preferences.Resume;
        set
        {
            _shell.Preferences.Resume = value;
            _shell.Queue.ResumeEnabled = value;
            Save();
            Raise();
        }
    }

    public bool ShowHidden
    {
        get => _shell.Preferences.ShowHidden;
        set
        {
            _shell.Preferences.ShowHidden = value;
            Save();
            Raise();
            foreach (var row in _shell.Sites.All) row.Session?.ShowListing();
        }
    }

    public bool ConfirmDeletes
    {
        get => _shell.Preferences.ConfirmDeletes;
        set
        {
            _shell.Preferences.ConfirmDeletes = value;
            Save();
            Raise();
        }
    }

    public bool CheckForUpdates
    {
        get => _shell.Preferences.CheckForUpdates;
        set
        {
            _shell.Preferences.CheckForUpdates = value;
            Save();
            Raise();
        }
    }

    public bool Muted
    {
        get => _shell.Preferences.Muted;
        set
        {
            _shell.Preferences.Muted = value;
            _shell.Sounds.Muted = value;
            Save();
            Raise();
        }
    }

    public bool OnlyWhenUnfocused
    {
        get => _shell.Preferences.OnlyWhenUnfocused;
        set
        {
            _shell.Preferences.OnlyWhenUnfocused = value;
            _shell.Sounds.OnlyWhenUnfocused = value;
            Save();
            Raise();
        }
    }

    /// <summary>0 to 100 for the slider.</summary>
    public double Volume
    {
        get => _shell.Preferences.Volume * 100;
        set
        {
            _shell.Preferences.Volume = Math.Clamp(value / 100, 0, 1);
            _shell.Sounds.Volume = _shell.Preferences.Volume;
            Save();
            Raise();
        }
    }

    public string Version => ShellViewModel.Version;

    public string InstallKind => _shell.Updates.IsInstalled
        ? "Installed copy. Updates download from GitHub Releases."
        : "Running from a build or the portable zip, so it can't update itself. Download new versions from GitHub Releases.";

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => Set(ref _updateStatus, value);
    }

    public string DataFolder => _shell.Paths.Root;

    public bool HasKnownHosts => KnownHosts.Count > 0;

    internal bool IsSoundOn(Sound sound) => _shell.Sounds.Enabled.TryGetValue(sound, out var on) ? on : SoundPalette.DefaultOn(sound);

    internal void SetSound(Sound sound, bool on)
    {
        _shell.Sounds.Enabled[sound] = on;
        _shell.Preferences.Sounds[sound.ToString()] = on;
        Save();
    }

    internal void Preview(Sound sound) => _shell.Sounds.Preview(sound);

    internal async void Forget(KnownHost host)
    {
        var sure = await _shell.Prompt.ConfirmAsync(
            "SECURITY",
            $"Forget {host.Endpoint}?",
            "The next connection will show this server's fingerprint and ask you to trust it again.",
            "Forget");
        if (sure) _shell.KnownHosts.Forget(host.Endpoint, host.Kind);
    }

    private void LoadHosts()
    {
        KnownHosts.Clear();
        foreach (var host in _shell.KnownHosts.All.OrderBy(h => h.Endpoint, StringComparer.OrdinalIgnoreCase))
        {
            KnownHosts.Add(new KnownHostRow(host, this));
        }
        Raise(nameof(HasKnownHosts));
    }

    private void Save() => _shell.SavePreferences();

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}
