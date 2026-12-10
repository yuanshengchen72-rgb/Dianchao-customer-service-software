using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FeigeCore.Pages;
using FeigeCore.Security;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FeigeWorkbench;

/// <summary>
/// 抖店官方子账号登录窗口：
/// 1. 自动切换至「邮箱登录 / 密码登录」标签页，通过 WebView2 原生消息跨帧实时记录邮箱和密码（勾选保存时）；
/// 2. 重登时自动填入已保存的邮箱与密码并勾好协议，绝不代点登录提交按钮，由用户核对后自行点击登录。
/// </summary>
internal sealed class LoginWindow : Window
{
    private static string LoginUrl => SecretVault.Get("doudian_login_url");
    private readonly CoreWebView2Environment environment;
    private readonly string userAgent;
    private readonly string prefillLogin;
    private readonly string prefillPassword;
    private readonly WebView2 view = new();
    private readonly TextBlock state = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly CheckBox rememberCheck = new() { Content = "本机加密保存密码（下次重登自动填入）", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool checking;
    private bool autoFillTriggered;
    private string liveCapturedLogin = "";
    private string liveCapturedPassword = "";

    public CookieContainer? Account { get; private set; }
    public AccountProbe? Probe { get; private set; }
    public string CapturedLoginId { get; private set; } = "";
    public string CapturedPassword { get; private set; } = "";
    public bool RememberPassword => rememberCheck.IsChecked == true;
    public bool Skipped { get; private set; }

    public LoginWindow(
        CoreWebView2Environment environment, string userAgent,
        string? prefillLogin = null, string? prefillPassword = null,
        bool defaultRememberPwd = true, string? queueHint = null)
    {
        this.environment = environment;
        this.userAgent = userAgent;
        this.prefillLogin = (prefillLogin ?? "").Trim();
        this.prefillPassword = prefillPassword ?? "";
        rememberCheck.IsChecked = defaultRememberPwd;

        Title = string.IsNullOrEmpty(queueHint) ? "登录抖店子账号" : $"重新登录抖店子账号 · {queueHint}";
        Width = 1100;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var root = new DockPanel();
        var topBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 9, 16, 9),
        };

        var headerDock = new DockPanel();
        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (this.prefillLogin != "")
        {
            var refillBtn = new Button
            {
                Content = "重新填入",
                Padding = new Thickness(10, 3, 10, 3),
                MinHeight = 28,
                FontSize = 12,
                ToolTip = "重新切换邮箱登录并填入已保存的账号密码",
            };
            refillBtn.Click += async (_, _) =>
            {
                if (view.CoreWebView2 != null) await RunAutoFillAsync(view.CoreWebView2, force: true);
            };
            rightTools.Children.Add(refillBtn);
        }
        rightTools.Children.Add(rememberCheck);
        if (!string.IsNullOrEmpty(queueHint))
        {
            var skipBtn = new Button { Content = "跳过此账号", Padding = new Thickness(10, 3, 10, 3), MinHeight = 28, FontSize = 12, Margin = new Thickness(10, 0, 0, 0) };
            skipBtn.Click += (_, _) => { Skipped = true; DialogResult = false; };
            rightTools.Children.Add(skipBtn);
        }
        DockPanel.SetDock(rightTools, Dock.Right);
        headerDock.Children.Add(rightTools);

