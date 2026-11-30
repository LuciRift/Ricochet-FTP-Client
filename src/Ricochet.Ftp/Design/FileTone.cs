using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace Ricochet.Ftp.Design;

/// <summary>Folders in the accent and a little heavier, so they stand out
/// from files at a glance.</summary>
public static class FileTone
{
    public static Brush Icon(bool isDirectory) =>
        (Brush)Application.Current.Resources[isDirectory ? "AccentStrongBrush" : "Fg2Brush"];

    public static FontWeight Weight(bool isDirectory) => isDirectory ? FontWeights.SemiBold : FontWeights.Normal;
}
