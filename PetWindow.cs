using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace NikoDesktop;

/// <summary>Niko on the desktop. Wanders on its own, and performs scripts through <see cref="IPetStage"/>.</summary>
public sealed class PetWindow : Window, IPetStage
{
    const double Speed = 55;                       // WPF units per second at scale 2
    const double MoveStepUnits = 160;              // move left/right: 160 × scale (§3.4)
    readonly Settings settings;
    Assets assets;
    readonly Image sprite = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    /// <summary>Checks for the daily snapshot: after a minute without scripts, once a day (p2-design.md §6.2).</summary>
    readonly DispatcherTimer daily = new() { Interval = TimeSpan.FromSeconds(15) };
    static readonly TimeSpan IdleBeforeDaily = TimeSpan.FromMinutes(1);
    TimeSpan lastBusy;
    bool snapshotting;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly CancellationTokenSource life = new();
    readonly DialogStage dialogStage;
    readonly Director director;
    readonly SessionState session = new();
    DialogWindow? dialog;

    Direction facing = Direction.Down;
    Point? target;
    double last, wait = 3, walked, x, y, nextIdleTalk = 600, emoteDy;
    bool pressed, dragging, scriptRunning;
    Point pressScreen, pressWindow, scriptStart;

    /// <summary><paramref name="Speed"/>: WPF units per second for this walk.</summary>
    sealed record ScriptMove(Point Target, double Speed, TaskCompletionSource<StepResult> Done);

    /// <summary>
    /// A scripted walk uses the wandering speed, but a long one speeds up so it takes at most this long:
    /// at 55 units/s a walk across a 1920-pixel screen would take over 30 s and always hit the 15 s move timeout (§10.2).
    /// </summary>
    const double LongestWalkSeconds = 10;
    ScriptMove? scriptMove;
    CancellationTokenSource? emote;
    TaskCompletionSource<bool>? clickWait;

    public PetWindow(Settings settings, Assets assets)
    {
        this.settings = settings;
        this.assets = assets;
        Title = "Niko";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowActivated = false;
        RenderOptions.SetBitmapScalingMode(sprite, BitmapScalingMode.NearestNeighbor);
        Content = sprite;
        Cursor = Cursors.Hand;
        ApplyScale();
        BuildMenu();

        dialogStage = new DialogStage(() => dialog, Dialog, settings, () => this.assets);
        director = new Director(this, dialogStage, AiSay, Memory.Remember) { UserName = () => settings.PlayerName, Tier = () => settings.EffectiveTier };

        var area = SystemParameters.WorkArea;
        x = Left = area.Right - Width - 120;
        y = Top = area.Bottom - Height;

        MouseLeftButtonDown += OnPress;
        MouseMove += OnDrag;
        MouseLeftButtonUp += OnRelease;
        LostMouseCapture += (_, _) => { pressed = dragging = false; };
        timer.Tick += (_, _) => Step();
        timer.Start();
        daily.Tick += async (_, _) => await DailySnapshot();
        daily.Start();
        Closed += (_, _) => { life.Cancel(); timer.Stop(); daily.Stop(); dialog?.Close(); };
    }

    public Director Director => director;

    async Task DailySnapshot()
    {
        if (director.IsRunning || pressed) { lastBusy = clock.Elapsed; return; }
        if (snapshotting || clock.Elapsed - lastBusy < IdleBeforeDaily) return;
        snapshotting = true;
        try
        {
            var made = await Task.Run(() => Snapshots.Default.DailyIfNeededAsync(life.Token));
            if (made is not null) DebugLog.Write($"每日快照：{made.FileName}");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { DebugLog.Write("每日快照失败：" + e.Message); lastBusy = clock.Elapsed; }
        finally { snapshotting = false; }
    }

    /// <summary>Runs a script on this Niko. Exceptions never escape; the result says how it ended.</summary>
    public async Task<RunResult> Perform(Script script, ScriptSource source, RunKind kind, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, life.Token);
        DebugLog.Write($"开始脚本（{kind}）：{ScriptJson.Write(script)}");
        var r = await director.RunAsync(script, source, session, linked.Token, kind);
        DebugLog.Write($"脚本结束（{kind}）：{r.Reason}{(r.Detail is null ? "" : " " + r.Detail)}");
        return r;
    }

