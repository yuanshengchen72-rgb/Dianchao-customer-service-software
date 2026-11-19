using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FeigeWorkbench;

public sealed class ConvItem : INotifyPropertyChanged
{
    public required string ShopId { get; init; }
    public required string ShopName { get; init; }
    public required string Conversation { get; init; }
    private string nickname = "", lastText = "";
    private DateTimeOffset lastAt;
    private int unread;
    public string Nickname { get => nickname; set { nickname = value; Changed(nameof(Nickname)); } }
    public string LastText { get => lastText; set { lastText = value; Changed(nameof(LastText)); } }
    public DateTimeOffset LastAt { get => lastAt; set { lastAt = value; Changed(nameof(LastAt)); Changed(nameof(LastAtText)); } }
    public int Unread { get => unread; set { unread = value; Changed(nameof(Unread)); Changed(nameof(UnreadVisibility)); } }
    public string LastAtText => LastAt.Date == DateTimeOffset.Now.Date ? LastAt.ToString("HH:mm:ss") : LastAt.ToString("MM-dd HH:mm");
    public Visibility UnreadVisibility => Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private int maxPages = 8;
    private static readonly int[] PageChoices = [4, 8, 12, 16, 20, 30];
    private static readonly Uri Workspace = new("https://im.jinritemai.com/pc_seller_v2/main/workspace");
    private static readonly string DataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DouDianFeigePilot");

    private readonly ShopVault vault = new();
    private readonly ObservableCollection<ConvItem> convs = [];
    private readonly ICollectionView convView;
    private readonly List<ShopListener> listeners = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<string, (TabItem Tab, WebView2 View, string Name)> pages = [];
    private readonly LinkedList<string> recent = new();
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string logPath = Path.Combine(DataRoot, "workbench.log");
    private readonly object logLock = new();
    private CoreWebView2Environment? environment;
    private List<ShopRecord> shops = [];
    private CommonConfig? common;
    private AccountRelogin? relogin;
    private readonly string convPath = Path.Combine(DataRoot, "conversations.json");
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool convDirty;
    private bool loggingIn;

    private sealed record ConvDto(string ShopId, string ShopName, string Conversation, string Nickname, string LastText,
        DateTimeOffset LastAt, int Unread);

    public MainWindow()
    {
        InitializeComponent();
        ConvList.ItemsSource = convs;
        convView = CollectionViewSource.GetDefaultView(convs);
        convView.Filter = o => o is ConvItem c && MatchesFilter(c);
        Loaded += (_, _) => Start();
        Closing += (_, _) => { SaveConversations(); stop.Cancel(); };
        statusTimer.Tick += (_, _) => UpdateStatus();
        saveTimer.Tick += (_, _) => { if (convDirty) SaveConversations(); };
    }

