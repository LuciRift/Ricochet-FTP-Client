using static Ricochet.Ftp.Services.ToneSynth;

namespace Ricochet.Ftp.Services;

/// <summary>What happened, as something to hear.</summary>
public enum Sound
{
    /// <summary>A connection to a site opened.</summary>
    Connected,
    /// <summary>A connection closed or dropped.</summary>
    Disconnected,
    /// <summary>The last transfer in the queue finished. The one that should
    /// carry across a room.</summary>
    QueueDone,
    /// <summary>One file finished. Quiet, and off by default, because a
    /// folder of a thousand files would be a thousand ticks.</summary>
    FileDone,
    /// <summary>A file being edited was saved back to the server.</summary>
    EditSaved,
    /// <summary>Something was refused or failed.</summary>
    Error,
}

/// <summary>
/// Something that plays a <see cref="Sound"/>. What view models depend on,
/// so they can be tested without an audio device.
/// </summary>
public interface ISoundCue
{
    void Play(Sound sound);
}

/// <summary>
/// What each sound is made of.
/// </summary>
/// <remarks>
/// The same language as the LuciRift support console: something finishing
/// or arriving rises, something failing falls, and something the person did
/// themselves is short, low and quiet because they already know.
/// </remarks>
public static class SoundPalette
{
    public static IReadOnlyList<Partial> Score(Sound sound) => sound switch
    {
        // Three notes up: settled, arrived, ready.
        Sound.Connected => new[]
        {
            new Partial(Note.D4, 0.000, 0.110, 0.44, 0.15),
            new Partial(Note.A4, 0.070, 0.130, 0.48, 0.15),
            new Partial(Note.D5, 0.140, 0.260, 0.52, 0.15),
        },

        // The same three, reversed.
        Sound.Disconnected => new[]
        {
            new Partial(Note.D5, 0.000, 0.110, 0.48, 0.15),
            new Partial(Note.A4, 0.070, 0.130, 0.44, 0.15),
            new Partial(Note.D4, 0.140, 0.300, 0.46, 0.15),
        },

        // A clear two-note rise, a fifth apart, the second struck before the
        // first has died so it reads as one gesture.
        Sound.QueueDone => new[]
        {
            new Partial(Note.A4, 0.000, 0.150, 0.75),
            new Partial(Note.D5, 0.085, 0.300, 0.85),
            new Partial(Note.A5, 0.085, 0.200, 0.22, 0.1),
        },

        // Very quiet and high, so it sits under everything else.
        Sound.FileDone => new[]
        {
            new Partial(Note.A5, 0.000, 0.055, 0.30, 0.0),
        },

        // Low, short, quiet. Confirmation, not an announcement.
        Sound.EditSaved => new[]
        {
            new Partial(Note.D5, 0.000, 0.190, 0.55),
            new Partial(Note.D6, 0.000, 0.090, 0.14, 0.0),
        },

        // Falls by a minor third, the interval the ear reads as something
        // gone wrong.
        Sound.Error => new[]
        {
            new Partial(Note.F5, 0.000, 0.130, 0.70, 0.35),
            new Partial(Note.D5, 0.090, 0.260, 0.74, 0.35),
        },

        _ => Array.Empty<Partial>(),
    };

    /// <summary>The label beside each sound's switch in Settings.</summary>
    public static string Label(Sound sound) => sound switch
    {
        Sound.Connected => "Connected to a site",
        Sound.Disconnected => "Disconnected",
        Sound.QueueDone => "All transfers finished",
        Sound.FileDone => "Each file finished",
        Sound.EditSaved => "Edited file saved to the server",
        Sound.Error => "Something failed",
        _ => sound.ToString(),
    };

    public static bool DefaultOn(Sound sound) => sound != Sound.FileDone;
}
