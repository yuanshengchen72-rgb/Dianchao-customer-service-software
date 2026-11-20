using System.Windows;
using System.Windows.Controls;
using FeigeCore.BreakReply;

namespace FeigeWorkbench.Views;

/// <summary>「休息时间自动回复」设置窗口。</summary>
internal sealed class BreakReplyWindow : Window
{
    private readonly CheckBox enabled = new() { Content = "开启休息时间自动回复", FontWeight = FontWeights.SemiBold };
    private readonly TextBox periods = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBox text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, Padding = new Thickness(6, 4, 6, 4) };
    private readonly CheckBox robot = new() { Content = "休息开始时关闭平台智能客服，结束后按原来的场景恢复" };
    public BreakReplySettings? Result { get; private set; }

    public BreakReplyWindow(BreakReplySettings s, IReadOnlyList<string> phrases)
    {
        Title = "休息时间自动回复";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");

        enabled.IsChecked = s.Enabled;
        periods.Text = s.Periods;
        text.Text = s.Text;
        robot.IsChecked = s.ToggleRobot;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(enabled);
        root.Children.Add(Label("休息时间段（每行一段，例如 12:00-14:00）："));
        root.Children.Add(periods);
        root.Children.Add(Label("自动回复内容（每位买家每次休息只回一次）："));
        if (phrases.Count > 0)
        {
            var pick = new ComboBox { ItemsSource = phrases, Margin = new Thickness(0, 0, 0, 6), ToolTip = "从快捷短语选一条填入" };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is string p) text.Text = p; };
            root.Children.Add(new TextBlock { Text = "从快捷短语选择：", Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 0, 0, 2) });
            root.Children.Add(pick);
        }
        root.Children.Add(text);
        root.Children.Add(new Border { Height = 10 });
        root.Children.Add(robot);
        root.Children.Add(new TextBlock
        {
            Text = "说明：休息期间请保持客服状态为「在线」（小休或离线时平台不会分配新会话，软件收不到消息）。"
                 + "自动回复由软件在该店飞鸽页面里代发，工作台需要一直开着；自动回复后买家仍留在等待列表，客服回来后照常处理。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 10, 0, 0),
        });

        var ok = new Button { Content = "保存", Width = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80 };
        ok.Click += (_, _) => Save();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
    }

    private static TextBlock Label(string t) => new() { Text = t, Margin = new Thickness(0, 12, 0, 4) };

    private void Save()
    {
        var (list, error) = BreakSchedule.Parse(periods.Text);
        if (error != null) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (enabled.IsChecked == true && list.Count == 0) { MessageBox.Show(this, "请填写至少一个休息时间段", Title); return; }
        if (enabled.IsChecked == true && text.Text.Trim() == "") { MessageBox.Show(this, "请填写自动回复内容", Title); return; }
        Result = new BreakReplySettings
        {
            Enabled = enabled.IsChecked == true,
            Periods = periods.Text.Trim(),
            Text = text.Text.Trim(),
            ToggleRobot = robot.IsChecked == true,
        };
        DialogResult = true;
    }
}
