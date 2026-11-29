using System.IO;
using System.Security.Cryptography;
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
        Expressions.Log = DebugLog.Write;
        SandboxEngine.Log = DebugLog.Write;
        Snapshots.Log = DebugLog.Write;
        if (Environment.GetEnvironmentVariable("NIKO_DEBUG") is "1") DebugLog.FilePath = Path.Combine(Settings.DataDir, "debug.log");

        // --ask "text" [--show-prompt]: one question without any window; prints the script and its diagnostics.
        if (args is ["--ask", var question, ..])
        {
            using var stdout = Console();
            var tier = settings.EffectiveTier;
            stdout.WriteLine($"对话方式：{settings.Provider}，模型能力：{(tier == Tier.Full ? "完整" : "基础")}");
            if (args.Contains("--show-prompt"))
            {
                stdout.WriteLine("---- 系统提示 ----");
                stdout.WriteLine(Brain.SystemPrompt(settings, Memory.Load(), ScriptPrompt.Build(tier)));
                stdout.WriteLine("---- 结束 ----");
            }
            try
            {
                var r = Task.Run(() => Brain.AskScript(settings, question, [])).GetAwaiter().GetResult();
                stdout.WriteLine($"回合：{r.Rounds}，降级：{(r.Degraded ? "是" : "否")}");
                foreach (var d in r.Diagnostics) stdout.WriteLine(d.Display);
                if (r.Notice is { } notice) stdout.WriteLine("提示：" + notice);
                stdout.WriteLine(ScriptJson.Write(r.Script, indented: true));
                return 0;
            }
            catch (Exception e) { stdout.WriteLine("error: " + e.Message); return 1; }
        }

        // --compute "code": run one compute in the sandbox (empty vars and session) and print the result, the log and the time.
        if (args is ["--compute", var computeCode, ..])
        {
            using var stdout = Console();
            SandboxEngine.Log = line => { DebugLog.Write(line); stdout.WriteLine("调试：" + line); };
            stdout.WriteLine($"预热：{SandboxEngine.WarmUp().TotalMilliseconds:0} ms");
            var env = new ExprEnv(new Dictionary<string, object?>(), new Dictionary<string, object?>(), DateTime.Now, settings.PlayerName);
            var r = SandboxEngine.Run(Sandbox.Default, computeCode, env);
            stdout.WriteLine($"结果：{r.KindName}（{r.Elapsed.TotalMilliseconds:0} ms）");
            if (r.Message is { } m) stdout.WriteLine("消息：" + m);
            if (r.Steps is { } steps) stdout.WriteLine("新步骤：" + steps.ToJsonString(Settings.Json));
            else if (r.Ok) stdout.WriteLine("值：" + (Expressions.Node(r.Value)?.ToJsonString(Settings.Json) ?? "null"));
            if (r.Log.Length > 0) stdout.WriteLine("log：\n" + r.Log + (r.LogTruncated ? "\n（log 超过 16 KB，后面的被丢弃）" : ""));
            return r.Ok ? 0 : 1;
        }

        // --snapshot: make a manual snapshot of the sandbox now and print its file name.
        if (args is ["--snapshot", ..])
        {
            using var stdout = Console();
            Snapshots.Log = line => stdout.WriteLine("调试：" + line);
            try
            {
                var made = Task.Run(() => Snapshots.Default.CreateAsync(SnapshotReason.Manual)).GetAwaiter().GetResult();
                stdout.WriteLine(made is null ? "没有创建快照。" : $"已创建：{made.FileName}（{made.Size} 字节）");
                return made is null ? 1 : 0;
            }
            catch (Exception e) { stdout.WriteLine("error: " + e.Message); return 1; }
        }

        // --validate file.json [basic|full]: check a script as if a model wrote it; exit code 0 means no errors.
        if (args is ["--validate", var validateFile, ..])
        {
            using var stdout = Console();
            var tier = args.Length > 2 && args[2].Equals("basic", StringComparison.OrdinalIgnoreCase) ? Tier.Basic : Tier.Full;
            string json;
            try { json = File.ReadAllText(validateFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stdout.WriteLine("error: " + e.Message); return 2; }
            var r = ScriptParser.ParseAndValidate(json, tier, ScriptSource.Model);
            foreach (var d in r.Diagnostics) stdout.WriteLine(d.Display);
            var errors = r.Diagnostics.Count(d => d.Severity == Severity.Error);
            stdout.WriteLine(errors == 0 ? $"没有错误（{(tier == Tier.Full ? "完整" : "基础")}档）。" : $"{errors} 个错误。");
            return errors == 0 ? 0 : 1;
        }

        // --run-script file.json [--quit]: start Niko and perform the script at once (debug source, ai_say allowed).
        // --quit (for automated checks) exits a few seconds after the script ends.
        Script? debugScript = null;
        var quitAfter = false;
        StreamWriter? echo = null;
        if (args is ["--run-script", var scriptFile, ..])
        {
            echo = Console();
            quitAfter = args.Contains("--quit");
            string json;
            try { json = File.ReadAllText(scriptFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { echo.WriteLine("error: " + e.Message); return 1; }
            var parsed = ScriptParser.ParseAndValidate(json, Tier.Full, ScriptSource.Debug);
            foreach (var d in parsed.Diagnostics) echo.WriteLine(d.Display);
            if (!parsed.Ok) { echo.WriteLine("脚本有错误，没有运行。"); return 1; }
            debugScript = parsed.Script;
            var writer = echo;
            DebugLog.Written += line => { lock (writer) writer.WriteLine(line); };
        }

        Task.Run(() =>
        {
            Expressions.WarmUp();
            try { _ = Sandbox.Default; }                 // creates the layout and removes temporary files left by a crash
            catch (Exception e) { DebugLog.Write("沙箱不能使用：" + e.Message); }
            SandboxEngine.WarmUp();
            _ = BuiltinScripts.Current;      // validates every built-in script once; bad entries are dropped and logged
        });
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        Assets? assets = null;
        while (assets is null)
        {
            try { assets = new Assets(settings.GameDir); }
            catch (Exception e)
            {
                if (debugScript is not null) { echo!.WriteLine("error: 读不到 OneShot 的素材：" + e.Message); return 1; }
                MessageBox.Show("读不到 OneShot 的素材，请选择游戏文件夹。\n" + e.Message, "Niko");
                var pick = new Microsoft.Win32.OpenFolderDialog { Title = "选择 OneShot 游戏文件夹" };
                if (pick.ShowDialog() != true) return 1;
                settings.GameDir = pick.FolderName;
                if (Assets.Valid(settings.GameDir)) settings.Save();
            }
        }

        // --render out.png: draws the text box and the walking frames to a picture (used to check the layout).
        if (args is ["--render", var output]) { Render(settings, assets, output); return 0; }

        using var single = new Mutex(true, MutexName(), out var first);
        if (!first)
        {
            if (echo is not null) { echo.WriteLine("error: Niko 已经在桌面上了。"); return 1; }
            MessageBox.Show("Niko 已经在桌面上了。", "Niko");
            return 0;
        }

        var pet = new PetWindow(settings, assets);
        pet.Closed += (_, _) => app.Shutdown();
        app.DispatcherUnhandledException += (_, e) =>
        {
            DebugLog.Write("未处理的异常：" + e.Exception);
            if (echo is null) MessageBox.Show("出错了：" + e.Exception.Message, "Niko");
            e.Handled = true;
        };
        pet.Show();
        // NIKO_SNAPSHOTS=folder (debug only): a picture of Niko and the box shortly after each step starts.
        if (debugScript is not null && Environment.GetEnvironmentVariable("NIKO_SNAPSHOTS") is { Length: > 0 } shots)
        {
            Directory.CreateDirectory(shots);
            var n = 0;
            DebugLog.Written += line =>
            {
                if (!line.Contains("执行 ") && !line.Contains("开始脚本")) return;
                var name = Path.Combine(shots, $"{++n:D3}.png");
                pet.Dispatcher.BeginInvoke(async () =>
                {
                    await Task.Delay(250);
                    try { pet.Snapshot(name); } catch (Exception e) { DebugLog.Write("快照失败：" + e.Message); }
                });
            };
        }
        // --open-chat (debug): open the chat box at start, as a click on Niko would.
        // Dispatched, so scripts start on the running dispatcher (before app.Run() there is no synchronization context).
        if (args.Contains("--open-chat")) pet.Dispatcher.BeginInvoke(pet.OpenChat);
        // --sandbox-window (debug): open the sandbox window at start, as Settings → "Niko 的小空间…" would.
        if (args.Contains("--sandbox-window"))
            pet.Dispatcher.BeginInvoke(() => new SandboxWindow(Sandbox.Default, Snapshots.Default, () => pet.CloseDialog("回滚或清空沙箱")).Show());
        if (debugScript is not null)
            pet.Dispatcher.BeginInvoke(async () =>
            {
                var r = await pet.Perform(debugScript, ScriptSource.Debug, RunKind.Debug);
                echo!.WriteLine($"结果：{r.Reason}");
                foreach (var n in r.Notes) echo.WriteLine("互动记录：" + n);
                if (!quitAfter) return;
                // Quit once no script (a reply or greeting that took over included) has run for 5 s in a row.
                for (var idle = 0; idle < 10; idle = pet.Director.IsRunning ? 0 : idle + 1)
                    await Task.Delay(500);
                pet.Close();
            });
        var code = app.Run();
        echo?.Dispose();
        return code;
    }

    /// <summary>A windowed program has no console of its own: write UTF-8 to the redirected stream.</summary>
    static StreamWriter Console() => new(System.Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

    /// <summary>One Niko per data folder, so a test run with NIKO_DATA_DIR does not collide with the player's own.</summary>
    static string MutexName()
    {
        if (Environment.GetEnvironmentVariable("NIKO_DATA_DIR") is not { Length: > 0 }) return "NikoDesktop.single";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Settings.DataDir).ToLowerInvariant()));
        return "NikoDesktop.single." + Convert.ToHexString(hash, 0, 8);
    }

    static void Render(Settings settings, Assets assets, string output)
    {
        var dialog = new DialogWindow(settings, assets) { Left = -4000, Top = -4000 };
        dialog.OpenChat();
        dialog.Show("pancakes", "你好呀！这是对话框的预览。要是现在有薄煎饼就好了。");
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