    private string SettingsPath => Path.Combine(DataRoot, "workbench-settings.json");
    private sealed record Settings(int MaxPages);

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { MaxPages: > 0 } s)
                maxPages = s.MaxPages;
        }
        catch (Exception ex) { Log($"读取设置失败：{ex.Message}"); }
        PageLimit.ItemsSource = PageChoices.Contains(maxPages) ? PageChoices : PageChoices.Append(maxPages).Order().ToArray();
        PageLimit.SelectedItem = maxPages;
    }

    private void PageLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PageLimit.SelectedItem is not int n || n == maxPages) return;
        maxPages = n;
        try { File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(n))); } catch (IOException) { }
        while (pages.Count > maxPages && recent.Last is { } oldest) ClosePage(oldest.Value);
        UpdateStatus();
    }

    private void MarkDirty() => convDirty = true;

    private void LoadConversations()
    {
        try
        {
            if (!File.Exists(convPath)) return;
            var list = JsonSerializer.Deserialize<List<ConvDto>>(File.ReadAllText(convPath)) ?? [];
            foreach (var d in list.OrderByDescending(d => d.LastAt))
                convs.Add(new ConvItem { ShopId = d.ShopId, ShopName = d.ShopName, Conversation = d.Conversation,
                    Nickname = d.Nickname, LastText = d.LastText, LastAt = d.LastAt, Unread = d.Unread });
        }
        catch (Exception ex) { Log($"读取消息列表失败：{ex.Message}"); }
        UpdateTitle();
    }

    private void SaveConversations()
    {
        convDirty = false;
        try
        {
            // 只保留最近 2000 个会话
            var list = convs.Take(2000).Select(c => new ConvDto(c.ShopId, c.ShopName, c.Conversation, c.Nickname, c.LastText, c.LastAt, c.Unread)).ToList();
            var tmp = convPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, new JsonSerializerOptions
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, convPath, overwrite: true);
        }
        catch (Exception ex) { Log($"保存消息列表失败：{ex.Message}"); convDirty = true; }
    }

    private void UpdateTitle() =>
        Title = convs.Sum(c => c.Unread) is var n and > 0 ? $"（{n}）飞鸽多店工作台" : "飞鸽多店工作台";

    private void Log(string text)
    {
        lock (logLock)
        {
            try { File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n"); } catch (IOException) { }
        }
    }

    private void Start()
    {
        LoadSettings();
        LoadConversations();
        saveTimer.Start();
        try
        {
            common = JsonSerializer.Deserialize<CommonConfig>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "common.json")),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        catch (Exception ex)
        {
            OnlineState.Text = $"读取 common.json 失败：{ex.Message}";
            LoginButton.IsEnabled = false;
            return;
        }
        relogin = new AccountRelogin(vault, common.UserAgent, Log);
        statusTimer.Start();
        _ = WarmUpAsync();
        StartNewListeners();
        Log($"工作台启动，监听 {listeners.Count} 家店铺");
    }

    /// <summary>启动时先建好浏览器环境，第一次打开店铺不用再等。</summary>
    private async Task WarmUpAsync()
    {
        try
        {
            var watch = Stopwatch.StartNew();
            environment ??= await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(DataRoot, "Workbench"));
            // 浏览器主进程要等第一个控件创建才启动（约 5 秒）。先建一个隐藏的空白控件，让它常驻，
            // 之后打开店铺只需创建该店控件和加载页面。
            var warm = new WebView2 { Width = 1, Height = 1, Visibility = Visibility.Hidden, IsHitTestVisible = false };
            WarmHost.Children.Add(warm);
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "warmup";
            await warm.EnsureCoreWebView2Async(environment, options);
            Log($"浏览器预热完成，用时 {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception ex) { Log($"预热浏览器失败：{ex.Message}"); }
    }

    /// <summary>为账号库里已登录、尚未监听的店铺启动长连接，并刷新店铺下拉。</summary>
    private void StartNewListeners()
    {
        shops = vault.Load().Shops.Where(s => s.Status == "已登录").OrderBy(s => s.ShopName).ToList();
        ShopPicker.ItemsSource = shops;
        var running = listeners.Select(l => l.ShopId).ToHashSet();
        foreach (var shop in shops.Where(s => !running.Contains(s.ShopId)))
        {
            var jar = vault.LoadShop(shop.ShopId);
            if (jar == null) { Log($"[{shop.ShopName}] 缺少登录资料"); continue; }
            var rec = shop;
            var listener = new ShopListener(shop.ShopId, jar, () => relogin!.ReloginAsync(rec, stop.Token), common!, Log,
                e => { if (e is ChatMessageEvent { Sender: SenderKind.Buyer } m) Dispatcher.BeginInvoke(() => OnBuyerMessage(m)); }) { SetOnline = true };
            listeners.Add(listener);
            _ = Task.Run(() => listener.RunAsync(stop.Token));
        }
        UpdateStatus();
        if (listeners.Count == 0) OnlineState.Text = "还没有店铺。点右上角「登录子账号」，登录后自动登录并上线名下全部店铺。";
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (loggingIn || common == null) return;
        try
        {
            environment ??= await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(DataRoot, "Workbench"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法启动浏览器组件（需要 Microsoft Edge WebView2 运行时）：{ex.Message}", "登录子账号");
            return;
        }
        var dialog = new LoginWindow(environment, common.UserAgent) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Account == null) return;

        loggingIn = true;
        LoginButton.IsEnabled = false;
        LoginButton.Content = "正在登录店铺…";
        var progress = 0;
        var total = dialog.Probe?.Shops.Count(s => s.CanLogin) ?? 0;
        PageState.Text = $"子账号已登录，正在登录名下 {total} 家店铺…";
        try
        {
            var account = dialog.Account;
            var result = await Task.Run(() => BatchLogin.RunAsync(vault, account, common.UserAgent, "", _ => true, 20,
                line =>
                {
                    Log(line);
                    if (line.StartsWith("  ")) Dispatcher.BeginInvoke(() => PageState.Text = $"正在登录店铺 {Interlocked.Increment(ref progress)}/{total} …");
                }, stop.Token));
            var failed = result.Shops.Where(s => s.Status != "已登录").ToList();
            PageState.Text = $"登录完成：{result.Succeeded}/{result.Attempted} 家成功，用时 {result.Elapsed.TotalSeconds:N1} 秒，已上线并开始接收消息" +
                (failed.Count == 0 ? "。" : $"；失败 {failed.Count} 家：{string.Join("、", failed.Take(3).Select(s => s.ShopName))}（可再点「登录子账号」重试）");
            StartNewListeners();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"批量登录失败：{ex}");
            PageState.Text = $"批量登录失败：{ex.Message}";
        }
        finally
        {
            loggingIn = false;
            LoginButton.IsEnabled = true;
            LoginButton.Content = "登录子账号";
        }
    }

    private void ClearRead_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in convs.Where(c => c.Unread == 0).ToList()) convs.Remove(c);
        MarkDirty();
    }

    private void UpdateStatus()
    {
        if (Tabs.SelectedItem is TabItem { Tag: string cur } && pageLoading.ContainsKey(cur)) ShowPage(cur);
        var online = listeners.Count(l => l.Connected);
        var offline = listeners.Where(l => !l.Connected && l.LastError != "").ToList();
        OnlineState.Text = $"在线 {online}/{listeners.Count} 家店铺" +
            (offline.Count == 0 ? "" : $"　·　离线 {offline.Count} 家：" + string.Join("、", offline.Take(3).Select(l => l.ShopName == "" ? l.ShopId : l.ShopName)) +
                (offline.Any(l => l.LoginExpired) ? "（登录失效，正在用子账号重登）" : ""));
        try
        {
            using var proc = Process.GetCurrentProcess();
            var total = proc.PrivateMemorySize64;
            var count = 0;
            if (environment != null)
            {
                foreach (var info in environment.GetProcessInfos())
                {
                    try { using var p = Process.GetProcessById(info.ProcessId); total += p.PrivateMemorySize64; count++; }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
            }
            ResourceState.Text = $"已打开页面 {pages.Count}/{maxPages} 家　·　工作台及浏览器共 {total / 1048576.0:N0} MiB（浏览器进程 {count} 个）";
        }
        catch (Exception) { }
    }

    private bool MatchesFilter(ConvItem c)
    {
        if (OnlyUnread?.IsChecked == true && c.Unread == 0) return false;
        var q = FilterBox?.Text?.Trim() ?? "";
        return q == "" || c.ShopName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               c.Nickname.Contains(q, StringComparison.OrdinalIgnoreCase) || c.LastText.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => convView?.Refresh();

    private void OnBuyerMessage(ChatMessageEvent m)
    {
        var item = convs.FirstOrDefault(c => c.ShopId == m.ShopId && c.Conversation == m.Conversation);
        if (item == null)
        {
            item = new ConvItem { ShopId = m.ShopId, ShopName = (shops.FirstOrDefault(x => x.ShopId == m.ShopId)?.ShopName ?? m.ShopId), Conversation = m.Conversation };
            convs.Insert(0, item);
        }
        else
        {
            var idx = convs.IndexOf(item);
            if (idx > 0) convs.Move(idx, 0);
        }
        item.Nickname = m.Nickname;
        item.LastText = m.Preview;
        item.LastAt = m.At;
        var viewing = IsActive && Tabs.SelectedItem is TabItem { Tag: string sid } && sid == m.ShopId;
        if (!viewing) item.Unread++;
        Preload(m.ShopId, (shops.FirstOrDefault(x => x.ShopId == m.ShopId)?.ShopName ?? m.ShopId));
        convView.Refresh();
        Log($"新咨询 {(shops.FirstOrDefault(x => x.ShopId == m.ShopId)?.ShopName ?? m.ShopId)}（{m.ShopId}）会话 {m.Conversation} {m.Nickname}：{m.Preview}");
        System.Media.SystemSounds.Asterisk.Play();
        if (!IsActive) Flash();
        UpdateTitle();
        MarkDirty();
    }

    private void ConvList_Open(object sender, MouseButtonEventArgs e) => _ = OpenSelectedAsync();

    private void ConvList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = OpenSelectedAsync();
    }

    private void ConvList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 单击先在后台预载该店页面，双击时更快
        if (ConvList.SelectedItem is ConvItem c) Preload(c.ShopId, c.ShopName);
    }

    /// <summary>确保该店页面已打开并加载完成（不切换当前显示的页面）。</summary>
    private async Task<CoreWebView2> EnsurePageReadyAsync(string shopId, string shopName)
    {
        if (!pages.ContainsKey(shopId)) await OpenShopAsync(shopId, shopName, activate: false);
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < deadline)
        {
            if (!pages.TryGetValue(shopId, out var page)) throw new InvalidOperationException("页面已关闭");
            if (!pageLoading.ContainsKey(shopId) && page.View.CoreWebView2 != null) return page.View.CoreWebView2;
            await Task.Delay(300);
        }
        throw new TimeoutException("页面加载超时");
    }

    private async Task OpenSelectedAsync()
    {
        if (ConvList.SelectedItem is not ConvItem c) return;
        c.Unread = 0;
        convView.Refresh();
        UpdateTitle();
        MarkDirty();
        try { Clipboard.SetText(c.Nickname); } catch (COMException) { }
        await OpenShopAsync(c.ShopId, c.ShopName);
        try
        {
            var core = await EnsurePageReadyAsync(c.ShopId, c.ShopName);
            PageState.Text = $"{c.ShopName}：正在打开买家「{c.Nickname}」的会话…";
            var r = await FeigeWorkbench.Pages.PageActions.OpenConversationAsync(core, c.Nickname);
            if (chatTarget(c))
                PageState.Text = r.Ok
                    ? $"{c.ShopName}：已打开买家「{c.Nickname}」的会话，可直接回复"
                    : $"{c.ShopName}：{r.Message}。昵称已复制，可在飞鸽里按 Ctrl+F 粘贴搜索";
        }
        catch (Exception ex)
        {
            PageState.Text = $"{c.ShopName}：自动打开会话失败（{ex.Message}），昵称已复制，可按 Ctrl+F 粘贴搜索";
        }

        // 用户在等待期间又点了别的消息，就不再覆盖提示
        bool chatTarget(ConvItem item) => ConvList.SelectedItem == item;
    }

    private void OpenPicked_Click(object sender, RoutedEventArgs e)
    {
        var shop = ShopPicker.SelectedItem as ShopRecord ??
                   shops.FirstOrDefault(s => s.ShopName.Contains(ShopPicker.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (shop != null) _ = OpenShopAsync(shop.ShopId, shop.ShopName);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || Tabs.SelectedItem is not TabItem { Tag: string sid }) return;
        ShowPage(sid);
        Touch(sid);
        foreach (var c in convs.Where(c => c.ShopId == sid && c.Unread > 0)) c.Unread = 0;
        convView.Refresh();
        UpdateTitle();
        MarkDirty();
    }

    /// <summary>页面叠放在 PageHost 里：选中的显示，其余隐藏（隐藏的仍保持加载和运行）。</summary>
    private void ShowPage(string shopId)
    {
        foreach (var (sid, page) in pages)
            page.View.Visibility = sid == shopId ? Visibility.Visible : Visibility.Hidden;
        if (pages.TryGetValue(shopId, out var p) && pageLoading.TryGetValue(shopId, out var started))
            PageState.Text = $"{p.Name}：正在加载飞鸽页面…（{(DateTime.UtcNow - started).TotalSeconds:N0} 秒）";
    }

    private void Touch(string shopId)
    {
        recent.Remove(shopId);
        recent.AddFirst(shopId);
    }

    private readonly Dictionary<string, DateTime> pageLoading = [];

    /// <summary>新消息到达时在后台预先打开该店页面（只占用空闲名额，不挤掉已开页面，不切换当前页）。</summary>
    private void Preload(string shopId, string shopName)
    {
        if (pages.ContainsKey(shopId) || pages.Count >= maxPages) return;
        _ = OpenShopAsync(shopId, shopName, activate: false);
    }

    private async Task OpenShopAsync(string shopId, string shopName, bool activate = true)
    {
        if (pages.TryGetValue(shopId, out var existing))
        {
            if (activate)
            {
                Tabs.SelectedItem = existing.Tab;
                ShowPage(shopId);
                Touch(shopId);
                if (!pageLoading.ContainsKey(shopId)) PageState.Text = $"{shopName}：飞鸽已打开";
            }
            return;
        }
        while (pages.Count >= maxPages && recent.Last is { } oldest) ClosePage(oldest.Value);

        var jar = vault.LoadShop(shopId);
        if (jar == null) { PageState.Text = $"{shopName}：账号库里没有登录资料"; return; }

        var watch = Stopwatch.StartNew();
        pageLoading[shopId] = DateTime.UtcNow;
        var view = new WebView2 { Visibility = activate ? Visibility.Visible : Visibility.Hidden };
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock { Text = shopName, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var close = new Button { Content = "×", Padding = new Thickness(6, 0, 6, 0), MinHeight = 0, Margin = new Thickness(8, 0, 0, 0), BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent };
        close.Click += (_, _) => ClosePage(shopId);
        header.Children.Add(close);
        var tab = new TabItem { Header = header, Tag = shopId };
        pages[shopId] = (tab, view, shopName);
        PageHost.Children.Add(view);
        Tabs.Items.Add(tab);
        PagesPanel.Visibility = Visibility.Visible;
        if (activate)
        {
            Tabs.SelectedItem = tab;
            ShowPage(shopId);
        }
        else if (Tabs.SelectedItem == null) Tabs.SelectedItem = tab;
        Touch(shopId);
        if (!activate) recent.Remove(shopId); // 预加载的页面排在最后，先被淘汰
        if (!activate) recent.AddLast(shopId);

        try
        {
            environment ??= await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(DataRoot, "Workbench"));
            var tEnv = watch.ElapsedMilliseconds;
            await PrepareAsync(view, shopId);
            if (!pages.ContainsKey(shopId)) return;
            var tCtl = watch.ElapsedMilliseconds;
            await InjectCookiesAsync(view.CoreWebView2, jar);
            var tCk = watch.ElapsedMilliseconds;
            view.CoreWebView2.NavigationCompleted += (_, r) =>
            {
                if (!pageLoading.Remove(shopId)) return;
                Log($"打开 {shopName}{(activate ? "" : "（预加载）")}：环境 {tEnv} ms，控件 {tCtl - tEnv} ms，Cookie {tCk - tCtl} ms，页面 {watch.ElapsedMilliseconds - tCk} ms，合计 {watch.ElapsedMilliseconds} ms");
                if (Tabs.SelectedItem == tab)
                    PageState.Text = r.IsSuccess ? $"{shopName}：飞鸽已打开（{watch.Elapsed.TotalSeconds:N1} 秒）" : $"{shopName}：页面加载失败（{r.WebErrorStatus}）";
            };
            view.Source = Workspace;
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Log($"打开 {shopName} 失败：{ex}");
            PageState.Text = $"打开 {shopName} 失败：{ex.Message}";
            ClosePage(shopId);
        }
    }

    private async Task PrepareAsync(WebView2 view, string shopId)
    {
        var options = environment!.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "shop-" + shopId;
        await view.EnsureCoreWebView2Async(environment, options);
        view.CoreWebView2.NewWindowRequested += (s, a) => OpenPopup((CoreWebView2)s!, a, shopId);
    }

    private static async Task InjectCookiesAsync(CoreWebView2 core, CookieContainer jar)
    {
        var manager = core.CookieManager;
        // 这个 profile 只属于这一家店：清掉旧 Cookie，换成账号库里的最新登录资料
        manager.DeleteAllCookies();
        await Task.Yield();
        foreach (Cookie c in jar.GetAllCookies())
        {
            if (c.Expired) continue;
            // .NET 会把 Set-Cookie 的 Domain=.jinritemai.com 记成 "jinritemai.com"（去掉点）。
            // WebView2 里不带点的域名是“仅本主机”，im./pigeon. 子域就收不到 sessionid，页面会提示登录过期。
            // 主域（只有两段）的 Cookie 一定是全站共享的，补回前导点。
            var domain = c.Domain;
            if (!domain.StartsWith('.') && domain.Count(ch => ch == '.') == 1) domain = "." + domain;
            var cookie = manager.CreateCookie(c.Name, c.Value, domain, string.IsNullOrEmpty(c.Path) ? "/" : c.Path);
            cookie.IsSecure = c.Secure;
            cookie.IsHttpOnly = c.HttpOnly;
            if (c.Expires != DateTime.MinValue) cookie.Expires = c.Expires;
            manager.AddOrUpdateCookie(cookie);
        }
    }

    private async void OpenPopup(CoreWebView2 opener, CoreWebView2NewWindowRequestedEventArgs args, string shopId)
    {
        using var deferral = args.GetDeferral();
        args.Handled = true;
        var view = new WebView2();
        var window = new Window { Owner = this, Title = "飞鸽", Width = 1000, Height = 720, Content = view };
        window.Closed += (_, _) => view.Dispose();
        try
        {
            window.Show();
            await PrepareAsync(view, shopId);
            view.CoreWebView2.WindowCloseRequested += (_, _) => window.Close();
            args.NewWindow = view.CoreWebView2;
        }
        catch (Exception ex)
        {
            Log($"弹窗打开失败：{ex.Message}");
            if (window.IsVisible) window.Close();
        }
    }

    private void ClosePage(string shopId)
    {
        if (!pages.Remove(shopId, out var page)) return;
        recent.Remove(shopId);
        pageLoading.Remove(shopId);
        Tabs.Items.Remove(page.Tab);
        PageHost.Children.Remove(page.View);
        page.View.Dispose();
        if (pages.Count == 0) PagesPanel.Visibility = Visibility.Collapsed;
        else if (Tabs.SelectedItem is TabItem { Tag: string sid }) ShowPage(sid);
        UpdateStatus();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Hwnd; public uint Flags; public uint Count; public uint Timeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    private void Flash()
    {
        var info = new FlashInfo { Hwnd = new WindowInteropHelper(this).Handle, Flags = 3 | 12, Count = 0, Timeout = 0 };
        info.Size = (uint)Marshal.SizeOf(info);
        FlashWindowEx(ref info);
    }
}
