using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FeigeWorkbench.Views;

/// <summary>通用输入弹窗（备注、分组名、短语）。</summary>
internal sealed class PromptWindow : Window
{
    private readonly TextBox box;

    private PromptWindow(string title, string label, string value, bool multiline)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        box = new TextBox
        {
            Text = value,
            AcceptsReturn = multiline,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = multiline ? 92 : 34,
        };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "确定", IsDefault = !multiline, Width = 80 };
        if (multiline && Application.Current?.TryFindResource("AccentButton") is Style accent)
            ok.Style = accent;
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var root = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        root.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0x40, 0x54)),
            Margin = new Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(box);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
    }

    public static string? Ask(Window owner, string title, string label, string value = "", bool multiline = false)
    {
        var w = new PromptWindow(title, label, value, multiline) { Owner = owner };
        return w.ShowDialog() == true ? w.box.Text.Trim() : null;
    }
}
