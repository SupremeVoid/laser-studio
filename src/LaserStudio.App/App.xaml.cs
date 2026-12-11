using System.IO;
using System.Windows;
using System.Windows.Threading;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;

namespace LaserStudio.App;

public partial class App : Application
{
    /// <summary>Set by the main window so crash handlers can stop the laser.</summary>
    public static Action? EmergencyHook { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Crash(a.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, a) => { a.SetObserved(); WriteCrash(a.Exception); };
        // Project files: full WPF image decoding (JPG/BMP/GIF/TIFF originals) and PNG encoding of working rasters.
        ProjectFile.DefaultImageDecoder = WpfImageCodec.Instance;
        ProjectFile.DefaultImageEncoder = WpfImageCodec.Instance;

        // Splash first: it paints immediately, then the (slower) main window is built behind it.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _splash = new SplashWindow();
        _splashShown = System.Diagnostics.Stopwatch.StartNew();
        _splash.ContentRendered += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, CreateMainWindow);
        _splash.Show();
    }

    private static SplashWindow? _splash;
    private static System.Diagnostics.Stopwatch? _splashShown;
    /// <summary>The splash stays at least this long so it does not just flash on fast machines.</summary>
    private static readonly TimeSpan SplashMinimum = TimeSpan.FromMilliseconds(1200);

    private void CreateMainWindow()
    {
        try
        {
            var w = new MainWindow();
            MainWindow = w;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            w.ContentRendered += (_, _) => CloseSplash(immediate: false); // fallback
            w.Show();
        }
        catch (Exception ex)
        {
            CloseSplash(immediate: true);
            Crash(ex, fatal: true);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Closes the splash (called by the main window when it is loaded). Unless <paramref name="immediate"/>, it stays
    /// until its minimum display time has passed; a dialog that must be seen (first-run safety notice) closes it at once.
    /// </summary>
    public static void CloseSplash(bool immediate)
    {
        var s = _splash;
        if (s is null) return;
        var left = SplashMinimum - (_splashShown?.Elapsed ?? SplashMinimum);
        if (immediate || left <= TimeSpan.Zero)
        {
            _splash = null;
            s.Close();
            Current?.MainWindow?.Activate();
            return;
        }
        var t = new DispatcherTimer { Interval = left };
        t.Tick += (_, _) => { t.Stop(); CloseSplash(immediate: true); };
        t.Start();
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Crash(e.Exception, fatal: false);
    }

    private static void Crash(Exception? ex, bool fatal)
    {
        // Safety first: an unexpected error must never leave the laser running.
        try { EmergencyHook?.Invoke(); } catch { }
        WriteCrash(ex);
        try
        {
            MessageBox.Show(
                $"An unexpected error occurred{(fatal ? " and the application must close" : "")}.\n\n" +
                "If a job was running, an EMERGENCY STOP has been sent to the engraver.\n\n" + ex?.Message,
                "Laser Studio – error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { }
    }

    private static void WriteCrash(Exception? ex)
    {
        try { File.AppendAllText(Path.Combine(AppPaths.LogDir, "crash.log"), $"{DateTime.Now:O}\n{ex}\n\n"); } catch { }
    }
}
