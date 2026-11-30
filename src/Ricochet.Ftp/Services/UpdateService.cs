using Ricochet.Ftp.Core.Diagnostics;
using Velopack;
using Velopack.Sources;

namespace Ricochet.Ftp.Services;

/// <summary>
/// Checks GitHub Releases for a newer version and installs it on restart.
/// </summary>
/// <remarks>
/// Only an installed copy (from Setup.exe) can update itself. A build run
/// from the repo or the portable zip has nothing for Velopack to replace, so
/// it says so instead of pretending to check.
/// </remarks>
public sealed class UpdateService
{
    public const string RepositoryUrl = "https://github.com/LuciRift/Ricochet-FTP-Client";

    private readonly UpdateManager? _manager;
    private UpdateInfo? _pending;

    public UpdateService()
    {
        try
        {
            _manager = new UpdateManager(new GithubSource(RepositoryUrl, null, false));
        }
        catch (Exception ex)
        {
            Log.Warn("Update manager unavailable: " + ex.Message);
        }
    }

    public bool IsInstalled => _manager?.IsInstalled == true;

    public bool HasDownloaded { get; private set; }

    public string AvailableVersion => _pending?.TargetFullRelease.Version.ToString() ?? string.Empty;

    /// <summary>Checks, downloads anything newer, and returns a sentence for the Settings page.</summary>
    public async Task<string> CheckAndDownloadAsync()
    {
        if (_manager is null || !_manager.IsInstalled)
        {
            return "This copy wasn't installed with Setup, so it can't update itself.";
        }

        try
        {
            _pending = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (_pending is null) return "You have the latest version.";
            await _manager.DownloadUpdatesAsync(_pending).ConfigureAwait(false);
            HasDownloaded = true;
            Log.Info($"Downloaded update {AvailableVersion}");
            return $"Version {AvailableVersion} is downloaded. Restart Ricochet FTP to finish updating.";
        }
        catch (Exception ex)
        {
            Log.Warn("Update check failed: " + ex.Message);
            return "Couldn't check for updates: " + ex.Message;
        }
    }

    public Task ApplyAsync()
    {
        if (_manager is not null && _pending is not null && HasDownloaded)
        {
            _manager.ApplyUpdatesAndRestart(_pending.TargetFullRelease);
        }
        return Task.CompletedTask;
    }
}
