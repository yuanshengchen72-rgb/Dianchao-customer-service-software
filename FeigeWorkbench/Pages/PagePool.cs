using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FeigeCore.Pages;
using FeigeCore.Security;
using FeigeCore.Vault;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FeigeWorkbench.Pages;

/// <summary>
/// 官方飞鸽页面池：所有页面叠放在同一个容器里，只显示当前店铺，其余隐藏但继续运行。
/// 每店一个 WebView2 profile（shop-店铺ID），打开前注入账号库最新 Cookie；
/// 启动时预热一个隐藏控件让浏览器主进程常驻；超过上限按 <see cref="PagePolicy"/> 淘汰。
/// 只能在界面线程调用。
/// </summary>
internal sealed class PagePool
{
    public static readonly Uri Workspace = new("https://im.jinritemai.com/pc_seller_v2/main/workspace");

    private sealed class Page
    {
        public required string ShopId;
        public required string Name;
        public required WebView2 View;
        public TaskCompletionSource<CoreWebView2> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Stopwatch Watch = Stopwatch.StartNew();
        public bool Reinjected;
    }

    private readonly Grid host;
    private readonly Grid warmHost;
    private readonly Func<string, CookieContainer?> loadCookies;
    private readonly Func<string, SavedAccountCredential?>? loadCredential;
    private readonly string userDataFolder;
    private readonly Action<string> log;
    private readonly PagePolicy policy;
    private readonly Dictionary<string, Page> pages = [];
    private Task<CoreWebView2Environment>? environment;
    private string? current;

    /// <summary>店铺 ID、状态文字（加载中 / 已打开 x 秒 / 登录失效 …）。</summary>
    public event Action<string, string>? PageStatus;
    /// <summary>在浏览器控件焦点内按下 Alt+← 时触发「退回上一个聊天」。</summary>
    public event Action? BackRequested;

    public PagePool(Grid host, Grid warmHost, Func<string, CookieContainer?> loadCookies, string userDataFolder, int limit, Action<string> log,
        Func<string, SavedAccountCredential?>? loadCredential = null)
    {
        this.host = host;
        this.warmHost = warmHost;
        this.loadCookies = loadCookies;
        this.loadCredential = loadCredential;
        this.userDataFolder = userDataFolder;
        this.log = log;
        policy = new PagePolicy(limit);
    }

    public int Limit
    {
        get => policy.Limit;
        set { foreach (var s in policy.SetLimit(value)) Close(s); }
    }

    public int Count => pages.Count;
    public string? Current => current;
    public bool IsLoaded(string shopId) => pages.TryGetValue(shopId, out var p) && p.Ready.Task.IsCompletedSuccessfully;
    public bool IsOpen(string shopId) => pages.ContainsKey(shopId);

    // 后台缓存的飞鸽页面处于 Hidden 状态时，禁止 Chromium 60 秒定时器节流、窗口遮挡与渲染进程降级，确保页面内飞鸽长连接实时收发不卡顿
    private const string KeepAliveBrowserArgs =
        "--disable-background-timer-throttling " +
        "--disable-backgrounding-occluded-windows " +
        "--disable-renderer-backgrounding " +
        "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling";

    public Task<CoreWebView2Environment> Environment()
    {
        if (environment != null) return environment;
        // 调试端口只在开发时由环境变量开启，安装版不带
        var port = System.Environment.GetEnvironmentVariable("FEIGE_DEV_DEBUG_PORT");
        var args = port is { Length: > 0 }
            ? $"{KeepAliveBrowserArgs} --remote-debugging-port={port} --remote-allow-origins=http://127.0.0.1:{port}"
            : KeepAliveBrowserArgs;
        var options = new CoreWebView2EnvironmentOptions(args);
        return environment = CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
    }

    public IEnumerable<int> BrowserProcessIds()
    {
        if (environment is not { IsCompletedSuccessfully: true }) return [];
        try { return environment.Result.GetProcessInfos().Select(p => p.ProcessId).ToList(); }
        catch (Exception) { return []; }
    }

