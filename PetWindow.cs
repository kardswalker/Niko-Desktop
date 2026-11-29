using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace NikoDesktop;

public sealed class PetWindow : Window
{
    const double Speed = 55;                       // WPF units per second at scale 2
    readonly Settings settings;
    Assets assets;
    readonly Image sprite = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    DialogWindow? dialog;

    Direction facing = Direction.Down;
    Point? target;
    double last, wait = 3, walked, x, y, nextIdleTalk = 600;
    bool pressed, dragging;
    Point pressScreen, pressWindow;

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

        var area = SystemParameters.WorkArea;
        x = Left = area.Right - Width - 120;
        y = Top = area.Bottom - Height;

        MouseLeftButtonDown += OnPress;
        MouseMove += OnDrag;
        MouseLeftButtonUp += OnRelease;
        LostMouseCapture += (_, _) => { pressed = dragging = false; };
        timer.Tick += (_, _) => Step();
        timer.Start();
        Closed += (_, _) => { timer.Stop(); dialog?.Close(); };
    }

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
                dialog?.Close();
                new Memory().Save();
            }
        });
        menu.Items.Add(new Separator());
        Item("退出", Close);
        menu.Opened += (_, _) => wander.IsChecked = settings.Wander;
        ContextMenu = menu;
    }

    static void Edit(string path) => Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });

    void OpenSettings()
    {
        dialog?.Close();
        var w = new SettingsWindow(settings);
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
            d.Closed += (_, _) => { if (dialog == d) dialog = null; };
            dialog = d;
        }
        return dialog;
    }

    public void OpenChat()
    {
        target = null;
        facing = Direction.Down;
        sprite.Source = assets.Walk(facing, 0);
        var d = Dialog();
        d.OpenChat();
        Follow();
    }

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
        dragging = true;
        target = null;
        Move(pressWindow.X + delta.X, pressWindow.Y + delta.Y);
    }

    void OnRelease(object sender, MouseButtonEventArgs e)
    {
        var click = pressed && !dragging;
        var dragged = dragging;
        ReleaseMouseCapture();
        if (click) OpenChat();
        else if (dragged)
        {
            var a = WorkArea();
            Move(Clamp(x, a.Left, a.Right - Width), Clamp(y, a.Top, a.Bottom - Height));
            wait = 4;
        }
    }

    void Step()
    {
        var now = clock.Elapsed.TotalSeconds;
        var dt = Math.Min(now - last, 0.1);
        last = now;
        Follow();
        if (dragging) { sprite.Source = assets.Walk(Direction.Down, (int)(now * 6)); return; }
        if (dialog is { IsChatting: true } || ContextMenu!.IsOpen) { target = null; sprite.Source = assets.Walk(facing, 0); return; }

        if (dialog is null && now > nextIdleTalk)       // now and then a remark of its own (fixed lines, no network)
        {
            nextIdleTalk = now + 480 + Random.Shared.Next(600);
            Dialog().Say(Brain.Idle(), autoClose: true);
            Follow();
        }

        if (target is not { } t)
        {
            sprite.Source = assets.Walk(facing, 0);
            if (!settings.Wander || dialog is not null || (wait -= dt) > 0) return;
            target = PickTarget();
            walked = 0;
            return;
        }

        // Walk like in the game: along one axis at a time.
        double unit = settings.Scale / 2.0, step = Speed * unit * dt, dx = t.X - x, dy = t.Y - y;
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
            target = null;
            wait = 2 + Random.Shared.NextDouble() * 7;
            if (Random.Shared.Next(3) > 0) facing = Direction.Down;
            return;
        }
        walked += step;
        sprite.Source = assets.Walk(facing, (int)(walked / (12 * unit)));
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
        Left = Math.Round(x); Top = Math.Round(y);
    }

    void Follow() => dialog?.PlaceNear(new Rect(x, y, Width, Height), WorkArea());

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
