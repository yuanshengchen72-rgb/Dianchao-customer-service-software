using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FeigeCore.BreakReply;

namespace FeigeWorkbench.Views;

/// <summary>「自动回复」设置窗口：开关、时间段（下拉选择）、回复内容。</summary>
internal sealed class BreakReplyWindow : Window
{
    private static readonly string[] Hours = Enumerable.Range(0, 24).Select(h => h.ToString("00")).ToArray();
    private static readonly string[] Minutes = Enumerable.Range(0, 12).Select(m => (m * 5).ToString("00")).ToArray();

    private readonly CheckBox enabled = new() { Content = "开启自动回复", FontWeight = FontWeights.SemiBold };
    private readonly StackPanel rows = new();
    private readonly TextBox text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, Padding = new Thickness(6, 4, 6, 4) };
    public BreakReplySettings? Result { get; private set; }

    public BreakReplyWindow(BreakReplySettings s, IReadOnlyList<string> phrases)
    {
        Title = "自动回复";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        enabled.IsChecked = s.Enabled;
        text.Text = s.Text;
        var (periods, _) = BreakSchedule.Parse(s.Periods);
        foreach (var p in periods) AddRow(p);
        if (periods.Count == 0) AddRow(new BreakPeriod(new TimeOnly(12, 0), new TimeOnly(14, 0)));

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(enabled);
        root.Children.Add(Label("自动回复时间段（可以设置多段）："));
        root.Children.Add(rows);
        var add = new Button { Content = "＋ 添加时间段", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 4, 0, 0) };
        add.Click += (_, _) => AddRow(new BreakPeriod(new TimeOnly(12, 0), new TimeOnly(14, 0)));
        root.Children.Add(add);
        root.Children.Add(Label("回复内容（时间段内买家每发一条消息就回复一次）："));
        if (phrases.Count > 0)
        {
            var pick = new ComboBox { ItemsSource = phrases, Margin = new Thickness(0, 0, 0, 6), ToolTip = "从快捷短语选一条填入" };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is string p) text.Text = p; };
            root.Children.Add(new TextBlock { Text = "从快捷短语选择：", Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 2) });
            root.Children.Add(pick);
        }
        root.Children.Add(text);
        root.Children.Add(new TextBlock
        {
            Text = "说明：时间段内请保持客服状态为「在线」（小休或离线时平台不会分配新会话，软件收不到消息），工作台需要一直开着。"
                 + "官方智能客服是另外的开关（设置页或「批量操作」里），两个都开着时买家会同时收到智能客服回复和这条话术。"
                 + "自动回复后买家仍留在等待列表，客服回来后照常处理。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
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

    private static ComboBox Box(string[] items, string value) =>
        new() { ItemsSource = items, SelectedItem = items.Contains(value) ? value : items[0], Width = 56 };

    private void AddRow(BreakPeriod p)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(Box(Hours, p.Start.Hour.ToString("00")));
        row.Children.Add(new TextBlock { Text = " : ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Box(Minutes, p.Start.Minute.ToString("00")));
        row.Children.Add(new TextBlock { Text = "  至  ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Box(Hours, p.End.Hour.ToString("00")));
        row.Children.Add(new TextBlock { Text = " : ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Box(Minutes, p.End.Minute.ToString("00")));
        var remove = new Button { Content = "删除", Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(8, 0, 8, 0) };
        remove.Click += (_, _) => rows.Children.Remove(row);
        row.Children.Add(remove);
        rows.Children.Add(row);
    }

    private List<BreakPeriod> ReadRows() =>
        rows.Children.OfType<StackPanel>().Select(r =>
        {
            var b = r.Children.OfType<ComboBox>().Select(c => int.Parse((string)c.SelectedItem)).ToArray();
            return new BreakPeriod(new TimeOnly(b[0], b[1]), new TimeOnly(b[2], b[3]));
        }).ToList();

    private void Save()
    {
        var periods = ReadRows();
        if (periods.FirstOrDefault(p => p.Start == p.End) is { } same)
        {
            MessageBox.Show(this, $"时间段 {same.Start:HH\\:mm} 的开始和结束时间相同", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (enabled.IsChecked == true && periods.Count == 0) { MessageBox.Show(this, "请添加至少一个时间段", Title); return; }
        if (enabled.IsChecked == true && text.Text.Trim() == "") { MessageBox.Show(this, "请填写回复内容", Title); return; }
        Result = new BreakReplySettings
        {
            Enabled = enabled.IsChecked == true,
            Periods = BreakSchedule.Format(periods),
            Text = text.Text.Trim(),
        };
        DialogResult = true;
    }
}
