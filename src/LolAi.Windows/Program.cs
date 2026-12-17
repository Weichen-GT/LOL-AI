using System.IO;
using System.Windows;
using LolAi.Core;
using LolAi.Recognition;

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
        if (args.Length >= 2 && args[0] == "--overlay-preview")
        {
            // Usage: --overlay-preview <out.png> [background.png]. Sample augment and item state; no game needed.
            LiveOverlay.RenderPreview(new LiveViewState(true, new PixelRect(0, 0, 1920, 1080), "艾希 · 第2轮海克斯", "AI 分析完成",
                [new("ARAM_Archmage", "大法师", AugmentRarity.Prismatic, 1, "E与R互刷，急速约233时近乎无限大招", "需要堆急速", "主线：无限大招"),
                 new("ARAM_Recursion", "递归", AugmentRarity.Gold, 2, "+60技能加速", null, null),
                 new("ARAM_ItsCritical", "至关重要", AugmentRarity.Gold, 3, "暴击", "与大招无关", null)],
                "大法师", "大招约每26.1秒→11.4秒（模拟上限）", [], false, 2,
                [new(3071, "黑色切割者", "技能急速"), new(6694, "公理弧刃", "大招击杀返还冷却")], "出装建议已更新"), args.Length >= 3 ? args[2] : null, Path.GetFullPath(args[1]));
            return 0;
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
        // Default: live helper (starts the overlay automatically). --offline: screenshot analysis UI.
        // --overlay: the old static demo overlay.
        Window main = args.Contains("--overlay") ? new Overlay() : args.Contains("--offline") ? new AnalysisWindow() : new LiveWindow();
        return app.Run(main);
    }
}
