using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NikoDesktop;

/// <summary>The OneShot-like text box that stays next to Niko.</summary>
public sealed class DialogWindow : Window
{
    static readonly Brush Back = Frozen(0x18, 0x0C, 0x1E), Edge = Frozen(0xF0, 0x98, 0x18), Ink = Brushes.White, Dim = Frozen(0xB4, 0xA0, 0xC0);
    readonly Settings settings;
    readonly Assets assets;
    readonly Image face = new() { Width = 96, Height = 96, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBlock text = new() { Foreground = Ink, FontSize = 16, TextWrapping = TextWrapping.Wrap, LineHeight = 24 };
    readonly TextBox input = new() { FontSize = 15, Padding = new Thickness(6, 4, 6, 4), MaxLength = 1000 };
    readonly DockPanel inputRow = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly ScrollViewer scroll;
    readonly DispatcherTimer typing = new() { Interval = TimeSpan.FromMilliseconds(35) };
    readonly DispatcherTimer closing = new() { Interval = TimeSpan.FromSeconds(8) };
    readonly CancellationTokenSource life = new();
    string full = "";
    int shown, ticks;
    bool busy;

    public bool IsChatting => inputRow.Visibility == Visibility.Visible;

    public DialogWindow(Settings settings, Assets assets)
    {
        this.settings = settings;
        this.assets = assets;
        Title = "和 Niko 说话";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.NearestNeighbor);

        var send = new Button { Content = "发送", Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0) };
        send.Click += async (_, _) => await Send();
        var close = new Button { Content = "✕", Width = 28, Margin = new Thickness(6, 0, 0, 0), ToolTip = "关闭 (Esc)" };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(send, Dock.Right);
        inputRow.Children.Add(close);
        inputRow.Children.Add(send);
        inputRow.Children.Add(input);

        scroll = new ScrollViewer { Content = text, MaxHeight = 192, MinHeight = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 12, 0) };
        var top = new DockPanel();
        DockPanel.SetDock(face, Dock.Right);
        top.Children.Add(face);
        top.Children.Add(scroll);
        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(inputRow);
        Content = new Border { Background = Back, BorderBrush = Edge, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(6), Padding = new Thickness(14), Child = stack };

        typing.Tick += (_, _) => Type();
        closing.Tick += (_, _) => Close();
        input.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Send(); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        scroll.PreviewMouseLeftButtonUp += (_, _) => Finish();
        Closed += (_, _) => { typing.Stop(); closing.Stop(); life.Cancel(); };
    }

    public void OpenChat()
    {
        closing.Stop();
        inputRow.Visibility = Visibility.Visible;
        if (full.Length == 0) Say(new("smile", settings.PlayerName.Length > 0 ? $"噢！{settings.PlayerName}。怎么了？" : "噢！怎么了？"));
        Show();
        Activate();
        input.Focus();
    }

    public void Say(Reply reply, bool autoClose = false)
    {
        if (autoClose) closing.Start();
        face.Source = assets.Face(reply.Face);
        full = reply.Text;
        shown = 0;
        text.Foreground = Ink;
        text.Text = "";
        scroll.ScrollToTop();
        typing.Start();
        Show();
    }

    void Type()
    {
        if (shown >= full.Length) { typing.Stop(); return; }
        shown += char.IsHighSurrogate(full[shown]) && shown + 1 < full.Length ? 2 : 1;
        text.Text = full[..shown];
        scroll.ScrollToBottom();
        if (settings.Sound && ticks++ % 3 == 0) assets.Blip();
    }

    /// <summary>A click on the text shows the rest at once.</summary>
    void Finish()
    {
        if (!typing.IsEnabled) return;
        typing.Stop();
        shown = full.Length;
        text.Text = full;
    }

    async Task Send()
    {
        var message = input.Text.Trim();
        if (busy || message.Length == 0) return;
        busy = true;
        input.IsEnabled = false;
        typing.Stop();
        full = text.Text = "……";
        text.Foreground = Dim;
        face.Source = assets.Face("eyeclosed");
        try
        {
            var reply = await Brain.Ask(settings, message, life.Token);
            if (life.IsCancellationRequested) return;
            input.Clear();
            Say(reply);
        }
        catch (Exception e)
        {
            if (life.IsCancellationRequested) return;          // the box was closed while waiting
            // Network and API failures end here: say what happened and keep the typed message for a retry.
            Say(new("distressed", "我好像... 连不上了。\n" + (e is TaskCanceledException ? "请求超时。" : e.Message)));
            Finish();
        }
        finally
        {
            busy = false;
            if (!life.IsCancellationRequested) { input.IsEnabled = true; input.Focus(); }
        }
    }

    /// <summary>Above Niko if there is room, else below, kept inside the screen.</summary>
    public void PlaceNear(Rect pet, Rect area)
    {
        var height = ActualHeight > 0 ? ActualHeight : 180;
        var left = Math.Round(Math.Max(area.Left, Math.Min(pet.Left + pet.Width / 2 - Width / 2, area.Right - Width)));
        var top = pet.Top - height - 6;
        if (top < area.Top) top = Math.Min(pet.Bottom + 6, area.Bottom - height);
        top = Math.Round(top);
        if (Left != left) Left = left;
        if (Top != top) Top = top;
    }

    static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
