using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NikoDesktop;

/// <summary>
/// The OneShot-like text box that stays next to Niko. It only knows how to perform; what to say comes from scripts.
/// Talking mode has no input row; chat mode shows it. Choice and ask replace the row for a while (§5.2).
/// </summary>
public sealed class DialogWindow : Window
{
    static readonly Brush Back = Frozen(0x18, 0x0C, 0x1E), Edge = Frozen(0xF0, 0x98, 0x18), Ink = Brushes.White, Dim = Frozen(0xB4, 0xA0, 0xC0);
    public static readonly TimeSpan AutoClose = TimeSpan.FromSeconds(8);
    // Reading time after a line is typed (§3.4, §10.2): clamp(characters × 0.08 s, 1.2 s, 6 s).
    public const double ReadPerChar = 0.08, ReadMin = 1.2, ReadMax = 6;

    readonly Settings settings;
    readonly Assets assets;
    readonly Image face = new() { Width = 96, Height = 96, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBlock text = new() { Foreground = Ink, FontSize = 16, TextWrapping = TextWrapping.Wrap, LineHeight = 24 };
    readonly TextBox input = new() { FontSize = 15, Padding = new Thickness(6, 4, 6, 4), MaxLength = 1000 };
    readonly Button send = new() { Content = "发送", Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0) };
    readonly DockPanel inputRow = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly WrapPanel choiceRow = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly ScrollViewer scroll;
    readonly DispatcherTimer typing = new() { Interval = TimeSpan.FromMilliseconds(35) };
    readonly DispatcherTimer closing = new() { Interval = AutoClose };
    readonly CancellationTokenSource life = new();
    string full = "";
    int shown, ticks;
    bool chat, thinking;
    TaskCompletionSource? typed, reading;
    TaskCompletionSource<int>? choosing;
    TaskCompletionSource<string?>? asking;

    /// <summary>Raised when the player closes the box (✕ or Esc). Closing by script or program does not raise it.</summary>
    public event Action? UserClosed;
    /// <summary>The player sent a line in chat mode.</summary>
    public event Action<string>? MessageSent;

    public bool IsChatting => chat;
    /// <summary>Nothing has been said in this box yet.</summary>
    public bool IsBlank => full.Length == 0;
    /// <summary>Cancelled when the box closes.</summary>
    public CancellationToken Life => life.Token;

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

        send.Click += (_, _) => Send();
        var close = CloseButton();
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
        stack.Children.Add(choiceRow);
        Content = new Border { Background = Back, BorderBrush = Edge, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(6), Padding = new Thickness(14), Child = stack };

