using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FeigePilot;

public partial class MainWindow : Window
{
    private static readonly Uri Feige = new("https://im.jinritemai.com/pc_seller_v2/main/workspace");
    private static readonly Uri Merchant = new("https://fxg.jinritemai.com/");
    private static readonly string ProfileRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DouDianFeigePilot", "Browser");
    private readonly DispatcherTimer sampleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private sealed record Popup(Window Window, WebView2 View, bool FromLogin);
    private readonly List<Popup> popups = [];
    private Popup? completedLoginPopup;
    private CoreWebView2Environment? environment;
    private WebView2? page;
    private bool returningFromLogin;
    private bool checkingMerchantHome;

    internal int ShopNumber { get; }

    public MainWindow(int shopNumber)
    {
        ShopNumber = shopNumber;
        InitializeComponent();
        Title = $"飞鸽接待 · 店铺 {ShopNumber}";
        OtherShop.Content = $"切到店铺 {3 - ShopNumber}";
        StateChanged += (_, _) => ApplyMemoryPolicy();
        sampleTimer.Tick += async (_, _) =>
        {
            if (WindowState != WindowState.Minimized) SampleResources();
            await CheckMerchantHomeAsync();
        };
        sampleTimer.Start();
        SampleResources();
        Closed += (_, _) =>
        {
            sampleTimer.Stop();
            Release();
        };
    }

