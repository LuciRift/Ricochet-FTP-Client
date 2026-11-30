using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Ricochet.Ftp.ViewModels;

namespace Ricochet.Ftp.Views;

/// <summary>Transfers, display, sound, trusted servers, updates and diagnostics.</summary>
public sealed partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Bindings.Update();
    }

    public static readonly DependencyProperty ShellProperty =
        DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(SettingsPage), new PropertyMetadata(null, OnShellChanged));

    public ShellViewModel? Shell
    {
        get => (ShellViewModel?)GetValue(ShellProperty);
        set => SetValue(ShellProperty, value);
    }

    private static void OnShellChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var page = (SettingsPage)sender;
        if (args.NewValue is ShellViewModel shell)
        {
            // Keep the newest log line in view as lines arrive.
            shell.Settings.LogLines.CollectionChanged += (_, _) => page.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => page.LogScroll.ChangeView(null, page.LogScroll.ScrollableHeight, null, true));
        }
        page.Bindings.Update();
    }
}
