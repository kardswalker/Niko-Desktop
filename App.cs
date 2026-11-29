using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NikoDesktop;

public static class App
{
    [STAThread]
    public static int Main(string[] args)
    {
        var settings = Settings.Load();

        // --ask "text": one question without any window, for checking the connection.
        if (args is ["--ask", var question])
        {
            // A windowed program has no console of its own: write UTF-8 to the redirected stream.
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            try
            {
                var r = Task.Run(() => Brain.Ask(settings, question)).GetAwaiter().GetResult();
                stdout.WriteLine($"[{r.Face}] {r.Text} | remember: {r.Remember}");
                return 0;
            }
            catch (Exception e) { stdout.WriteLine("error: " + e.Message); return 1; }
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        Assets? assets = null;
        while (assets is null)
        {
            try { assets = new Assets(settings.GameDir); }
            catch (Exception e)
            {
                MessageBox.Show("读不到 OneShot 的素材，请选择游戏文件夹。\n" + e.Message, "Niko");
                var pick = new Microsoft.Win32.OpenFolderDialog { Title = "选择 OneShot 游戏文件夹" };
                if (pick.ShowDialog() != true) return 1;
                settings.GameDir = pick.FolderName;
                if (Assets.Valid(settings.GameDir)) settings.Save();
            }
        }

        // --render out.png: draws the text box and the walking frames to a picture (used to check the layout).
        if (args is ["--render", var output]) { Render(settings, assets, output); return 0; }

        using var single = new Mutex(true, "NikoDesktop.single", out var first);
        if (!first) { MessageBox.Show("Niko 已经在桌面上了。", "Niko"); return 0; }

        var pet = new PetWindow(settings, assets);
        pet.Closed += (_, _) => app.Shutdown();
        app.DispatcherUnhandledException += (_, e) => { MessageBox.Show("出错了：" + e.Exception.Message, "Niko"); e.Handled = true; };
        pet.Show();
        return app.Run();
    }

    static void Render(Settings settings, Assets assets, string output)
    {
        var dialog = new DialogWindow(settings, assets) { Left = -4000, Top = -4000 };
        dialog.OpenChat();
        dialog.Say(new("pancakes", "你好呀！这是对话框的预览。要是现在有薄煎饼就好了。"));
        var frame = new DispatcherFrame();                      // let layout and the typewriter run
        var done = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        done.Tick += (_, _) => { done.Stop(); frame.Continue = false; };
        done.Start();
        Dispatcher.PushFrame(frame);

        var box = (FrameworkElement)dialog.Content;
        int w = (int)box.ActualWidth, h = (int)box.ActualHeight, fw = Assets.FrameW * 2, fh = Assets.FrameH * 2;
        int width = w + 40, height = h + 4 * fh + 50;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var g = visual.RenderOpen())
        {
            g.DrawRectangle(new SolidColorBrush(Color.FromRgb(60, 90, 110)), null, new Rect(0, 0, width, height));
            g.DrawRectangle(new VisualBrush(box), null, new Rect(20, 20, w, h));
            for (var d = 0; d < 4; d++)
                for (var f = 0; f < 4; f++)
                    g.DrawImage(assets.Walk((Direction)d, f), new Rect(40 + f * fw, h + 30 + d * fh, fw, fh));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        using (var file = File.Create(output)) png.Save(file);
        dialog.Close();
    }
}
