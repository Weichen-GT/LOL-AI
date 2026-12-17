using System.IO;
using System.Windows;

namespace LolAi.Windows;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        if (args.Length >= 1 && args[0] == "--smoke-test")
        {
            // Usage: --smoke-test <out.png> [screenshot.png]. Writes <out>.txt with results.
            var output = Path.GetFullPath(args.Length >= 2 ? args[1] : "lolai-smoke.png");
            var window = new AnalysisWindow(autoInitialize: false);
            var code = 1;
            window.Loaded += async (_, _) =>
            {
                code = await window.RunSmokeTestAsync(args.Length >= 3 ? args[2] : null, output);
                window.Close();
            };
            app.Run(window);
            return code;
        }
        if (args.Length >= 2 && args[0] == "--fake-game")
        {
            // Development: a borderless window showing a (synthetic) screenshot, used as a stand-in
            // game window with LOLAI_GAME_PROCESS=LolAi.Windows. Brings itself to the front after 4 s.
            var image = new System.Windows.Media.Imaging.BitmapImage(new Uri(Path.GetFullPath(args[1])));
            var fake = new Window
            {
                Title = "Fake game (synthetic)", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
                Left = 0, Top = 0, Width = image.PixelWidth, Height = image.PixelHeight,
                Content = new System.Windows.Controls.Image { Source = image, Stretch = System.Windows.Media.Stretch.Fill }
            };
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, _) => { timer.Stop(); fake.Activate(); };
            fake.Loaded += (_, _) => timer.Start();
            return app.Run(fake);
        }
        // Default: offline analysis window. --overlay: the separate static demo overlay only.
        // --live: open the analysis window and start the live overlay immediately.
        Window main = args.Contains("--overlay") ? new Overlay() : new AnalysisWindow { StartLiveOnLoad = args.Contains("--live") };
        return app.Run(main);
    }
}
