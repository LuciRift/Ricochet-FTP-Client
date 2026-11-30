using Ricochet.Ftp.Core.Transfers;

namespace Ricochet.Ftp.Core.Storage;

/// <summary>Everything on the Settings page, saved as <c>preferences.json</c>.</summary>
public sealed class Preferences
{
    public int Parallelism { get; set; } = 3;

    public ConflictPolicy DefaultConflict { get; set; } = ConflictPolicy.Ask;

    public bool Resume { get; set; } = true;

    public bool ShowHidden { get; set; }

    public bool ConfirmDeletes { get; set; } = true;

    public bool CheckForUpdates { get; set; } = true;

    public double Volume { get; set; } = 0.7;

    public bool Muted { get; set; }

    public bool OnlyWhenUnfocused { get; set; }

    /// <summary>Sound name to on/off. Missing names use the default.</summary>
    public Dictionary<string, bool> Sounds { get; set; } = [];

    public string? LastLocalFolder { get; set; }

    public static Preferences Load(AppPaths paths) => JsonFile.Read(paths.Preferences, () => new Preferences());

    public void Save(AppPaths paths) => JsonFile.Write(paths.Preferences, this);
}
