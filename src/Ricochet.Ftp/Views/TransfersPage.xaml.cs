using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Ricochet.Ftp.ViewModels;

namespace Ricochet.Ftp.Views;

/// <summary>The transfer queue, filtered by state, with per-row controls.</summary>
public sealed partial class TransfersPage : UserControl
{
    public TransfersPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Bindings.Update();
    }

    public static readonly DependencyProperty ShellProperty =
        DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(TransfersPage),
            new PropertyMetadata(null, (sender, _) => ((TransfersPage)sender).Bindings.Update()));

    public ShellViewModel? Shell
    {
        get => (ShellViewModel?)GetValue(ShellProperty);
        set => SetValue(ShellProperty, value);
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tab } && Shell is not null) Shell.Transfers.Tab = tab;
    }
}
