using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NikoDesktop;

/// <summary>
/// "Niko 的小空间": usage, the sandbox folder, snapshots with backup and restore, and clearing (docs/p2-design.md §8.1).
/// Plain system style.
/// </summary>
public sealed class SandboxWindow : Window
{
    readonly Sandbox sandbox;
    readonly Snapshots snapshots;
    readonly Action stopScripts;
    readonly TextBlock usage = new() { Margin = new Thickness(0, 0, 0, 4) };
    readonly TextBlock notice = new() { Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
    readonly ListView list = new() { Height = 220, SelectionMode = SelectionMode.Single };
    readonly List<Button> actions = [];
    Button? restore;
    bool busy;

    sealed record Row(SnapshotInfo Info, string Time, string Reason, string Size);

    /// <param name="stopScripts">Cancels the running script and closes the box before a restore or clear (§6.4 step 2).</param>
    public SandboxWindow(Sandbox sandbox, Snapshots snapshots, Action stopScripts)
    {
        this.sandbox = sandbox;
        this.snapshots = snapshots;
        this.stopScripts = stopScripts;
        Title = "Niko 的小空间";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Heading("占用"));
        panel.Children.Add(usage);
        panel.Children.Add(Buttons(Action("打开文件夹", OpenSandboxFolder)));
        panel.Children.Add(new TextBlock
        {
            Text = "可以打开文件夹看看 Niko 存了什么。在外面改动的文件，下次 Niko 计算时生效。",
            Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
        });

        panel.Children.Add(Heading("快照"));
        var view = new GridView();
        view.Columns.Add(new GridViewColumn { Header = "时间", Width = 170, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Time)) });
        view.Columns.Add(new GridViewColumn { Header = "原因", Width = 120, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Reason)) });
        view.Columns.Add(new GridViewColumn { Header = "大小", Width = 100, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Size)) });
        list.View = view;
        panel.Children.Add(list);
        panel.Children.Add(notice);
        restore = Action("回滚到所选…", RestoreSelected);
        panel.Children.Add(Buttons(Action("立即备份", BackUp), restore, Action("打开快照文件夹", OpenSnapshotFolder)));
        restore.IsEnabled = false;
        list.SelectionChanged += (_, _) => restore.IsEnabled = list.SelectedItem is not null && !busy;

        panel.Children.Add(Heading("危险操作"));
        panel.Children.Add(Buttons(Action("清空沙箱…", Clear)));

        var close = new Button { Content = "关闭", IsCancel = true, Padding = new Thickness(24, 5, 24, 5) };
        close.Click += (_, _) => Close();
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { close } });
        Content = panel;
        Loaded += (_, _) => Refresh(recount: true);
    }

    static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 12, 0, 4) };

    Button Action(string text, Func<Task> run)
    {
        var b = new Button { Content = text, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        b.Click += async (_, _) =>
        {
            SetBusy(true);
            try { await run(); }
            catch (Exception e) { MessageBox.Show(this, "没有成功：" + e.Message, "Niko", MessageBoxButton.OK, MessageBoxImage.Warning); }
            finally
            {
                SetBusy(false);
                Refresh(recount: false);
            }
        };
        actions.Add(b);
        return b;
    }

    static StackPanel Buttons(params Button[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var b in buttons) p.Children.Add(b);
        return p;
    }

    void SetBusy(bool value)
    {
        busy = value;
        foreach (var b in actions) b.IsEnabled = !busy;
        if (restore is not null) restore.IsEnabled = !busy && list.SelectedItem is not null;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    void Refresh(bool recount)
    {
        if (recount) sandbox.Fs.Recount();
        var u = sandbox.Fs.Usage;
        usage.Text = $"已用 {Size(u.Bytes)} / {Size(u.MaxBytes)}，文件 {u.Files} / {u.MaxFiles}（版本 {snapshots.Revision}）";
        list.ItemsSource = snapshots.List()
            .Select(s => new Row(s, s.Time.ToString("yyyy-MM-dd HH:mm:ss"), ReasonText(s.Reason), Size(s.Size)))
            .ToList();
        var total = snapshots.TotalBytes;
        notice.Text = snapshots.LastPruneBySize || total > Snapshots.DefaultMaxTotalBytes
            ? $"快照文件夹超过了 {Size(Snapshots.DefaultMaxTotalBytes)}，已经从最旧的开始删除（现在 {Size(total)}）。"
            : "";
        notice.Visibility = notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static string ReasonText(SnapshotReason r) => r switch
    {
        SnapshotReason.Daily => "每日",
        SnapshotReason.Manual => "手动",
        SnapshotReason.BeforeRestore => "回滚前",
        SnapshotReason.BeforeConsolidation => "整理前",
        _ => r.ToString(),
    };

    static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB",
    };

    Task OpenSandboxFolder()
    {
        sandbox.Paths.EnsureLayout();
        Explore(sandbox.Paths.Root);
        return Task.CompletedTask;
    }

    Task OpenSnapshotFolder()
    {
        Directory.CreateDirectory(snapshots.Folder);
        Explore(snapshots.Folder);
        return Task.CompletedTask;
    }

    static void Explore(string folder) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });

    async Task BackUp()
    {
        var made = await snapshots.CreateAsync(SnapshotReason.Manual);
        Refresh(recount: false);
        if (made is not null) list.SelectedItem = ((IEnumerable<Row>)list.ItemsSource).FirstOrDefault(r => r.Info.FileName == made.FileName);
    }

    async Task RestoreSelected()
    {
        if (list.SelectedItem is not Row row) return;
        var when = row.Info.Time.ToString("yyyy-MM-dd HH:mm:ss");
        if (MessageBox.Show(this, $"回滚会用 {when} 的备份替换 Niko 现在的沙箱，之后的改动都会丢失。回滚前会先自动备份一次。\n\n要回滚吗？",
                "Niko", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        stopScripts();
        await snapshots.RestoreAsync(row.Info);
        Refresh(recount: false);
        MessageBox.Show(this, "已回滚。", "Niko");
    }

    async Task Clear()
    {
        if (MessageBox.Show(this, "清空会删除 Niko 小空间里的所有文件（包括 memory/ 和 scripts/），只留下空的文件夹。清空前会先自动备份一次，可以在快照列表里回滚到“回滚前”的那一份。\n\n要清空吗？",
                "Niko", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        stopScripts();
        await snapshots.ClearAsync();
        Refresh(recount: false);
        MessageBox.Show(this, "已清空。", "Niko");
    }
}
