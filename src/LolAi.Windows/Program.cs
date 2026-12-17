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
        // Default: offline analysis window. --overlay: the separate static demo overlay only.
        Window main = args.Contains("--overlay") ? new Overlay() : new AnalysisWindow();
        return app.Run(main);
    }
}
