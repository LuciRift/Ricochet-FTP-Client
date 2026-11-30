using Microsoft.UI.Xaml;

namespace Ricochet.Ftp.Design;

/// <summary>Looks up a named style, for x:Bind on a button's Style.</summary>
public static class Styles
{
    public static Style Button(string? kind) => (Style)Application.Current.Resources[kind switch
    {
        "primary" => "PrimaryButton",
        "danger" => "DangerButton",
        "ghost" => "GhostButton",
        _ => "SecondaryButton",
    }];
}
