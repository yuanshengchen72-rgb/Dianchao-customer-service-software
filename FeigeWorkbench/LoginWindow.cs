using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FeigeListener;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FeigeWorkbench;

/// <summary>
/// 抖店官方登录窗口：用户自己输入账号、密码、验证码（软件不读不存）。
/// 每 3 秒取一次窗口 Cookie 试探子账号是否已登录，成功后返回 Cookie 并关闭。
/// </summary>
internal sealed class LoginWindow : Window
{
    private const string LoginUrl = "https://fxg.jinritemai.com/login/common";
    private readonly CoreWebView2Environment environment;
    private readonly string userAgent;
    private readonly WebView2 view = new();
    private readonly TextBlock state = new() { Margin = new Thickness(14, 8, 14, 8), Foreground = System.Windows.Media.Brushes.DimGray, TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool checking;

    public CookieContainer? Account { get; private set; }
    public AccountProbe? Probe { get; private set; }

    public LoginWindow(CoreWebView2Environment environment, string userAgent)
    {
        this.environment = environment;
        this.userAgent = userAgent;
        Title = "登录抖店子账号";
        Width = 1100;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel();
        state.Text = "请在下方抖店官方页面登录子账号（账号、密码、验证码由你自己输入，本软件不读取、不保存）。登录到“请选择店铺”或进入后台即可，本窗口会自动关闭并登录名下全部店铺。";
        DockPanel.SetDock(state, Dock.Top);
        root.Children.Add(state);
        root.Children.Add(view);
        Content = root;
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { poll.Stop(); view.Dispose(); };
        poll.Tick += async (_, _) => await CheckAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "account-login";
            await view.EnsureCoreWebView2Async(environment, options);
            // 每次登录从干净状态开始，便于换另一个子账号
            view.CoreWebView2.CookieManager.DeleteAllCookies();
            view.CoreWebView2.NewWindowRequested += (_, a) => { a.Handled = true; view.CoreWebView2.Navigate(a.Uri); };
            view.Source = new Uri(LoginUrl);
            poll.Start();
        }
        catch (Exception ex)
        {
            state.Text = $"无法打开登录页：{ex.Message}";
        }
    }

    private async Task CheckAsync()
    {
        if (checking || view.CoreWebView2 == null) return;
        checking = true;
        try
        {
            var cookies = await view.CoreWebView2.CookieManager.GetCookiesAsync(null);
            if (!cookies.Any(c => c.Name is "sid_ucp_sso_v1_doudian" or "sessionid")) return;
            var jar = new CookieContainer();
            foreach (var c in cookies)
            {
                if (!c.Domain.EndsWith("jinritemai.com", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var cookie = new Cookie(c.Name, c.Value, string.IsNullOrEmpty(c.Path) ? "/" : c.Path, c.Domain)
                        { Secure = c.IsSecure, HttpOnly = c.IsHttpOnly };
                    if (!c.IsSession) cookie.Expires = c.Expires;
                    jar.Add(cookie);
                }
                catch (CookieException) { }
            }
            var probe = await ShopLoginClient.ProbeAsync(jar, userAgent, CancellationToken.None);
            if (probe.Shops.Count == 0) { state.Text = "已登录，但这个子账号看不到任何店铺。"; return; }
            Account = jar;
            Probe = probe;
            poll.Stop();
            DialogResult = true;
        }
        catch (ShopLoginException) { /* 还没登录完成，继续等 */ }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) { }
        finally { checking = false; }
    }
}