        typing.Tick += (_, _) => Type();
        closing.Tick += (_, _) => { closing.Stop(); Close(); };
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Send(); } };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; UserClose(); }
            else if (choosing is not null && e.Key is >= Key.D1 and <= Key.D4 && e.Key - Key.D1 < choiceRow.Children.Count - 1)
            { e.Handled = true; choosing.TrySetResult(e.Key - Key.D1); }
        };
        scroll.PreviewMouseLeftButtonUp += (_, _) => Skip();
        Closed += (_, _) =>
        {
            typing.Stop();
            closing.Stop();
            life.Cancel();
            typed?.TrySetCanceled();
            reading?.TrySetCanceled();
            choosing?.TrySetCanceled();
            asking?.TrySetCanceled();
        };
    }

    Button CloseButton()
    {
        var close = new Button { Content = "✕", Width = 28, Margin = new Thickness(6, 0, 0, 0), ToolTip = "关闭 (Esc)" };
        close.Click += (_, _) => UserClose();
        return close;
    }

    void UserClose()
    {
        UserClosed?.Invoke();
        Close();
    }

    /// <summary>Switches to chat mode (input row shown) and takes the focus.</summary>
    public void OpenChat()
    {
        closing.Stop();
        chat = true;
        RestoreRow();
        Show();
        Activate();
        input.Focus();
    }

    void RestoreRow()
    {
        if (choosing is not null) return;
        inputRow.Visibility = chat || asking is not null ? Visibility.Visible : Visibility.Collapsed;
        send.Content = asking is not null ? "回答" : "发送";
        input.IsEnabled = asking is not null || !thinking;
    }

    public void SetFace(string name) => face.Source = assets.Face(name);

    /// <summary>Starts typing a line without waiting (used by --render).</summary>
    public void Show(string faceName, string line) => _ = SayAsync(line, faceName, false, CancellationToken.None);

    public static TimeSpan ReadingTime(string line) =>
        TimeSpan.FromSeconds(Math.Clamp(ScriptParser.Length(line) * ReadPerChar, ReadMin, ReadMax));

    public async Task SayAsync(string line, string? faceName, bool waitForReading, CancellationToken ct)
    {
        closing.Stop();
        if (faceName is not null) SetFace(faceName);
        full = line;
        shown = 0;
        text.Foreground = Ink;
        text.Text = "";
        scroll.ScrollToTop();
        typed?.TrySetResult();      // a line still typing ends here; it is not an error
        var done = typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typing.Start();
        Show();
        using (ct.Register(() => done.TrySetCanceled()))
            await done.Task;
        if (!waitForReading) return;
        var read = reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await Task.WhenAny(read.Task, Task.Delay(ReadingTime(line), ct)); }
        finally { if (reading == read) reading = null; }
        ct.ThrowIfCancellationRequested();
    }

    void Type()
    {
        if (shown >= full.Length) { typing.Stop(); typed?.TrySetResult(); return; }
        shown += char.IsHighSurrogate(full[shown]) && shown + 1 < full.Length ? 2 : 1;
        text.Text = full[..shown];
        scroll.ScrollToBottom();
        if (settings.Sound && ticks++ % 3 == 0) assets.Blip();
    }

    /// <summary>A click on the text: while typing, show the rest at once; after that, go on to the next step.</summary>
    void Skip()
    {
        if (typing.IsEnabled)
        {
            typing.Stop();
            shown = full.Length;
            text.Text = full;
            typed?.TrySetResult();
        }
        else reading?.TrySetResult();
    }

    public async Task<int> ChoiceAsync(IReadOnlyList<string> labels, TimeSpan timeout, CancellationToken ct)
    {
        closing.Stop();
        var pick = choosing = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        choiceRow.Children.Clear();
        for (var i = 0; i < labels.Count; i++)
        {
            var index = i;
            var b = new Button { Content = labels[i], Padding = new Thickness(14, 3, 14, 3), Margin = new Thickness(0, 0, 8, 6), ToolTip = $"按 {i + 1} 选择" };
            b.Click += (_, _) => pick.TrySetResult(index);
            choiceRow.Children.Add(b);
        }
        choiceRow.Children.Add(CloseButton());
        inputRow.Visibility = Visibility.Collapsed;
        choiceRow.Visibility = Visibility.Visible;
        Show();
        try
        {
            var done = await Task.WhenAny(pick.Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();
            return done == pick.Task ? await pick.Task : -1;
        }
        finally
        {
            choosing = null;
            choiceRow.Visibility = Visibility.Collapsed;
            choiceRow.Children.Clear();
            RestoreRow();
        }
    }

    public async Task<string?> AskAsync(string prompt, TimeSpan timeout, CancellationToken ct)
    {
        await SayAsync(prompt, null, false, ct);
        var answer = asking = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        input.Clear();
        RestoreRow();
        Show();
        Activate();
        input.Focus();
        try
        {
            var done = await Task.WhenAny(answer.Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();
            return done == answer.Task ? await answer.Task : null;
        }
        finally
        {
            asking = null;
            RestoreRow();
        }
    }

    void Send()
    {
        var message = input.Text.Trim();
        if (message.Length == 0) return;
        if (asking is { } a) { input.Clear(); a.TrySetResult(message); return; }
        if (thinking || !chat) return;
        MessageSent?.Invoke(message);
    }

    /// <summary>Waiting for the model: dim "……", thinking face, input locked; the typed text stays for a retry.</summary>
    public void BeginThinking()
    {
        thinking = true;
        typing.Stop();
        typed?.TrySetResult();
        full = text.Text = "……";
        text.Foreground = Dim;
        SetFace("eyeclosed");
        RestoreRow();
    }

    public void EndThinking(bool clearInput)
    {
        thinking = false;
        if (clearInput) input.Clear();
        RestoreRow();
        if (chat && IsActive) input.Focus();
    }

    /// <summary>After a script: a box in talking mode closes by itself after a while.</summary>
    public void ScriptEnded()
    {
        if (!chat && IsVisible) closing.Start();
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