    // ai_say: one line from the model; Director falls back on failure or after 20 s.
    Task<AiSayResult> AiSay(AiSayRequest request, CancellationToken ct) => Brain.AiSay(settings, request, ct);

    void ApplyScale()
    {
        Width = sprite.Width = Assets.FrameW * settings.Scale;
        Height = sprite.Height = Assets.FrameH * settings.Scale;
        sprite.Source = assets.Walk(facing, 0);
    }

    void BuildMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string text, Action run)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
            return item;
        }
        Item("和 Niko 说话", OpenChat);
        var wander = new MenuItem { Header = "四处走动", IsCheckable = true };
        wander.Click += (_, _) => { settings.Wander = wander.IsChecked; target = null; settings.Save(); };
        menu.Items.Add(wander);
        menu.Items.Add(new Separator());
        Item("设置…", OpenSettings);
        Item("查看记忆", () => { if (!System.IO.File.Exists(Memory.FilePath)) new Memory().Save(); Edit(Memory.FilePath); });
        Item("编辑人设", () => Edit(Brain.PersonaPath));
        Item("清除记忆…", () =>
        {
            if (MessageBox.Show("要让 Niko 忘掉所有聊天记录和记住的事吗？这无法撤销。", "Niko", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                CloseDialog("清除记忆");
                new Memory().Save();
            }
        });
        menu.Items.Add(new Separator());
        Item("退出", Close);
        menu.Opened += (_, _) => wander.IsChecked = settings.Wander;
        ContextMenu = menu;
    }

    static void Edit(string path) => Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });

    internal void CloseDialog(string reason)
    {
        director.CancelCurrent(reason);
        dialog?.Close();
    }

    void OpenSettings()
    {
        CloseDialog("打开设置");
        var w = new SettingsWindow(settings, () => CloseDialog("回滚或清空沙箱"));
        if (w.ShowDialog() != true) return;
        if (w.NewAssets is { } a) assets = a;
        var bottom = y + Height;
        ApplyScale();
        target = null;
        Move(x, bottom - Height);
    }

    DialogWindow Dialog()
    {
        if (dialog is null)
        {
            var d = new DialogWindow(settings, assets);
            d.Closed += (_, _) =>
            {
                if (dialog != d) return;
                dialog = null;
                session.Reset();        // session variables and notes live as long as the box
            };
            d.MessageSent += m => _ = Reply(d, m);
            dialogStage.Attach(d);
            dialog = d;
            Follow();
        }
        return dialog;
    }

    public void OpenChat()
    {
        target = null;
        if (!scriptRunning) { facing = Direction.Down; sprite.Source = assets.Walk(facing, 0); }
        var d = Dialog();
        var fresh = d.IsBlank;
        d.OpenChat();
        Follow();
        // §5.4: a greeting replaces idle talk; during a reply or another greeting the box only switches to chat mode.
        if (director.CurrentKind == RunKind.Idle || (!director.IsRunning && fresh))
            _ = Perform(BuiltinScripts.Greeting(), ScriptSource.Builtin, RunKind.Greeting, d.Life);
    }

    /// <summary>The player sent a line: ask for a script, then perform it.</summary>
    async Task Reply(DialogWindow d, string message)
    {
        director.CancelCurrent("玩家发了新消息");
        d.BeginThinking();
        var notes = session.Notes.Take();
        Script script;
        ScriptSource source;
        var ok = false;
        try
        {
            var reply = await Brain.AskScript(settings, message, notes, d.Life);
            script = reply.Script;
            source = settings.Provider == Provider.Offline ? ScriptSource.Builtin : ScriptSource.Model;
            if (reply.Degraded) DebugLog.Write("回复已降级：" + string.Join("；", reply.Diagnostics.Where(x => x.Severity == Severity.Error)));
            if (reply.Notice is { } notice)                     // e.g. JSON mode not supported: tell the player after the reply
                script = script with { Steps = [.. script.Steps, ScriptJson.Say(script.Steps.Count, "（" + notice + "）", "what")] };
            ok = true;
        }
        catch (Exception e)
        {
            if (d.Life.IsCancellationRequested) return;          // the box was closed while waiting
            session.Notes.AddRange(notes);                       // not sent: keep them for the next try
            // Network and API failures end here: say what happened and keep the typed message for a retry.
            script = Script.Of(ScriptJson.Say(0, "我好像... 连不上了。\n" + (e is TaskCanceledException ? "请求超时。" : e.Message), "distressed"));
            source = ScriptSource.Builtin;
        }
        if (d.Life.IsCancellationRequested) return;
        d.EndThinking(clearInput: ok);
        await Perform(script, source, RunKind.Reply, d.Life);
    }

    // ---- mouse

    void OnPress(object sender, MouseButtonEventArgs e)
    {
        pressed = true;
        pressScreen = CursorPosition();
        pressWindow = new Point(x, y);
        CaptureMouse();
    }

    void OnDrag(object sender, MouseEventArgs e)
    {
        if (!pressed) return;
        var delta = CursorPosition() - pressScreen;
        if (!dragging && delta.Length < 4) return;
        if (!dragging)
        {
            // §5.5: dragging ends a scripted walk (the script goes on) and stops an emote at once.
            if (scriptMove is { } m) { scriptMove = null; m.Done.TrySetResult(StepResult.Fail(StepCodes.Interrupted)); }
            emote?.Cancel();
        }
        dragging = true;
        target = null;
        Move(pressWindow.X + delta.X, pressWindow.Y + delta.Y);
    }

    void OnRelease(object sender, MouseButtonEventArgs e)
    {
        var click = pressed && !dragging;
        var dragged = dragging;
        ReleaseMouseCapture();
        if (click && clickWait is { } w) { clickWait = null; w.TrySetResult(true); }   // wait_for click takes the click
        else if (click) OpenChat();
        else if (dragged)
        {
            var a = WorkArea();
            Move(Clamp(x, a.Left, a.Right - Width), Clamp(y, a.Top, a.Bottom - Height));
            wait = 4;
        }
    }

    // ---- frame loop

    void Step()
    {
        var now = clock.Elapsed.TotalSeconds;
        var dt = Math.Min(now - last, 0.1);
        last = now;
        Follow();
        if (dragging) { sprite.Source = assets.Walk(Direction.Down, (int)(now * 6)); return; }
        if (emote is not null) return;                                  // the emote draws itself
        if (ContextMenu!.IsOpen)                                        // §5.5: a scripted walk pauses, wandering stops
        {
            if (scriptMove is null) target = null;
            sprite.Source = assets.Walk(facing, 0);
            return;
        }
        if (scriptMove is { } m)
        {
            if (WalkToward(m.Target, dt, m.Speed)) { scriptMove = null; m.Done.TrySetResult(StepResult.Success()); }
            return;
        }
        if (scriptRunning)                                              // §5.8: no wandering or idle talk during a script
        {
            nextIdleTalk += dt;
            sprite.Source = assets.Walk(facing, 0);
            return;
        }
        if (dialog is { IsChatting: true }) { target = null; sprite.Source = assets.Walk(facing, 0); return; }

        if (dialog is null && now > nextIdleTalk)       // now and then a remark of its own (fixed lines, no network)
        {
            nextIdleTalk = now + 480 + Random.Shared.Next(600);
            _ = Perform(BuiltinScripts.Idle(), ScriptSource.Builtin, RunKind.Idle);
            return;
        }

        if (target is not { } t)
        {
            sprite.Source = assets.Walk(facing, 0);
            if (!settings.Wander || dialog is not null || (wait -= dt) > 0) return;
            target = PickTarget();
            walked = 0;
            return;
        }
        if (WalkToward(t, dt, WanderSpeed))
        {
            target = null;
            wait = 2 + Random.Shared.NextDouble() * 7;
            if (Random.Shared.Next(3) > 0) { facing = Direction.Down; sprite.Source = assets.Walk(facing, 0); }
        }
    }

    /// <summary>Walks like in the game, along one axis at a time. True when there.</summary>
    double WanderSpeed => Speed * settings.Scale / 2.0;

    bool WalkToward(Point t, double dt, double speed)
    {
        double unit = settings.Scale / 2.0, step = speed * dt, dx = t.X - x, dy = t.Y - y;
        if (Math.Abs(dx) > 0.5)
        {
            facing = dx < 0 ? Direction.Left : Direction.Right;
            Move(x + Math.Sign(dx) * Math.Min(step, Math.Abs(dx)), y);
        }
        else if (Math.Abs(dy) > 0.5)
        {
            facing = dy < 0 ? Direction.Up : Direction.Down;
            Move(x, y + Math.Sign(dy) * Math.Min(step, Math.Abs(dy)));
        }
        else
        {
            Move(t.X, t.Y);
            sprite.Source = assets.Walk(facing, 0);
            return true;
        }
        walked += step;
        sprite.Source = assets.Walk(facing, (int)(walked / (12 * unit)));
        return false;
    }

    Point PickTarget()
    {
        var a = WorkArea();
        double maxX = a.Right - Width, maxY = a.Bottom - Height;
        var tx = Clamp(x + Random.Shared.Next(-420, 421), a.Left, maxX);
        // mostly sideways; now and then up or down
        var ty = Random.Shared.Next(4) == 0 ? Clamp(y + Random.Shared.Next(-240, 241), a.Top, maxY) : Clamp(y, a.Top, maxY);
        return new Point(tx, ty);
    }

    static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(v, max));

    void Move(double nx, double ny)
    {
        x = nx; y = ny;
        Left = Math.Round(x); Top = Math.Round(y + emoteDy);
    }

    void Follow() => dialog?.PlaceNear(new Rect(x, y, Width, Height), WorkArea());

    // ---- IPetStage

    public bool ScriptRunning
    {
        set
        {
            scriptRunning = value;
            if (!value) wait = 2 + Random.Shared.NextDouble() * 7;      // §5.8: wandering waits anew after a script
        }
    }

    public void MarkScriptStart() => scriptStart = new Point(x, y);

    public void Turn(Direction direction)
    {
        facing = direction;
        sprite.Source = assets.Walk(facing, 0);
    }

    /// <summary>The point a move step walks to, kept inside the work area of Niko's monitor.</summary>
    public Point Resolve(MoveTarget t)
    {
        var a = WorkArea();
        double maxX = a.Right - Width, maxY = a.Bottom - Height;
        var p = t switch
        {
            NamedTarget { Name: "left" } => new Point(x - MoveStepUnits * settings.Scale, y),
            NamedTarget { Name: "right" } => new Point(x + MoveStepUnits * settings.Scale, y),
            NamedTarget { Name: "left_edge" } => new Point(a.Left, y),
            NamedTarget { Name: "right_edge" } => new Point(maxX, y),
            NamedTarget { Name: "center" } => new Point(a.Left + (maxX - a.Left) / 2, y),
            NamedTarget { Name: "back" } => scriptStart,
            RatioTarget r => new Point(a.Left + r.X * (maxX - a.Left), a.Top + r.Y * (maxY - a.Top)),
            _ => new Point(x, y),
        };
        return new Point(Math.Round(Clamp(p.X, a.Left, maxX)), Math.Round(Clamp(p.Y, a.Top, maxY)));
    }

    public Task<StepResult> MoveAsync(MoveTarget t, CancellationToken ct)
    {
        scriptMove?.Done.TrySetResult(StepResult.Fail(StepCodes.Interrupted));
        target = null;
        walked = 0;
        var done = new TaskCompletionSource<StepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var to = Resolve(t);
        var distance = Math.Abs(to.X - x) + Math.Abs(to.Y - y);
        var move = new ScriptMove(to, Math.Max(WanderSpeed, distance / LongestWalkSeconds), done);
        scriptMove = move;
        // The token may fire on another thread (the move timeout); the walk is only touched on this one.
        ct.Register(() => Dispatcher.BeginInvoke(() =>
        {
            if (scriptMove == move) { scriptMove = null; sprite.Source = assets.Walk(facing, 0); }
            done.TrySetCanceled(ct);
        }));
        return done.Task;
    }

    public async Task<bool> WaitForClickAsync(TimeSpan timeout, CancellationToken ct)
    {
        var click = clickWait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var done = await Task.WhenAny(click.Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();
            return done == click.Task;
        }
        finally { if (clickWait == click) clickWait = null; }
    }

    // ---- emotes, made from the walking frames (§5.6). One unit is one pixel at scale 1.

    public async Task EmoteAsync(string name, CancellationToken ct)
    {
        emote?.Cancel();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        emote = stop;
        var before = facing;
        try
        {
            switch (name)
            {
                case "hop": await Hop(stop.Token); break;
                case "hop_twice": await Hop(stop.Token); await Task.Delay(100, stop.Token); await Hop(stop.Token); break;
                case "shake": await Poses([Direction.Left, Direction.Right, Direction.Left, Direction.Right, Direction.Down], 0.12, stop.Token); break;
                case "look_around": await Poses([Direction.Left, Direction.Right], 0.5, stop.Token); await Poses([Direction.Down], 0.2, stop.Token); break;
                case "spin":
                    await Poses([Direction.Down, Direction.Left, Direction.Up, Direction.Right, Direction.Down, Direction.Left, Direction.Up, Direction.Right], 0.08, stop.Token);
                    before = Direction.Down;
                    break;
                case "step":
                    for (var f = 0; f < 8; f++) { sprite.Source = assets.Walk(facing, f); await Task.Delay(100, stop.Token); }
                    break;
                case "nod":
                    facing = Direction.Down;
                    for (var i = 0; i < 2; i++) await Bob(3, 0.25, stop.Token);
                    break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }   // stopped by a drag: not an error
        finally
        {
            if (emote == stop) emote = null;
            emoteDy = 0;
            facing = before;
            sprite.Source = assets.Walk(facing, 0);
            if (!dragging) Move(x, y);
        }
    }

    Task Hop(CancellationToken ct) => Bob(-10, 0.35, ct, frame: 1);

    /// <summary>Moves the sprite by <paramref name="units"/> and back along a smooth arc.</summary>
    async Task Bob(double units, double seconds, CancellationToken ct, int frame = 0)
    {
        sprite.Source = assets.Walk(facing, frame);
        var start = clock.Elapsed.TotalSeconds;
        while (true)
        {
            var p = (clock.Elapsed.TotalSeconds - start) / seconds;
            if (p >= 1) break;
            emoteDy = units * settings.Scale * Math.Sin(Math.PI * p);
            Move(x, y);
            await Task.Delay(16, ct);
        }
        emoteDy = 0;
        Move(x, y);
    }

    async Task Poses(Direction[] poses, double seconds, CancellationToken ct)
    {
        foreach (var d in poses)
        {
            facing = d;
            sprite.Source = assets.Walk(d, 0);
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        }
    }

    /// <summary>
    /// Debug aid for --run-script: draws only Niko and the text box, where they are relative to each other, into a PNG.
    /// Nothing else on the screen is captured.
    /// </summary>
    public void Snapshot(string path)
    {
        var parts = new List<(Visual Visual, Rect Rect)> { ((Visual)Content, new Rect(Left, Top, ActualWidth, ActualHeight)) };
        if (dialog is { IsVisible: true } d && d.Content is FrameworkElement box)
            parts.Add((box, new Rect(d.Left, d.Top, box.ActualWidth, box.ActualHeight)));
        var bounds = parts.Select(p => p.Rect).Aggregate(Rect.Union);
        bounds.Inflate(8, 8);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var g = visual.RenderOpen())
        {
            g.DrawRectangle(new SolidColorBrush(Color.FromRgb(60, 90, 110)), null, new Rect(0, 0, bounds.Width, bounds.Height));
            foreach (var (v, r) in parts)
                g.DrawRectangle(new VisualBrush(v) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null,
                    new Rect(r.X - bounds.X, r.Y - bounds.Y, r.Width, r.Height));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(bitmap) } };
        using var file = System.IO.File.Create(path);
        png.Save(file);
    }

    // ---- screen helpers (device pixels -> WPF units)
    Matrix FromDevice => PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

    Point CursorPosition()
    {
        GetCursorPos(out var p);
        return FromDevice.Transform(new Point(p.X, p.Y));
    }

    /// <summary>The work area of the monitor Niko is on.</summary>
    Rect WorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (handle == 0 || !GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)) return SystemParameters.WorkArea;
        var m = FromDevice;
        return new Rect(m.Transform(new Point(info.Work.Left, info.Work.Top)), m.Transform(new Point(info.Work.Right, info.Work.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out NativePoint p);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}
