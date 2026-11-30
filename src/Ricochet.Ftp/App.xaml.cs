using Microsoft.UI.Xaml;
using Ricochet.Ftp.Core.Diagnostics;

namespace Ricochet.Ftp;

public partial class App : Application
{
    /// <summary>The one window, for pickers that need its handle.</summary>
    public static MainWindow? Window { get; private set; }

    public App()
    {
        InitializeComponent();

        /*
         * An unhandled exception on the UI thread would otherwise close the
         * window in the middle of a transfer. It is logged where the
         * diagnostics panel and the log file will show it, and the window
         * stays up: the worst case is one action that didn't happen.
         */
        UnhandledException += (_, args) =>
        {
            Log.Error("Unhandled: " + args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task: " + args.Exception?.GetBaseException().Message);
            args.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        /*
         * Fewer animations, when Windows is asked for them. The button
         * templates read these as ThemeResource when they are applied, which
         * is after this, so a hover still changes colour but nothing moves.
         */
        try
        {
            if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            {
                Resources["MotionLift"] = 0d;
                Resources["MotionPressScale"] = 1d;
            }
        }
        catch (Exception)
        {
            // A setting that can't be read leaves the default motion on.
        }

        Window = new MainWindow();
        Window.Activate();
    }
}
