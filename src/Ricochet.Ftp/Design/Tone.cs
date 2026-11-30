using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Ricochet.Ftp.Design;

/// <summary>
/// The colour of a status pill, by tone.
/// </summary>
/// <remarks>
/// Every status in the app maps to one of five tones, the same set the
/// support console used: "accent" for in progress or active, "ok" for done,
/// "warn" for paused or needing attention, "bad" for failed, and "muted" for
/// anything finished and uninteresting. Rows carry the tone as a string so
/// view models stay free of brushes.
/// </remarks>
public static class Tone
{
    private static Brush Find(string key) => (Brush)Application.Current.Resources[key];

    public static Brush Fill(string? tone) => Find(tone switch
    {
        "ok" => "OkSoftBrush",
        "warn" => "WarnSoftBrush",
        "bad" => "BadSoftBrush",
        "muted" => "Film2Brush",
        _ => "AccentSoftBrush",
    });

    public static Brush Edge(string? tone) => Find(tone switch
    {
        "ok" => "OkEdgeBrush",
        "warn" => "WarnEdgeBrush",
        "bad" => "BadEdgeBrush",
        "muted" => "LineSoftBrush",
        _ => "AccentEdgeBrush",
    });

    public static Brush Ink(string? tone) => Find(tone switch
    {
        "ok" => "OkBrush",
        "warn" => "WarnBrush",
        "bad" => "BadBrush",
        "muted" => "Fg3Brush",
        _ => "AccentStrongBrush",
    });
}
