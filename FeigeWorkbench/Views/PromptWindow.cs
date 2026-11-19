using System.Windows;
using System.Windows.Controls;

namespace FeigeWorkbench.Views;

/// <summary>简单的文字输入框（备注、分组名、短语）。</summary>
internal sealed class PromptWindow : Window
{
    private readonly TextBox box;

    private PromptWindow(string title, string label, string value, bool multiline)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        box = new TextBox { Text = value, Padding = new Thickness(6, 4, 6, 4), AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap, MinHeight = multiline ? 90 : 0 };
        var ok = new Button { Content = "确定", IsDefault = !multiline, Width = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80 };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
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
