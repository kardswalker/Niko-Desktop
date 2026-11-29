using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NikoDesktop;

public sealed class SettingsWindow : Window
{
    /// <summary>Set when the game folder changed and its files could be loaded.</summary>
    public Assets? NewAssets { get; private set; }

    /// <param name="stopScripts">Used by the sandbox window before a restore or clear.</param>
    public SettingsWindow(Settings s, Action? stopScripts = null)
    {
        Title = "Niko 设置";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var panel = new StackPanel { Margin = new Thickness(16) };
        T Row<T>(string label, T control) where T : UIElement
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 3) });
            panel.Children.Add(control);
            return control;
        }

        var game = Row("OneShot 游戏文件夹（素材从这里读取）", new TextBox { Text = s.GameDir });
        var name = Row("Niko 怎么称呼你", new TextBox { Text = s.PlayerName, MaxLength = 30 });
        var provider = Row("对话方式", new ComboBox());
        provider.Items.Add("离线（固定台词）");
        provider.Items.Add("OpenAI 兼容接口（含 DeepSeek、Ollama 等）");
        provider.Items.Add("Claude API");
        var url = Row("接口地址", new TextBox { Text = s.BaseUrl });
        var model = Row("模型名", new TextBox { Text = s.Model });
        var key = Row(s.ProtectedKey.Length > 0 ? "API 密钥（已保存，留空表示不修改）" : "API 密钥（本机模型可留空）", new PasswordBox());
        var forget = new CheckBox { Content = "删除已保存的密钥", Margin = new Thickness(0, 4, 0, 0), Visibility = s.ProtectedKey.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(forget);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(hint);
        var tier = Row("模型能力", new ComboBox());
        tier.Items.Add("基础（适合本地小模型）");
        tier.Items.Add("完整（条件、变量、提问等）");
        var tierHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 0),
            Text = "基础档只用说话、表情、动作、走动和选项；完整档还能用条件、变量、提问和等待点击。本地小模型建议选基础。" };
        panel.Children.Add(tierHint);
        var jsonMode = new CheckBox { Content = "JSON 模式（接口支持 response_format 时可以打开）", IsChecked = s.JsonMode, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(jsonMode);
        // §7.1: until the player picks a tier, it follows the provider (full for Claude, basic otherwise).
        var tierChosen = s.Tier is not null;
        var settingTier = false;
        tier.SelectionChanged += (_, _) => { if (!settingTier) tierChosen = true; };
        var scale = Row("大小", new ComboBox());
        foreach (var n in new[] { 1, 2, 3, 4 }) scale.Items.Add($"{n} 倍");
        scale.SelectedIndex = Math.Clamp(s.Scale, 1, 4) - 1;
        var sound = new CheckBox { Content = "打字音效", IsChecked = s.Sound, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(sound);

        void Refresh()
        {
            var p = (Provider)provider.SelectedIndex;
            url.IsEnabled = model.IsEnabled = key.IsEnabled = tier.IsEnabled = p != Provider.Offline;
            jsonMode.Visibility = p == Provider.OpenAICompatible ? Visibility.Visible : Visibility.Collapsed;
            if (!tierChosen)
            {
                settingTier = true;
                tier.SelectedIndex = (int)Settings.DefaultTier(p);
                settingTier = false;
            }
            hint.Text = p switch
            {
                Provider.OpenAICompatible => "接口地址填到 /v1 为止，例如本机 Ollama 是 http://localhost:11434/v1。聊天内容和记忆会发送给这个接口。",
                Provider.Claude => $"接口地址留空即可；模型名留空时使用 {Brain.DefaultClaudeModel}。聊天内容和记忆会发送给 Anthropic，按用量计费。",
                _ => "不联网，只会说固定的几句话。",
            };
        }
        provider.SelectionChanged += (_, _) => Refresh();
        settingTier = true;
        tier.SelectedIndex = (int)s.EffectiveTier;
        settingTier = false;
        provider.SelectedIndex = (int)s.Provider;
        Refresh();

        var space = new Button { Content = "Niko 的小空间…", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        space.Click += (_, _) => new SandboxWindow(Sandbox.Default, Snapshots.Default, stopScripts ?? (() => { })) { Owner = this }.ShowDialog();
        panel.Children.Add(space);
        panel.Children.Add(new TextBlock { Text = "查看 Niko 存的文件、备份和回滚。", Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 0) });

        var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(24, 5, 24, 5) };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(24, 5, 24, 5), Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        save.Click += (_, _) =>
        {
            var p = (Provider)provider.SelectedIndex;
            var address = url.Text.Trim();
            var plainRemote = false;      // http to another machine: allowed, but only after a warning
            if (p != Provider.Offline && address.Length > 0)
            {
                if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
                { Warn("接口地址要以 https:// 或 http:// 开头。"); return; }
                plainRemote = u.Scheme == "http" && !u.IsLoopback;
            }
            // Ask again only when something that gets sent, or where it goes, has changed.
            if (plainRemote && (p != s.Provider || address != s.BaseUrl || key.Password.Trim().Length > 0) &&
                MessageBox.Show(this,
                    "这个地址使用 http，没有加密。API 密钥、聊天内容和 Niko 的记忆会明文传输，同一网络里的设备可能看到。\n\n只建议在你信任的局域网里使用。仍然保存吗？",
                    "Niko", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            var dir = game.Text.Trim().Trim('"');
            if (dir != s.GameDir)
            {
                try { NewAssets = new Assets(dir); }
                catch (Exception e) { Warn("读不到这个文件夹里的素材：" + e.Message); return; }
            }
            // A saved key belongs to the service it was typed for: never send it somewhere new.
            var moved = p != s.Provider || address != s.BaseUrl;
            s.GameDir = dir;
            s.PlayerName = name.Text.Trim();
            s.Provider = p;
            s.BaseUrl = address;
            s.Model = model.Text.Trim();
            if (key.Password.Trim().Length > 0) s.SetApiKey(key.Password.Trim());
            else if (forget.IsChecked == true || moved) s.SetApiKey("");
            s.Scale = scale.SelectedIndex + 1;
            s.Sound = sound.IsChecked == true;
            s.Tier = tierChosen ? (Tier)tier.SelectedIndex : null;
            s.JsonMode = jsonMode.IsChecked == true;
            s.Save();
            DialogResult = true;
        };
    }

    void Warn(string message) => MessageBox.Show(this, message, "Niko", MessageBoxButton.OK, MessageBoxImage.Warning);
}
