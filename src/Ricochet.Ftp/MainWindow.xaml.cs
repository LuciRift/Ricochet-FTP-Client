using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Ricochet.Ftp.ViewModels;
using Windows.System;
using Windows.UI;

namespace Ricochet.Ftp;

/// <summary>
/// The window: a drawn title bar, the rail, the four pages and the prompt sheet.
/// </summary>
/// <remarks>
/// The same shell as the LuciRift support console, without the sign-in:
/// pages are built once and shown or hidden, the backdrop is the aurora wash
/// and hairline grid, and the caption buttons are the system's own in the
/// app's colours.
/// </remarks>
public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _tick = new();
    private int _ticks;

    public MainWindow()
    {
        InitializeComponent();

        Shell = new ShellViewModel(RunOnUi);
        Shell.Prompt.PropertyChanged += OnPromptChanged;

        Title = "Ricochet FTP";
        AppWindow.SetIcon("Assets\\ricochet.ico");

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Color.FromArgb(255, 0xA6, 0xAC, 0xC0);
        AppWindow.TitleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 0x6E, 0x74, 0x8C);
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF);
        AppWindow.TitleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 0xF5, 0xF7, 0xFC);
        AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
        AppWindow.TitleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 0xF5, 0xF7, 0xFC);

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 860));
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1180;
            presenter.PreferredMinimumHeight = 640;
        }

        Activated += OnActivated;
        Closed += OnClosed;

        Root.SizeChanged += (_, args) =>
        {
            Canvas.SetLeft(AuroraCompanion, args.NewSize.Width - 820);
            DrawGrid(args.NewSize.Width, args.NewSize.Height);
        };

        /*
         * One timer for the whole window. Four times a second it copies
         * transfer progress into the rows; every twentieth tick (five
         * seconds) it refreshes "last connected" times and trims idle
         * connections. A timer per row would be hundreds during a big upload.
         */
        _tick.Interval = TimeSpan.FromMilliseconds(250);
        _tick.Tick += (_, _) =>
        {
            Shell.Tick();
            if (++_ticks % 20 == 0) Shell.SlowTick();
        };
        _tick.Start();

        _ = Shell.StartAsync();
    }

    public ShellViewModel Shell { get; }

    private void RunOnUi(Action work)
    {
        if (DispatcherQueue.HasThreadAccess) work();
        else DispatcherQueue.TryEnqueue(() => work());
    }

    /// <summary>Puts the cursor in the prompt's text box when it asks for a
    /// name, so typing starts straight away.</summary>
    private void OnPromptChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PromptViewModel.IsOpen) || !Shell.Prompt.IsOpen || !Shell.Prompt.HasInput) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            PromptInput.Focus(FocusState.Programmatic);
            PromptInput.SelectAll();
        });
    }

    private void OnPromptInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            Shell.Prompt.AcceptDefault();
            e.Handled = true;
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && Shell.Prompt.IsOpen)
        {
            Shell.Prompt.Dismiss();
            e.Handled = true;
        }
    }

    /// <summary>The 72px hairline grid under the pages, fading towards the bottom.</summary>
    private void DrawGrid(double width, double height)
    {
        const double step = 72;
        GridLines.Children.Clear();

        var fade = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        fade.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF), Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x05, 0xFF, 0xFF, 0xFF), Offset = 0.45 });
        fade.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Offset = 0.8 });

        for (var x = step; x < width; x += step)
        {
            var line = new Rectangle { Width = 1, Height = height, Fill = fade };
            Canvas.SetLeft(line, Math.Round(x));
            GridLines.Children.Add(line);
        }

        for (var y = step; y < height * 0.8; y += step)
        {
            var strength = 1 - y / (height * 0.8);
            var alpha = (byte)Math.Round(0x0C * strength);
            var line = new Rectangle
            {
                Width = width,
                Height = 1,
                Fill = new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)),
            };
            Canvas.SetTop(line, Math.Round(y));
            GridLines.Children.Add(line);
        }
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        Shell.Sounds.WindowHasFocus = args.WindowActivationState != WindowActivationState.Deactivated;
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _tick.Stop();
        await Shell.DisposeAsync();
    }

    private void OnTabChecked(object sender, RoutedEventArgs args)
    {
        if (sender is not RadioButton tab || tab.Tag is not string which) return;
        if (SitesView is null || TransfersView is null || SyncView is null || SettingsView is null) return;

        SitesView.Visibility = which == "sites" ? Visibility.Visible : Visibility.Collapsed;
        TransfersView.Visibility = which == "transfers" ? Visibility.Visible : Visibility.Collapsed;
        SyncView.Visibility = which == "sync" ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = which == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>For links like "see Transfers" inside the pages.</summary>
    public void ShowTransfers() => TransfersTab.IsChecked = true;

    /// <summary>The window handle, which the file pickers need in an unpackaged app.</summary>
    public IntPtr Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);
}
