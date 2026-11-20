using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FeigeCore.Licensing;

namespace FeigeWorkbench.Views;

/// <summary>软件账号登录（发布中心账号）；首次登录要求修改密码。</summary>
internal sealed class LicenseWindow : Window
{
    private readonly LicenseClient client;
    private readonly LicenseStore store;
    private readonly TextBox login = new() { Padding = new Thickness(6, 5, 6, 5) };
    private readonly PasswordBox password = new() { Padding = new Thickness(6, 5, 6, 5) };
    private readonly PasswordBox newPassword = new() { Padding = new Thickness(6, 5, 6, 5) };
    private readonly PasswordBox newPassword2 = new() { Padding = new Thickness(6, 5, 6, 5) };
    private readonly StackPanel changePanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock message = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button ok = new() { Content = "登录", IsDefault = true, MinWidth = 110, Padding = new Thickness(16, 6, 16, 6) };
    private LicenseSession? pending;

    public LicenseSession? Session { get; private set; }

    public LicenseWindow(LicenseClient client, LicenseStore store, string? lastLogin, string? notice)
    {
        this.client = client;
        this.store = store;
        Title = "登录电潮抖店客服平台";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        login.Text = lastLogin ?? "";
        message.Text = notice ?? "";

        Background = Brushes.White;
        var ink = new SolidColorBrush(Color.FromRgb(0x1B, 0x2B, 0x3A));
        var muted = new SolidColorBrush(Color.FromRgb(0x6A, 0x7E, 0x89));
        var root = new StackPanel { Margin = new Thickness(32, 28, 32, 24) };
        var logo = new System.Windows.Controls.Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/logo.png")),
            Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        root.Children.Add(logo);
        root.Children.Add(new TextBlock { Text = "电潮抖店客服平台", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = ink, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) });
        root.Children.Add(new TextBlock { Text = "请使用管理员分配的账号登录", Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 20) });
        foreach (var box in new Control[] { login, password, newPassword, newPassword2 }) box.MinHeight = 34;
        root.Children.Add(Label("账号（手机号）", 0));
        root.Children.Add(login);
        root.Children.Add(Label("密码", 12));
        root.Children.Add(password);
        changePanel.Children.Add(new TextBlock { Text = "首次登录请设置新密码", FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(0, 16, 0, 4) });
        changePanel.Children.Add(Label("新密码（至少 8 位）", 4));
        changePanel.Children.Add(newPassword);
        changePanel.Children.Add(Label("再输一次新密码", 12));
        changePanel.Children.Add(newPassword2);
        root.Children.Add(changePanel);
        root.Children.Add(message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "退出", IsCancel = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        root.Children.Add(buttons);
        Content = root;
        ok.Click += async (_, _) => await SubmitAsync();
        Loaded += (_, _) => { if (login.Text == "") login.Focus(); else password.Focus(); };
    }

    private static TextBlock Label(string text, double top) =>
        new() { Text = text, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x3E, 0x54, 0x64)), Margin = new Thickness(0, top, 0, 5) };

    private async Task SubmitAsync()
    {
        ok.IsEnabled = false;
        message.Text = "";
        try
        {
            if (pending == null)
            {
                if (login.Text.Trim() == "" || password.Password == "") { message.Text = "请输入账号和密码"; return; }
                var r = await client.SignInAsync(login.Text, password.Password, store.InstallationId(), Environment.MachineName, CancellationToken.None);
                if (!r.Ok || r.Session == null) { message.Text = r.Message; return; }
                if (r.Session.MustChangePassword)
                {
                    pending = r.Session;
                    changePanel.Visibility = Visibility.Visible;
                    ok.Content = "修改密码并登录";
                    login.IsEnabled = password.IsEnabled = false;
                    newPassword.Focus();
                    return;
                }
                Finish(r.Session);
                return;
            }
            if (newPassword.Password.Length < 8) { message.Text = "新密码至少 8 位"; return; }
            if (newPassword.Password != newPassword2.Password) { message.Text = "两次输入的新密码不一致"; return; }
            var c = await client.ChangePasswordAsync(pending.AccessToken, password.Password, newPassword.Password, CancellationToken.None);
            if (!c.Ok) { message.Text = c.Message; return; }
            // 改密后重新登录拿新会话
            var again = await client.SignInAsync(login.Text, newPassword.Password, store.InstallationId(), Environment.MachineName, CancellationToken.None);
            if (!again.Ok || again.Session == null) { message.Text = again.Message; return; }
            Finish(again.Session);
        }
        finally
        {
            ok.IsEnabled = true;
        }
    }

    private void Finish(LicenseSession session)
    {
        store.Save(new StoredLicense(session.Login, session.RefreshToken, DateTimeOffset.Now));
        Session = session;
        DialogResult = true;
    }
}