    private void OtherShop_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).ShowShop(3 - ShopNumber);

    private async void OpenPage_Click(object sender, RoutedEventArgs e) => await NavigateAsync(Feige);

    private async void ShopLogin_Click(object sender, RoutedEventArgs e)
    {
        completedLoginPopup = null;
        returningFromLogin = true;
        await NavigateAsync(Merchant);
    }

    private async Task NavigateAsync(Uri destination)
    {
        if (page?.CoreWebView2 is { } existing)
        {
            PageState.Text = $"正在打开　{destination.Host}";
            existing.Navigate(destination.AbsoluteUri);
            return;
        }
        OpenPage.IsEnabled = false;
        ShopLogin.IsEnabled = false;
        returningFromLogin = true;
        PageState.Text = "正在打开官方工作台…";
        var view = new WebView2();
        page = view;
        PageHost.Children.Add(view);
        try
        {
            environment ??= await CoreWebView2Environment.CreateAsync(userDataFolder: ProfileRoot);
            if (page != view) return;
            await PrepareAsync(view);
            if (page != view) return;
            ApplyMemoryPolicy();
            view.CoreWebView2.NavigationCompleted += (_, result) =>
            {
                if (page != view) return;
                PageState.Text = result.IsSuccess
                    ? $"网页已载入　{view.Source?.Host}"
                    : $"网页加载失败（{result.WebErrorStatus}），可释放后重试";
                if (result.IsSuccess && IsWorkspace(view.CoreWebView2.Source) &&
                    completedLoginPopup is { } login)
                {
                    completedLoginPopup = null;
                    if (popups.Contains(login))
                    {
                        login.Window.Close();
                        Activate();
                    }
                }
            };
            view.CoreWebView2.ProcessFailed += (_, failure) =>
            {
                if (page == view)
                    PageState.Text = $"浏览器进程异常（{failure.ProcessFailedKind}），可释放后重试";
            };
            ReleasePage.IsEnabled = true;
            OpenPage.Content = "进入飞鸽";
            OpenPage.IsEnabled = true;
            ShopLogin.IsEnabled = true;
            view.Source = destination;
        }
        catch (Exception error)
        {
            if (page != view) return;
            Release();
            PageState.Text = $"无法打开网页（{error.GetType().Name}），请检查 Edge WebView2 运行时";
        }
    }

    private void SaveMemory_Changed(object sender, RoutedEventArgs e) => ApplyMemoryPolicy();

    private void ApplyMemoryPolicy()
    {
        if (page?.CoreWebView2 is not { } main) return;
        var target = SaveMemory.IsChecked == true && WindowState == WindowState.Minimized
            ? CoreWebView2MemoryUsageTargetLevel.Low
            : CoreWebView2MemoryUsageTargetLevel.Normal;
        try
        {
            main.MemoryUsageTargetLevel = target;
            foreach (var popup in popups)
            {
                if (popup.View.CoreWebView2 is { } child)
                    child.MemoryUsageTargetLevel = target;
            }
            MemoryState.Text = main.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Low
                ? "后台低内存" : "标准内存";
        }
        catch (NotImplementedException)
        {
            MemoryState.Text = "当前浏览器不支持后台省内存";
            SaveMemory.IsEnabled = false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            MemoryState.Text = "浏览器内存模式未确认";
        }
    }

    private async Task CheckMerchantHomeAsync()
    {
        var main = page?.CoreWebView2;
        if (!returningFromLogin || checkingMerchantHome || main == null) return;

        checkingMerchantHome = true;
        try
        {
            // The merchant portal can complete sign-in in an owned window, leaving the
            // opener on its public landing page. All candidates belong to this shop.
            foreach (var popup in popups.Where(p => p.FromLogin).Reverse().ToArray())
            {
                if (!popups.Contains(popup)) continue;
                if (await ReturnToWorkspaceAsync(main, popup)) return;
            }
            await ReturnToWorkspaceAsync(main, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or
            System.Runtime.InteropServices.COMException)
        {
            // A document or controller can disappear during the async DOM check.
        }
        finally
        {
            checkingMerchantHome = false;
        }
    }

    private async Task<bool> ReturnToWorkspaceAsync(CoreWebView2 main, Popup? popup)
    {
        if (!returningFromLogin || page?.CoreWebView2 != main) return false;
        var browser = popup == null ? main : popup.View.CoreWebView2;
        if (browser == null) return false;
        var source = browser.Source;
        if (!IsMerchantOrigin(source) && !(popup != null && IsWorkspace(source))) return false;

        // The login flow and the signed-in dashboard can share an origin.
        // Wait for the dashboard's visible customer-service entry, including SPA updates.
        const string hasServiceEntry = """
            (() => {
                const labels = document.querySelectorAll(
                    'a,button,[role="button"],[title],[aria-label],span,div');
                for (const el of labels) {
                    const label = el.getAttribute('aria-label') || el.getAttribute('title');
                    if (label !== '飞鸽客服' && (el.childElementCount > 1 ||
                        el.textContent.length > 24 || el.textContent.trim() !== '飞鸽客服')) continue;
                    if (el.getClientRects().length && getComputedStyle(el).visibility === 'visible') return true;
                }
                return false;
            })()
            """;
        if (IsMerchantOrigin(source) && await browser.ExecuteScriptAsync(hasServiceEntry) != "true")
            return false;
        if (!returningFromLogin || page?.CoreWebView2 != main ||
            (popup != null && !popups.Contains(popup)) || browser.Source != source) return false;

        // Keep the dashboard available until the main view has reached Feige.
        main.Navigate(Feige.AbsoluteUri);
        completedLoginPopup = popup;
        returningFromLogin = false;
        PageState.Text = "登录完成，正在切换到飞鸽工作台…";
        return true;
    }

    private static bool IsWorkspace(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.Host == Feige.Host &&
        uri.AbsolutePath.TrimEnd('/') == Feige.AbsolutePath;

    private static bool IsMerchantOrigin(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.Host.Equals("fxg.jinritemai.com", StringComparison.OrdinalIgnoreCase);

    private async Task PrepareAsync(WebView2 view)
    {
        var env = environment!;
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = ShopNumber == 1 ? "shop-pilot-01" : "shop-pilot-02";
        await view.EnsureCoreWebView2Async(env, options);
        view.CoreWebView2.NewWindowRequested += OpenPopup;
    }

    private async void OpenPopup(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        args.Handled = true;
        var opener = (CoreWebView2)sender!;
        var parent = popups.FirstOrDefault(p => p.View.CoreWebView2 == opener);
        var fromLogin = returningFromLogin && (IsMerchantOrigin(opener.Source) || parent?.FromLogin == true);
        var popup = new Window { Owner = this, Title = $"飞鸽网页 · 店铺 {ShopNumber}", Width = 900, Height = 680 };
        var view = new WebView2();
        popup.Content = view;
        var entry = new Popup(popup, view, fromLogin);
        popups.Add(entry);
        popup.Closed += (_, _) =>
        {
            popups.Remove(entry);
            if (completedLoginPopup == entry) completedLoginPopup = null;
            view.Dispose();
        };
        try
        {
            popup.Show();
            await PrepareAsync(view);
            if (!popup.IsVisible) return;
            ApplyMemoryPolicy();
            view.CoreWebView2.WindowCloseRequested += (_, _) => popup.Close();
            args.NewWindow = view.CoreWebView2;
        }
        catch (Exception)
        {
            if (popup.IsVisible) popup.Close();
            if (page != null) PageState.Text = "子窗口无法打开，请在飞鸽页面重试";
        }
    }

    private void ReleasePage_Click(object sender, RoutedEventArgs e) => Release();

    private void Release()
    {
        foreach (var popup in popups.ToArray()) popup.Window.Close();
        var old = page;
        page = null;
        MemoryState.Text = "";
        PageHost.Children.Clear();
        old?.Dispose();
        ReleasePage.IsEnabled = false;
        OpenPage.Content = "打开飞鸽";
        OpenPage.IsEnabled = true;
        ShopLogin.IsEnabled = true;
        PageState.Text = "网页已释放，登录资料保留在本机，本程序已停止网页接待";
        SampleResources();
    }

    private void SampleResources()
    {
        try
        {
            using var desktop = Process.GetCurrentProcess();
            var total = desktop.PrivateMemorySize64;
            var count = 0;
            if (environment != null)
            {
                foreach (var info in environment.GetProcessInfos())
                {
                    try
                    {
                        using var process = Process.GetProcessById(info.ProcessId);
                        total += process.PrivateMemorySize64;
                        count++;
                    }
                    catch (ArgumentException) { /* Process exited after enumeration. */ }
                    catch (InvalidOperationException) { }
                }
            }
            ResourceState.Text = $"当前工作台进程及其共享浏览器共 {total / 1048576.0:N0} MiB 专用提交内存　·　浏览器进程 {count} 个";
        }
        catch (Exception)
        {
            ResourceState.Text = "正在等待浏览器资源采样";
        }
    }
}