    /// <summary>建一个隐藏的空白控件，让浏览器主进程先启动（约 5 秒，之后打开店铺不用再等）。</summary>
    public async Task WarmUpAsync()
    {
        try
        {
            var watch = Stopwatch.StartNew();
            var env = await Environment();
            var warm = new WebView2 { Width = 1, Height = 1, Visibility = Visibility.Hidden, IsHitTestVisible = false };
            warmHost.Children.Add(warm);
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "warmup";
            await warm.EnsureCoreWebView2Async(env, options);
            log($"浏览器预热完成，用时 {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception ex) { log($"预热浏览器失败：{ex.Message}"); }
    }

    /// <summary>显示该店页面（没开就打开），等待加载完成后返回。</summary>
    public async Task<CoreWebView2> ShowAsync(string shopId, string name)
    {
        foreach (var s in policy.Touch(shopId, preload: false)) Close(s);
        if (!pages.TryGetValue(shopId, out var page)) page = Open(shopId, name);
        else if (!string.IsNullOrWhiteSpace(name)) page.Name = name.Trim();
        current = shopId;
        foreach (var p in pages.Values) p.View.Visibility = p.ShopId == shopId ? Visibility.Visible : Visibility.Hidden;
        if (!page.Ready.Task.IsCompleted) PageStatus?.Invoke(shopId, $"{name} · 加载中…");
        return await page.Ready.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }

    /// <summary>自动回复用：确保该店页面已打开（没开就在后台隐藏打开），不切换正在看的页面，也不挤掉它。</summary>
    public async Task<CoreWebView2> EnsureAsync(string shopId, string name)
    {
        var evicted = policy.Touch(shopId, preload: false).ToList();
        if (current != null && current != shopId) evicted.AddRange(policy.Touch(current, preload: false));
        foreach (var s in evicted.Distinct().Where(s => s != shopId && s != current)) Close(s);
        if (!pages.TryGetValue(shopId, out var page))
        {
            page = Open(shopId, name);
            page.View.Visibility = Visibility.Hidden;
        }
        return await page.Ready.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }

    /// <summary>后台预载：只占空闲名额，且同一时刻最多串行预热 1 个后台页面，防止多店同秒来消息扎堆初始化抢占界面与 CPU。</summary>
    public void Preload(string shopId, string name)
    {
        if (pages.ContainsKey(shopId)) return;
        if (pages.Values.Any(p => !p.Ready.Task.IsCompleted)) return;
        if (policy.TryPreload(shopId) == null) return;
        Open(shopId, name).View.Visibility = Visibility.Hidden;
    }

    private Page Open(string shopId, string name)
    {
        var view = new WebView2();
        view.KeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.Left || e.Key == Key.Left))
            {
                e.Handled = true;
                BackRequested?.Invoke();
            }
        };
        var page = new Page { ShopId = shopId, Name = name, View = view };
        pages[shopId] = page;
        host.Children.Add(page.View);
        _ = InitializeAsync(page);
        return page;
    }

    private async Task InitializeAsync(Page page)
    {
        try
        {
            var jar = loadCookies(page.ShopId) ?? throw new InvalidOperationException("账号库里没有这家店的登录资料");
            var env = await Environment();
            var tEnv = page.Watch.ElapsedMilliseconds;
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "shop-" + page.ShopId;
            await page.View.EnsureCoreWebView2Async(env, options);
            if (!pages.TryGetValue(page.ShopId, out var currentPage) || !ReferenceEquals(currentPage, page)) return;
            var tCtl = page.Watch.ElapsedMilliseconds;
            var core = page.View.CoreWebView2;
            CookieInjector.Inject(core.CookieManager, jar);
            core.NewWindowRequested += (_, a) => OpenPopup(page.ShopId, a);
            core.NavigationCompleted += async (_, r) =>
            {
                if (!r.IsSuccess)
                {
                    PageStatus?.Invoke(page.ShopId, $"{page.Name}：页面加载失败（{r.WebErrorStatus}）");
                    return;
                }
                if (await LoginExpiredAsync(core) && !page.Reinjected)
                {
                    page.Reinjected = true;
                    log($"{page.Name} 页面提示登录过期，重新注入登录资料后刷新");
                    if (loadCookies(page.ShopId) is { } fresh) CookieInjector.Inject(core.CookieManager, fresh);
                    core.Reload();
                    return;
                }
                if (page.Reinjected && await LoginExpiredAsync(core))
                {
                    PageStatus?.Invoke(page.ShopId, $"{page.Name}：登录失效，请重新登录该店");
                    page.Ready.TrySetException(new InvalidOperationException("登录失效"));
                    return;
                }
                if ((core.Source ?? "").Contains("/login", StringComparison.OrdinalIgnoreCase) &&
                    loadCredential?.Invoke(page.ShopId) is { } cred &&
                    !string.IsNullOrWhiteSpace(cred.LoginId))
                {
                    try
                    {
                        var call = PageScript.BuildCallArgs(SecretVault.Get("js_login_autofill"), cred.LoginId, cred.Password, false);
                        var args = JsonSerializer.Serialize(new { expression = call, awaitPromise = true, returnByValue = true, userGesture = true });
                        await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
                        PageStatus?.Invoke(page.ShopId, $"{page.Name}：已自动填入账号密码，请点击页面「登录」按钮");
                    }
                    catch (Exception) { }
                    return;
                }
                if (page.Ready.TrySetResult(core))
                {
                    log($"打开 {page.Name}：环境 {tEnv} ms，控件 {tCtl - tEnv} ms，合计 {page.Watch.ElapsedMilliseconds} ms");
                    PageStatus?.Invoke(page.ShopId, page.Name);
                }
            };
            page.View.Source = Workspace;
        }
        catch (Exception ex)
        {
            log($"打开 {page.Name} 失败：{ex.Message}");
            PageStatus?.Invoke(page.ShopId, $"{page.Name}：打开失败（{ex.Message}）");
            page.Ready.TrySetException(ex);
            if (pages.TryGetValue(page.ShopId, out var currentPage) && ReferenceEquals(currentPage, page))
                Close(page.ShopId);
        }
    }

    private static async Task<bool> LoginExpiredAsync(CoreWebView2 core)
    {
        try
        {
            await Task.Delay(1500);
            var r = await core.ExecuteScriptAsync("document.body && document.body.innerText.includes('登录已过期')");
            return r == "true";
        }
        catch (Exception) { return false; }
    }

    private async void OpenPopup(string shopId, CoreWebView2NewWindowRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        args.Handled = true;
        var view = new WebView2();
        var window = new Window { Owner = Application.Current.MainWindow, Title = "飞鸽", Width = 1100, Height = 760, Content = view };
        window.Closed += (_, _) => view.Dispose();
        try
        {
            window.Show();
            var env = await Environment();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "shop-" + shopId;
            await view.EnsureCoreWebView2Async(env, options);
            view.CoreWebView2.WindowCloseRequested += (_, _) => window.Close();
            args.NewWindow = view.CoreWebView2;
        }
        catch (Exception ex)
        {
            log($"弹窗打开失败：{ex.Message}");
            if (window.IsVisible) window.Close();
        }
    }

    /// <summary>在该店的登录状态里打开一个新窗口（后台快捷入口用）。</summary>
    public async Task OpenWindowAsync(string shopId, string title, string url)
    {
        var view = new WebView2();
        var window = new Window { Owner = Application.Current.MainWindow, Title = title, Width = 1280, Height = 860, Content = view };
        window.Closed += (_, _) => view.Dispose();
        window.Show();
        try
        {
            var env = await Environment();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "shop-" + shopId;
            await view.EnsureCoreWebView2Async(env, options);
            if (!IsOpen(shopId) && loadCookies(shopId) is { } jar) CookieInjector.Inject(view.CoreWebView2.CookieManager, jar);
            view.CoreWebView2.NewWindowRequested += (_, a) => { a.Handled = true; view.CoreWebView2.Navigate(a.Uri); };
            view.Source = new Uri(url);
        }
        catch (Exception ex)
        {
            log($"打开 {title} 失败：{ex.Message}");
            window.Close();
        }
    }

    public void Close(string shopId)
    {
        policy.Remove(shopId);
        if (!pages.Remove(shopId, out var page)) return;
        page.Ready.TrySetCanceled();
        host.Children.Remove(page.View);
        page.View.Dispose();
        if (current == shopId) current = null;
    }

    public void ReloadCurrent()
    {
        if (current != null && pages.TryGetValue(current, out var page) && page.View.CoreWebView2 != null)
            page.View.CoreWebView2.Reload();
    }

    /// <summary>店铺名称变更后同步更新已打开页面缓存的标题名。</summary>
    public void UpdateShopName(string shopId, string newName)
    {
        if (!string.IsNullOrWhiteSpace(newName) && pages.TryGetValue(shopId, out var page))
            page.Name = newName.Trim();
    }
}
