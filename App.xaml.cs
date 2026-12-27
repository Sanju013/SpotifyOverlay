using System.Windows;

namespace SpotifyOverlay;

public partial class App : Application
{
    EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--test"))
        {
            try { Lyrics.SelfTest(); SpotifyApi.SelfTest(); YouTube.SelfTest(); Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
            return;
        }

        // A second launch just asks the running copy to show itself.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SpotifyOverlay.Show", out bool first);
        if (!first) { _showSignal.Set(); Shutdown(); return; }

        var window = new MainWindow();
        ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(window.ShowPlayer), null, -1, false);
        window.Run();
    }
}
