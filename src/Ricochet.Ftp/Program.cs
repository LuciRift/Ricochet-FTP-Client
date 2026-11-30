using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace Ricochet.Ftp;

/// <summary>
/// The entry point, written out rather than generated.
/// </summary>
/// <remarks>
/// <para>
/// WinUI writes a Main for you, and that Main goes straight to starting the
/// application. The installer needs to act before that: when Setup places
/// the app, and when it takes it away again, it runs this executable with
/// arguments that mean "you have just been installed" or "you are about to
/// be removed", and expects it to do that work and exit rather than open a
/// window. A console that put its queue on screen in the middle of its own
/// installation would be a strange thing to watch.
/// </para>
/// <para>
/// So <c>DISABLE_XAML_GENERATED_MAIN</c> is set in the project file and this
/// stands in its place. <see cref="VelopackApp.Run"/> is the first statement
/// on purpose, before the XAML runtime is initialised at all: if it is a
/// hook invocation it never returns, and if it is an ordinary launch it
/// falls straight through and the rest of this method is the generated Main
/// as it would have been.
/// </para>
/// </remarks>
public static class Program
{
    [global::System.STAThreadAttribute]
    public static void Main(string[] args)
    {
        // Must come first, and must come before any UI exists.
        VelopackApp.Build().Run();

        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            global::System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            // Application.Start keeps hold of it; nothing here needs to.
            new App();
        });
    }
}