        state.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0x40, 0x54));
        state.Text = this.prefillLogin != "" && this.prefillPassword != ""
            ? $"正在自动填入「{this.prefillLogin}」和密码… 填好后请点击页面「登录」按钮"
            : this.prefillLogin != ""
                ? $"已自动填入「{this.prefillLogin}」，请输入密码并点「登录」（本次登录将记住密码）"
                : "请输入邮箱和密码登录，完成后将自动关闭窗口并同步名下全部店铺";
        headerDock.Children.Add(state);
        topBar.Child = headerDock;

        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);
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
            var core = view.CoreWebView2;

            // 每次登录从干净状态开始，便于切换另一个子账号或刷新过期凭证
            core.CookieManager.DeleteAllCookies();
            core.WebMessageReceived += (_, e) => OnWebMessage(e);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(SecretVault.Get("js_login_capture"));
            core.NewWindowRequested += (_, a) => { a.Handled = true; core.Navigate(a.Uri); };
            core.NavigationCompleted += async (_, e) =>
            {
                if (!e.IsSuccess || autoFillTriggered) return;
                var uri = core.Source ?? "";
                if (!uri.Contains("/login", StringComparison.OrdinalIgnoreCase)) return;
                autoFillTriggered = true;
                await RunAutoFillAsync(core, force: false);
            };
            view.Source = new Uri(LoginUrl);
            poll.Start();
        }
        catch (Exception ex)
        {
            state.Text = $"无法打开登录页：{ex.Message}";
        }
    }

    private void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw) || raw[0] != '{') return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tp) || tp.GetString() != "fg_cap") return;
            var kind = root.TryGetProperty("kind", out var ke) ? ke.GetString() ?? "" : "";
            var val = root.TryGetProperty("value", out var ve) ? ve.GetString() ?? "" : "";
            if (kind == "u")
            {
                var trimmed = val.Trim();
                if (ShopVault.IsValidLoginAccount(trimmed)) liveCapturedLogin = trimmed;
            }
            else if (kind == "p" && val != "")
            {
                liveCapturedPassword = val;
            }
        }
        catch (Exception) { }
    }

    private async Task RunAutoFillAsync(CoreWebView2 core, bool force)
    {
        try
        {
            var call = PageScript.BuildCallArgs(SecretVault.Get("js_login_autofill"), prefillLogin, prefillPassword, force);
            var args = JsonSerializer.Serialize(new { expression = call, awaitPromise = true, returnByValue = true, userGesture = true });
            var raw = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
            if (prefillLogin != "")
            {
                if (raw.Contains("filled_both", StringComparison.Ordinal))
                    state.Text = $"已自动填入「{prefillLogin}」和密码，请核对后点击页面「登录」按钮";
                else if (raw.Contains("filled_login", StringComparison.Ordinal))
                    state.Text = prefillPassword == ""
                        ? $"已自动填入「{prefillLogin}」，请输入密码并点「登录」（本次登录将记住密码）"
                        : $"已填入「{prefillLogin}」，若密码框未填满请点右上角「重新填入」";
                else if (raw.Contains("input_not_found", StringComparison.Ordinal))
                    state.Text = $"页面尚未显示邮箱输入框，可手动切到「邮箱登录」后点右上角「重新填入」";
            }
        }
        catch (Exception) { }
    }

    private async Task<(string Login, string Pwd)> ReadAndClearCapturedAsync(CoreWebView2 core)
    {
        try
        {
            const string expr = """
                (() => {
                  let u = '', p = '';
                  try {
                    u = sessionStorage.getItem('__fg_u') || '';
                    p = sessionStorage.getItem('__fg_p') || '';
                    sessionStorage.removeItem('__fg_u');
                    sessionStorage.removeItem('__fg_p');
                  } catch {}
                  return JSON.stringify({ u, p });
                })()
                """;
            var raw = await core.ExecuteScriptAsync(expr);
            using var outer = JsonDocument.Parse(raw);
            if (outer.RootElement.ValueKind != JsonValueKind.String) return ("", "");
            using var inner = JsonDocument.Parse(outer.RootElement.GetString()!);
            var u = inner.RootElement.TryGetProperty("u", out var ue) ? ue.GetString() ?? "" : "";
            var p = inner.RootElement.TryGetProperty("p", out var pe) ? pe.GetString() ?? "" : "";
            return (u.Trim(), p);
        }
        catch (Exception)
        {
            return ("", "");
        }
    }

    private async Task CheckAsync()
    {
        if (checking || view.CoreWebView2 == null) return;
        checking = true;
        try
        {
            var core = view.CoreWebView2;
            var cookies = await core.CookieManager.GetCookiesAsync(null);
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

            var (ssLogin, ssPwd) = await ReadAndClearCapturedAsync(core);
            var capLogin = liveCapturedLogin != "" ? liveCapturedLogin : ssLogin;
            var capPwd = liveCapturedPassword != "" ? liveCapturedPassword : ssPwd;
            var validCapLogin = ShopVault.IsValidLoginAccount(capLogin) && !string.Equals(capLogin, capPwd, StringComparison.Ordinal)
                ? capLogin
                : "";
            CapturedLoginId = validCapLogin != "" ? validCapLogin : (ShopVault.IsValidLoginAccount(prefillLogin) ? prefillLogin : "");
            CapturedPassword = rememberCheck.IsChecked == true
                ? (capPwd != "" ? capPwd : prefillPassword)
                : "";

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
