using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FeigeCore.Inbox;
using FeigeCore.Licensing;
using FeigeCore.Phrases;
using FeigeCore.Store;
using FeigeCore.Updates;
using FeigeWorkbench.BreakReply;
using FeigeWorkbench.Pages;
using FeigeWorkbench.Shortcuts;
using FeigeWorkbench.ViewModels;
using FeigeWorkbench.Views;
using Microsoft.Win32;

namespace FeigeWorkbench;

/// <summary>
/// 主窗口：组装数据库、会话管理、事件泵、页面池、快捷短语、自动更新，并驱动左侧店铺列表。
/// 后台线程只通过事件泵的 Changed 回到界面线程；读收件箱时 lock(inbox)。
/// </summary>
public partial class MainWindow : Window
{
    public static readonly string DataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DouDianFeigePilot");
    private static readonly int[] PageChoices = [4, 8, 12, 16, 20, 30];

    private readonly string logPath = Path.Combine(DataRoot, "workbench.log");
    private readonly object logLock = new();
    private readonly ShopVault vault = new();
    private readonly ObservableCollection<ShopRowViewModel> rows = [];
    private readonly Dictionary<string, ShopRowViewModel> rowById = [];
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource stop = new();
    private readonly string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private WorkbenchDb? db;
    private ShopRepository? shopRepo;
    private GroupRepository? groupRepo;
    private ConversationRepository? convRepo;
    private SettingsRepository? settings;
    private PhraseService? phrases;
    private InboxService inbox = new([]);
    private Channel<FeigeEvent>? channel;
    private SessionManager? sessions;
    private PagePool? pages;
    private BreakReplyRunner? breakReply;
    private string breakStatus = "";
    private AccountRelogin? relogin;
    private CommonConfig? common;
    private UpdateService? updater;
    private ReleaseInfo? pendingRelease;
    private List<ShopRow> shopRows = [];
    private NavView view = NavView.Waiting;
    private bool refreshing;
    private bool loading = true;
    private bool loggingIn;
    private string? openingShop;
    private const string LicenseCenter = "https://cloud.dianchao1688.com";
    private const string LicenseProduct = "feige-workbench";
    private LicenseClient? license;
    private readonly LicenseStore licenseStore = new(DataRoot);
    private LicenseSession? licenseSession;
    private readonly DispatcherTimer licenseTimer = new() { Interval = TimeSpan.FromMinutes(30) };

    public MainWindow()
    {
        InitializeComponent();
        ShopList.ItemsSource = rows;
        Loaded += async (_, _) => await StartAsync();
        Closing += (_, _) => Shutdown();
        tick.Tick += (_, _) => { Refresh(); UpdateStatus(); };
    }

    // ───────────── 启动与关闭 ─────────────

    private void Log(string text)
    {
        lock (logLock)
        {
            try { File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n"); } catch (IOException) { }
        }
    }

    private async Task StartAsync()
    {
        Directory.CreateDirectory(DataRoot);
        Title = $"电潮抖店客服平台 {version}";
        license = new LicenseClient(new HttpClient { BaseAddress = new Uri(LicenseCenter), Timeout = TimeSpan.FromSeconds(20) }, LicenseProduct, version);
        Hide();
        if (!await EnsureLicenseAsync(interactive: true))
        {
            Application.Current.Shutdown();
            return;
        }
        Show();
        licenseTimer.Tick += async (_, _) => await EnsureLicenseAsync(interactive: true);
        licenseTimer.Start();
        try
        {
            common = JsonSerializer.Deserialize<CommonConfig>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "common.json")),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        catch (Exception ex)
        {
            OnlineState.Text = $"读取 common.json 失败：{ex.Message}，请重新安装";
            return;
        }

        try
        {
            db = WorkbenchDb.Open(Path.Combine(DataRoot, "workbench.db"), Log);
        }
        catch (WorkbenchDbException ex)
        {
            Log($"数据库打开失败：{ex.Message}");
            OnlineState.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "电潮抖店客服平台无法启动", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (db.RecoveredFromCorruption)
            MessageBox.Show(this, "本机数据库文件损坏，已自动备份并重建。店铺登录不受影响；之前的等待状态和快捷短语可能需要重新整理。",
                "电潮抖店客服平台", MessageBoxButton.OK, MessageBoxImage.Information);
        shopRepo = new ShopRepository(db);
        groupRepo = new GroupRepository(db);
        convRepo = new ConversationRepository(db);
        settings = new SettingsRepository(db);
        phrases = new PhraseService(new PhraseRepository(db));
        shopRepo.SyncFromVault(vault.Load());
        var imported = db.ImportLegacyConversations(Path.Combine(DataRoot, "conversations.json"));
        if (imported > 0) Log($"导入旧版消息列表 {imported} 条（作为历史，不计等待）");

        inbox = new InboxService(convRepo.Waiting());
        channel = EventChannel.Create();
        var pump = new EventPump(channel.Reader, inbox, convRepo, new MessageRepository(db), TimeSpan.FromMilliseconds(200), 100, Log);
        pump.Changed += (shops, buyers) => Dispatcher.BeginInvoke(() => OnInboxChanged(buyers));
        _ = Task.Run(() => pump.RunAsync(stop.Token));

        relogin = new AccountRelogin(vault, common.UserAgent, Log);
        var maxPages = settings.Get("pageLimit", 8);
        pages = new PagePool(PageHost, WarmHost, id => vault.LoadShop(id), Path.Combine(DataRoot, "Workbench"), maxPages, Log);
        pages.PageStatus += (shopId, text) => { if (shopId == openingShop || shopId == pages.Current) PageState.Text = text; };
        _ = pages.WarmUpAsync();
        breakReply = new BreakReplyRunner(settings, () => sessions, pages, inbox,
            id => shopRows.FirstOrDefault(s => s.ShopId == id)?.ShopName ?? id, Log, stop.Token);
        pump.Classify = breakReply.Classify;
        breakReply.Status += s => { breakStatus = s; UpdateTitle(); };

        LoadSettingsView(maxPages);
        LoadBackOffice();
        ReloadShops();
        StartSessions();
        breakReply.Start();
        ReloadPhrases();
        loading = false;
        tick.Start();
        Refresh();
        UpdateStatus();
        Log($"工作台 {version} 启动，{shopRows.Count} 家店铺");
        await CheckUpdateAsync();
    }

    /// <summary>
    /// 软件账号授权检查：有保存的登录就刷新；断网 72 小时内照常使用；停用、到期、设备不允许时锁定；
    /// 需要登录时弹出登录窗口，用户选择退出则返回 false。
    /// </summary>
    private async Task<bool> EnsureLicenseAsync(bool interactive)
    {
        var stored = licenseStore.Load();
        string? notice = null;
        if (stored != null)
        {
            var r = await license!.RefreshAsync(stored.RefreshToken, licenseStore.InstallationId(), stop.Token);
            if (r.Ok && r.Session != null)
            {
                licenseSession = r.Session;
                licenseStore.Save(new StoredLicense(r.Session.Login, r.Session.RefreshToken, DateTimeOffset.Now));
                UpdateAccountInfo();
                return true;
            }
            switch (LicenseGate.Decide(r.Failure, stored.LastVerified, DateTimeOffset.Now))
            {
                case LicenseDecision.Allow:
                    Log($"授权服务器暂时连不上，按离线宽限继续使用（上次验证 {stored.LastVerified:MM-dd HH:mm}）");
                    UpdateAccountInfo(offline: true);
                    return true;
                case LicenseDecision.Locked:
                    Log($"软件账号不可用：{r.Message}");
                    licenseStore.Clear();
                    notice = $"账号不可用：{r.Message}";
                    break;
                default:
                    notice = r.Failure == LicenseFailure.Offline ? "超过 72 小时没有联网验证，请联网后登录" : "登录已失效，请重新登录";
                    break;
            }
            // 运行中被停用：先断开所有店铺连接，再要求重新登录
            if (sessions != null)
            {
                await sessions.DisposeAsync();
                sessions = null;
                OnlineState.Text = "软件账号不可用，已断开全部店铺";
            }
        }
        if (!interactive) return false;
        var dialog = new LicenseWindow(license!, licenseStore, stored?.Login, notice);
        if (IsVisible) dialog.Owner = this;
        if (dialog.ShowDialog() != true || dialog.Session == null) return false;
        licenseSession = dialog.Session;
        Log($"软件账号登录：{licenseSession.Login}（设备 {licenseSession.ActiveDeviceCount}/{licenseSession.MaxDevices}）");
        UpdateAccountInfo();
        if (sessions == null && shopRepo != null) StartSessions();
        return true;
    }

    private void UpdateAccountInfo(bool offline = false)
    {
        if (AccountInfo == null) return;
        if (licenseSession == null)
        {
            AccountInfo.Text = offline ? "软件账号：离线使用中（连不上授权服务器）" : "软件账号：未登录";
            return;
        }
        var s = licenseSession;
        AccountInfo.Text = $"软件账号：{(string.IsNullOrEmpty(s.DisplayName) ? s.Login : $"{s.DisplayName}（{s.Login}）")}" +
            $"\n有效期：{(s.AccountExpiresAt is { } e ? e.ToLocalTime().ToString("yyyy-MM-dd") : "长期")}　·　本账号已登录设备 {s.ActiveDeviceCount}/{s.MaxDevices} 台";
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "退出软件账号后，本机会断开全部店铺并关闭软件，下次打开需要重新登录。确定退出？", "退出登录",
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        if (licenseStore.Load() is { } stored) await license!.SignOutAsync(stored.RefreshToken, CancellationToken.None);
        licenseStore.Clear();
        Log("软件账号已退出登录");
        Application.Current.Shutdown();
    }

    private void StartSessions()
    {
        if (licenseSession == null && licenseStore.Load() == null) return; // 未授权不连店铺
        if (sessions == null)
            sessions = SessionManager.Create(vault, common!, channel!.Writer, Log, settings!.Get("autoOnline", true));
        sessions.StartAll(shopRows.Select(ToRecord));
    }

    private ShopRecord ToRecord(ShopRow r) =>
        vault.Load().Shops.FirstOrDefault(s => s.ShopId == r.ShopId) is { } v
            ? new ShopRecord { ShopId = v.ShopId, ShopName = v.ShopName, AccountKey = r.AccountKey, Agent = v.Agent, SubjectId = v.SubjectId, MemberId = v.MemberId, Status = v.Status }
            : new ShopRecord { ShopId = r.ShopId, ShopName = r.ShopName, AccountKey = r.AccountKey, Agent = r.Agent, Status = "已登录" };

    private void ReloadShops() => shopRows = shopRepo!.All().ToList();

    private void Shutdown()
    {
        stop.Cancel();
        tick.Stop();
        try { sessions?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch (Exception) { }
        db?.Dispose();
    }

    // ───────────── 列表 ─────────────

    private int lastWaitingBuyers;

    /// <summary>标题：等待买家数 + 软件名 + 自动回复状态。</summary>
    private void UpdateTitle() =>
        Title = (lastWaitingBuyers > 0 ? $"（{lastWaitingBuyers}）" : "") + $"电潮抖店客服平台 {version}" + (breakStatus == "" ? "" : $" · {breakStatus}");

    private void OnInboxChanged(IReadOnlyList<ChatMessageEvent> buyers)
    {
        breakReply?.OnBuyers(buyers);
        if (buyers.Count > 0)
        {
            if (settings?.Get("sound", true) == true) System.Media.SystemSounds.Asterisk.Play();
            if (!IsActive) Flash();
            foreach (var shopId in buyers.Select(b => b.ShopId).Distinct())
                if (shopRows.FirstOrDefault(s => s.ShopId == shopId) is { } s) pages?.Preload(s.ShopId, s.ShopName);
        }
        Refresh();
    }

    private void Refresh()
    {
        if (loading || sessions == null) return;
        var states = sessions.States;
        var agentStatuses = sessions.AgentStatuses;
        var now = DateTimeOffset.Now;
        long? group = (GroupPicker.SelectedItem as GroupRow)?.Id;
        List<(ShopRow Row, ShopInbox? Info)> list;
        int waitingShops, waitingBuyers;
        lock (inbox)
        {
            list = ShopListQuery.Filter(shopRows, view == NavView.Settings ? NavView.All : view, SearchBox.Text, view == NavView.Groups ? group : null, states, inbox)
                .Select(r => (r, inbox.Get(r.ShopId))).ToList();
            var waiting = inbox.Waiting();
            waitingShops = waiting.Count;
            waitingBuyers = waiting.Sum(w => w.WaitingBuyers);
        }
        var ordered = new List<ShopRowViewModel>(list.Count);
        foreach (var (row, info) in list)
        {
            if (!rowById.TryGetValue(row.ShopId, out var vm)) rowById[row.ShopId] = vm = new ShopRowViewModel(row.ShopId);
            vm.Update(row, info, states.TryGetValue(row.ShopId, out var st) ? st : null,
                agentStatuses.TryGetValue(row.ShopId, out var ag) ? ag : null, pages?.IsLoaded(row.ShopId) == true, now);
            ordered.Add(vm);
        }
        if (!rows.SequenceEqual(ordered))
        {
            // 重排时保留多选（Ctrl/Shift 选中的店铺）
            var selected = ShopList.SelectedItems.Cast<ShopRowViewModel>().ToList();
            refreshing = true;
            rows.Clear();
            foreach (var vm in ordered) rows.Add(vm);
            foreach (var vm in selected.Where(rows.Contains)) ShopList.SelectedItems.Add(vm);
            refreshing = false;
        }

        var offline = states.Count(s => s.Value is ShopConnState.Disconnected or ShopConnState.LoginExpired);
        WaitingBadge.Visibility = waitingShops > 0 ? Visibility.Visible : Visibility.Collapsed;
        WaitingBadgeText.Text = waitingShops.ToString();
        OfflineBadge.Visibility = offline > 0 ? Visibility.Visible : Visibility.Collapsed;
        OfflineBadgeText.Text = offline.ToString();
        lastWaitingBuyers = waitingBuyers;
        UpdateTitle();
        EmptyHint.Text = rows.Count > 0 ? "" : view switch
        {
            NavView.Waiting => shopRows.Count == 0 ? "还没有店铺。到「设置」里点「登录子账号」，登录后自动添加名下全部店铺。" : "暂时没有待回复的买家",
            NavView.Offline => "所有店铺都在线",
            _ => SearchBox.Text.Trim() == "" ? "没有店铺" : "没有符合搜索的店铺",
        };
    }

    private void UpdateStatus()
    {
        if (sessions == null || pages == null) return;
        var states = sessions.States;
        OnlineState.Text = $"在线 {states.Count(s => s.Value == ShopConnState.Online)}/{shopRows.Count} 家店铺";
        try
        {
            using var proc = Process.GetCurrentProcess();
            long total = proc.PrivateMemorySize64;
            var browsers = 0;
            foreach (var id in pages.BrowserProcessIds())
            {
                try { using var p = Process.GetProcessById(id); total += p.PrivateMemorySize64; browsers++; }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            ResourceState.Text = $"已打开页面 {pages.Count}/{pages.Limit} 家 · 共 {total / 1048576.0:N0} MiB（浏览器进程 {browsers} 个）";
        }
        catch (Exception) { }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        view = Enum.Parse<NavView>(tag);
        ListTitle.Text = view switch
        {
            NavView.Waiting => "有消息的店铺",
            NavView.All => "全部店铺",
            NavView.Groups => "按分组",
            NavView.Offline => "掉线的店铺",
            _ => "全部店铺",
        };
        if (GroupBar == null) return;
        GroupBar.Visibility = view == NavView.Groups ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = view == NavView.Settings ? Visibility.Visible : Visibility.Collapsed;
        // 官方页面是原生浏览器窗口，总是画在 WPF 内容之上；显示设置时必须把页面区隐藏，否则设置被挡住
        PageHost.Visibility = view == NavView.Settings ? Visibility.Collapsed : Visibility.Visible;
        if (view == NavView.Groups) LoadGroups();
        if (view == NavView.Settings) RefreshAccounts();
        Refresh();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Refresh();
    private void GroupPicker_Changed(object sender, SelectionChangedEventArgs e) => Refresh();

    private async void ShopList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 多选（Ctrl/Shift）时只用于批量操作，不切换页面
        if (refreshing || ShopList.SelectedItems.Count != 1 || ShopList.SelectedItem is not ShopRowViewModel vm) return;
        await OpenShopAsync(vm.ShopId, vm.Name);
    }

    /// <summary>右键菜单作用的店铺：右键的行在多选范围内时作用于全部所选，否则只作用于这一行。</summary>
    private List<ShopRowViewModel> MenuTargets()
    {
        if (menuRow == null) return [];
        var selected = ShopList.SelectedItems.Cast<ShopRowViewModel>().ToList();
        return selected.Count > 1 && selected.Contains(menuRow) ? selected : [menuRow];
    }

    /// <summary>显示该店官方页面，并自动点开等待最久的买家。</summary>
    private async Task OpenShopAsync(string shopId, string name)
    {
        if (pages == null) return;
        if (view == NavView.Settings) NavAll.IsChecked = true;
        openingShop = shopId;
        PageHint.Visibility = Visibility.Collapsed;
        string? nick;
        lock (inbox)
        {
            inbox.ClearFlag(shopId);
            nick = inbox.OldestWaitingNick(shopId);
        }
        try
        {
            var core = await pages.ShowAsync(shopId, name);
            if (openingShop != shopId) return;
            if (string.IsNullOrEmpty(nick))
            {
                PageState.Text = $"{name} · 客服 {AgentOf(shopId)}";
                return;
            }
            PageState.Text = $"{name}：正在打开买家「{nick}」的会话…";
            var r = await PageActions.OpenConversationAsync(core, nick);
            if (openingShop != shopId) return;
            if (r.Ok) PageState.Text = $"{name} · 客服 {AgentOf(shopId)} · 正在接待「{nick}」";
            else PageState.Text = $"{name}：{r.Message}。{CopyToClipboard(nick, "买家昵称")}，可在飞鸽里按 Ctrl+F 粘贴搜索";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or TaskCanceledException)
        {
            if (openingShop == shopId) PageState.Text = $"{name}：页面没打开（{ex.Message}）";
        }
        Refresh();
    }

    /// <summary>页面动作失败时把昵称或短语放进剪贴板，返回给提示语用的文字。</summary>
    private static string CopyToClipboard(string text, string what)
    {
        try { Clipboard.SetText(text); return $"{what}已复制"; }
        catch (COMException) { return $"{what}复制失败"; }
    }

    private string AgentOf(string shopId) => shopRows.FirstOrDefault(s => s.ShopId == shopId)?.Agent ?? "";

    // ───────────── 右键菜单 ─────────────

    private ShopRowViewModel? menuRow;

    private void ShopList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var hit = Mouse.DirectlyOver as DependencyObject;
        while (hit != null && hit is not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        menuRow = (hit as ListBoxItem)?.DataContext as ShopRowViewModel;
        if (menuRow == null) { e.Handled = true; return; }
        var count = MenuTargets().Count;
        LogoutMenu.Header = count > 1 ? $"退出所选 {count} 家店铺…" : "退出该店铺…";

        GroupMenu.Items.Clear();
        var none = new MenuItem { Header = "未分组", IsChecked = menuRow.GroupId == null };
        none.Click += (_, _) => SetGroup(menuRow, null);
        GroupMenu.Items.Add(none);
        foreach (var g in groupRepo!.All())
        {
            var item = new MenuItem { Header = g.Name, IsChecked = menuRow.GroupId == g.Id };
            var id = g.Id;
            item.Click += (_, _) => SetGroup(menuRow, id);
            GroupMenu.Items.Add(item);
        }
        GroupMenu.Items.Add(new Separator());
        var create = new MenuItem { Header = "新建分组…" };
        create.Click += (_, _) =>
        {
            if (PromptWindow.Ask(this, "新建分组", "分组名称：") is { Length: > 0 } name) SetGroup(menuRow, groupRepo.Add(name));
        };
        GroupMenu.Items.Add(create);

        BackOfficeMenu.Items.Clear();
        foreach (var link in BackOfficeLinks.Load(settings!))
        {
            var item = new MenuItem { Header = link.Name };
            var target = menuRow;
            item.Click += async (_, _) => await pages!.OpenWindowAsync(target.ShopId, $"{target.Name} · {link.Name}", link.Url);
            BackOfficeMenu.Items.Add(item);
        }
    }

    private void SetGroup(ShopRowViewModel row, long? groupId)
    {
        shopRepo!.SetGroup(row.ShopId, groupId);
        ReloadShops();
        LoadGroups();
        Refresh();
    }

    private void MarkHandled_Click(object sender, RoutedEventArgs e)
    {
        var targets = MenuTargets();
        if (targets.Count == 0) return;
        lock (inbox)
        {
            foreach (var t in targets) inbox.MarkHandled(t.ShopId);
            foreach (var row in inbox.Dirty()) convRepo!.Upsert(row);
        }
        Log($"手动标记已处理：{string.Join("、", targets.Select(t => t.Name))}");
        Refresh();
    }

    private void EditNote_Click(object sender, RoutedEventArgs e)
    {
        if (menuRow == null) return;
        if (PromptWindow.Ask(this, "店铺备注", $"「{menuRow.Name}」的备注（可用于搜索）：", menuRow.Note) is { } note)
        {
            shopRepo!.SetNote(menuRow.ShopId, note);
            ReloadShops();
            Refresh();
        }
    }

    private async void Relogin_Click(object sender, RoutedEventArgs e)
    {
        if (menuRow == null || shopRows.FirstOrDefault(s => s.ShopId == menuRow.ShopId) is not { } row) return;
        var record = ToRecord(row);
        PageState.Text = $"{row.ShopName}：正在用子账号重新登录…";
        try
        {
            var jar = await relogin!.ReloginAsync(record, stop.Token);
            if (jar == null)
            {
                PageState.Text = $"{row.ShopName}：子账号登录已失效，请到「设置」点「登录子账号」重新登录";
                return;
            }
            await sessions!.RestartAsync(record);
            pages!.Close(row.ShopId);
            PageState.Text = $"{row.ShopName}：已重新登录";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PageState.Text = $"{row.ShopName}：重新登录失败（{ex.Message}）";
        }
    }

    // ───────────── 客服接待状态 ─────────────

    private async void RowStatus_Click(object sender, RoutedEventArgs e)
    {
        var targets = MenuTargets();
        if (targets.Count == 0 || sender is not MenuItem { Tag: string tag }) return;
        await ApplyStatusAsync(targets.Select(t => t.ShopId).ToList(), Enum.Parse<AgentStatus>(tag), confirm: targets.Count > 1);
    }

    /// <summary>「批量操作」：对当前列表（可先搜索或选分组筛选）或所选店铺批量改状态、退出。</summary>
    private void StatusButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ShopList.SelectedItems.Cast<ShopRowViewModel>().ToList();
        var scopes = new List<(string Label, List<ShopRowViewModel> Rows)>();
        if (selected.Count > 1) scopes.Add(($"所选 {selected.Count} 家", selected));
        scopes.Add(($"当前列表 {rows.Count} 家", rows.ToList()));
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var (label, targets) in scopes)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            var ids = targets.Select(r => r.ShopId).ToList();
            foreach (var s in new[] { AgentStatus.Online, AgentStatus.Rest, AgentStatus.Offline })
            {
                var item = new MenuItem { Header = $"{label}全部设为「{AgentStatusText.Of(s)}」", IsEnabled = ids.Count > 0 };
                var status = s;
                item.Click += async (_, _) => await ApplyStatusAsync(ids, status, confirm: true);
                menu.Items.Add(item);
            }
            foreach (var open in new[] { true, false })
            {
                var item = new MenuItem { Header = $"{label}{(open ? "开启" : "关闭")}官方智能客服", IsEnabled = ids.Count > 0 };
                var o = open;
                item.Click += async (_, _) => await ApplyRobotAsync(ids, o);
                menu.Items.Add(item);
            }
            var logout = new MenuItem { Header = $"退出{label}店铺…", IsEnabled = ids.Count > 0 };
            logout.Click += async (_, _) => await ConfirmAndRemoveAsync(targets);
            menu.Items.Add(logout);
        }
        menu.IsOpen = true;
    }

    private async Task ConfirmAndRemoveAsync(IReadOnlyList<ShopRowViewModel> targets)
    {
        if (targets.Count == 0) return;
        var title = targets.Count == 1 ? $"店铺「{targets[0].Name}」" : $"{targets.Count} 家店铺（{string.Join("、", targets.Take(3).Select(t => t.Name))}{(targets.Count > 3 ? " 等" : "")}）";
        if (MessageBox.Show(this, $"退出{title}？\n会先把这些店的客服设为离线，再断开连接，并删除本机保存的登录和消息记录。\n以后需要时可用「登录子账号」重新添加。",
                "退出店铺", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await RemoveShopsAsync(targets.Select(t => t.ShopId).ToList(), removeAccount: null);
    }

    /// <summary>批量修改客服接待状态（同时最多 8 家），完成后汇报成功和失败数。</summary>
    private async Task ApplyStatusAsync(IReadOnlyList<string> shopIds, AgentStatus status, bool confirm)
    {
        if (sessions == null || shopIds.Count == 0) return;
        var text = AgentStatusText.Of(status);
        if (confirm && MessageBox.Show(this,
                $"把 {shopIds.Count} 家店铺的客服状态都设为「{text}」？" + (status == AgentStatus.Online ? "\n设为在线后，平台会给这些店的该客服分配新会话。" : ""),
                "客服状态", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        StatusButton.IsEnabled = false;
        var done = 0;
        var failed = new List<string>();
        var gate = new SemaphoreSlim(8);
        await Task.WhenAll(shopIds.Select(async id =>
        {
            await gate.WaitAsync();
            try
            {
                var r = await sessions.SetStatusAsync(id, status, stop.Token);
                if (!r.Ok) lock (failed) failed.Add($"{shopRows.FirstOrDefault(s => s.ShopId == id)?.ShopName ?? id}（{r.Message}）");
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                _ = Dispatcher.BeginInvoke(() => OnlineState.Text = $"正在设为「{text}」… {n}/{shopIds.Count}");
            }
        }));
        StatusButton.IsEnabled = true;
        var summary = $"已把 {shopIds.Count - failed.Count}/{shopIds.Count} 家设为「{text}」" +
                      (failed.Count == 0 ? "" : $"，失败 {failed.Count} 家：{string.Join("、", failed.Take(3))}");
        PageState.Text = summary;
        Log(summary);
        UpdateStatus();
        Refresh();
    }

    /// <summary>批量开启/关闭平台智能客服（同时最多 8 家），完成后汇报成功和失败数。</summary>
    private async Task ApplyRobotAsync(IReadOnlyList<string> shopIds, bool open)
    {
        if (breakReply == null || shopIds.Count == 0) return;
        var text = open ? "开启" : "关闭";
        if (MessageBox.Show(this, $"{text} {shopIds.Count} 家店铺的官方智能客服？" +
                (open ? "\n按各店原来设置的场景开启（读不到时开启售前和售后）。" : "\n关闭后买家消息全部由人工客服接待。"),
                "官方智能客服", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        StatusButton.IsEnabled = false;
        var done = 0;
        var failed = new List<string>();
        var gate = new SemaphoreSlim(8);
        try
        {
            await Task.WhenAll(shopIds.Select(async id =>
            {
                await gate.WaitAsync();
                try
                {
                    var r = await breakReply.SetRobotAsync(id, open);
                    if (!r.Ok) lock (failed) failed.Add($"{shopRows.FirstOrDefault(s => s.ShopId == id)?.ShopName ?? id}（{r.Message}）");
                }
                finally
                {
                    gate.Release();
                    var n = Interlocked.Increment(ref done);
                    _ = Dispatcher.BeginInvoke(() => OnlineState.Text = $"正在{text}智能客服… {n}/{shopIds.Count}");
                }
            }));
        }
        finally { StatusButton.IsEnabled = true; }
        var summary = $"已{text} {shopIds.Count - failed.Count}/{shopIds.Count} 家的官方智能客服" +
                      (failed.Count == 0 ? "" : $"，失败 {failed.Count} 家：{string.Join("、", failed.Take(3))}");
        PageState.Text = summary + "（飞鸽页面需刷新才显示新状态）";
        Log(summary);
        UpdateStatus();
    }

    // ───────────── 分组 ─────────────

    private void LoadGroups()
    {
        var selected = (GroupPicker.SelectedItem as GroupRow)?.Id;
        var items = new List<GroupRow> { new(0, "未分组", -1) };
        items.AddRange(groupRepo!.All());
        GroupPicker.ItemsSource = items;
        GroupPicker.SelectedItem = items.FirstOrDefault(g => g.Id == selected) ?? items.FirstOrDefault(g => g.Id != 0) ?? items[0];
    }

    private void ManageGroups_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        var add = new MenuItem { Header = "新建分组…" };
        add.Click += (_, _) => { if (PromptWindow.Ask(this, "新建分组", "分组名称：") is { Length: > 0 } n) { groupRepo!.Add(n); LoadGroups(); } };
        menu.Items.Add(add);
        if (GroupPicker.SelectedItem is GroupRow { Id: > 0 } g)
        {
            var rename = new MenuItem { Header = $"重命名「{g.Name}」…" };
            rename.Click += (_, _) => { if (PromptWindow.Ask(this, "重命名分组", "新名称：", g.Name) is { Length: > 0 } n) { groupRepo!.Rename(g.Id, n); LoadGroups(); } };
            var delete = new MenuItem { Header = $"删除「{g.Name}」（店铺变为未分组）" };
            delete.Click += (_, _) => { groupRepo!.Delete(g.Id); ReloadShops(); LoadGroups(); Refresh(); };
            menu.Items.Add(rename);
            menu.Items.Add(delete);
        }
        menu.IsOpen = true;
    }

    // ───────────── 设置 ─────────────

    private void LoadSettingsView(int maxPages)
    {
        PageLimit.ItemsSource = PageChoices.Contains(maxPages) ? PageChoices : PageChoices.Append(maxPages).Order().ToArray();
        PageLimit.SelectedItem = maxPages;
        SoundOn.IsChecked = settings!.Get("sound", true);
        AutoOnline.IsChecked = settings.Get("autoOnline", true);
        AboutText.Text = $"版本 {version}\n数据目录：{DataRoot}\n登录资料用 Windows 加密，只在本机本用户可用，换电脑需重新登录。";
    }

    private void PageLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loading || pages == null || PageLimit.SelectedItem is not int n) return;
        settings!.Set("pageLimit", n);
        pages.Limit = n;
        UpdateStatus();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (loading || settings == null) return;
        settings.Set("sound", SoundOn.IsChecked == true);
        settings.Set("autoOnline", AutoOnline.IsChecked == true);
    }

    private void BreakReply_Click(object sender, RoutedEventArgs e)
    {
        if (breakReply == null || phrases == null) return;
        var w = new BreakReplyWindow(breakReply.Settings, phrases.Search("", null).Select(p => p.Text).ToList()) { Owner = this };
        if (w.ShowDialog() == true && w.Result != null) breakReply.Save(w.Result);
    }

    private async void RobotAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) await ApplyRobotAsync(shopRows.Select(s => s.ShopId).ToList(), tag == "open");
    }

    private void RefreshAccounts()
    {
        AccountPanel.Children.Clear();
        var ix = vault.Load();
        if (ix.Accounts.Count == 0)
        {
            AccountPanel.Children.Add(new TextBlock { Text = "还没有登录任何子账号。", Foreground = Brushes.Gray });
            return;
        }
        foreach (var a in ix.Accounts)
        {
            var count = ix.Shops.Count(s => s.AccountKey == a.Key && s.Status == "已登录");
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var key = a.Key;
            var name = a.Label == "" ? a.Key : a.Label;
            var button = new Button { Content = "退出该子账号", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), MinHeight = 0 };
            button.Click += async (_, _) => await LogoutAccountAsync(key, name, count);
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            row.Children.Add(new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
                Text = $"子账号 {name}：{a.Status}，{count} 家店铺" + (a.ProbedAt is { } t ? $"（{t:MM-dd HH:mm} 登录）" : ""),
            });
            AccountPanel.Children.Add(row);
        }
    }

    private async void LogoutShop_Click(object sender, RoutedEventArgs e)
    {
        await ConfirmAndRemoveAsync(MenuTargets());
    }

    private async Task LogoutAccountAsync(string accountKey, string name, int count)
    {
        if (MessageBox.Show(this, $"退出子账号「{name}」及名下 {count} 家店铺？\n会先把这些店的客服设为离线，再断开连接，并删除本机保存的登录和消息记录。",
                "退出子账号", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var ids = vault.Load().Shops.Where(s => s.AccountKey == accountKey).Select(s => s.ShopId).ToList();
        await RemoveShopsAsync(ids, removeAccount: accountKey);
        RefreshAccounts();
    }

    /// <summary>退出店铺：客服设为离线（尽力而为）→ 断开连接 → 关页面 → 删除本机登录资料、店铺与会话记录。</summary>
    private async Task RemoveShopsAsync(IReadOnlyList<string> shopIds, string? removeAccount)
    {
        var offlineFailed = 0;
        var gate = new SemaphoreSlim(8);
        await Task.WhenAll(shopIds.Select(async id =>
        {
            await gate.WaitAsync();
            try
            {
                if (sessions != null && !(await sessions.SetStatusAsync(id, AgentStatus.Offline, stop.Token)).Ok) Interlocked.Increment(ref offlineFailed);
                if (sessions != null) await sessions.StopAsync(id);
            }
            finally { gate.Release(); }
        }));
        foreach (var id in shopIds)
        {
            pages?.Close(id);
            if (removeAccount == null) vault.RemoveShop(id);
            shopRepo!.Delete(id);
            convRepo!.DeleteShop(id);
            lock (inbox) inbox.RemoveShop(id);
            rowById.Remove(id);
        }
        if (removeAccount != null) vault.RemoveAccount(removeAccount);
        ReloadShops();
        Refresh();
        UpdateStatus();
        var msg = $"已退出 {shopIds.Count} 家店铺" + (offlineFailed > 0 ? $"（其中 {offlineFailed} 家设离线失败，可到飞鸽后台确认客服状态）" : "");
        PageState.Text = msg;
        Log(msg);
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataRoot}\"") { UseShellExecute = true });

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (loggingIn || common == null || pages == null) return;
        Microsoft.Web.WebView2.Core.CoreWebView2Environment env;
        try { env = await pages.Environment(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法启动浏览器组件（需要 Microsoft Edge WebView2 运行时）：{ex.Message}", "登录子账号");
            return;
        }
        var dialog = new LoginWindow(env, common.UserAgent) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Account == null) return;

        loggingIn = true;
        LoginButton.IsEnabled = false;
        var total = dialog.Probe?.Shops.Count(s => s.CanLogin) ?? 0;
        var done = 0;
        LoginState.Text = $"子账号已登录，正在登录名下 {total} 家店铺…";
        try
        {
            var account = dialog.Account;
            var result = await Task.Run(() => BatchLogin.RunAsync(vault, account, common.UserAgent, "", _ => true, 20,
                line =>
                {
                    Log(line);
                    if (line.StartsWith("  ")) Dispatcher.BeginInvoke(() => LoginState.Text = $"正在登录店铺 {Interlocked.Increment(ref done)}/{total} …");
                }, stop.Token));
            var failed = result.Shops.Where(s => s.Status != "已登录").ToList();
            LoginState.Text = $"完成：{result.Succeeded}/{result.Attempted} 家成功，用时 {result.Elapsed.TotalSeconds:N1} 秒" +
                (failed.Count == 0 ? "" : $"；失败 {failed.Count} 家：{string.Join("、", failed.Take(3).Select(s => s.ShopName))}（可再点「登录子账号」重试）");
            shopRepo!.SyncFromVault(vault.Load());
            ReloadShops();
            StartSessions();
            RefreshAccounts();
            Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"批量登录失败：{ex}");
            LoginState.Text = $"批量登录失败：{ex.Message}";
        }
        finally
        {
            loggingIn = false;
            LoginButton.IsEnabled = true;
        }
    }

    // ───────────── 后台快捷入口 ─────────────

    private void LoadBackOffice()
    {
        var items = new List<string> { "商家后台…" };
        items.AddRange(BackOfficeLinks.Load(settings!).Select(l => l.Name));
        BackOfficePicker.ItemsSource = items;
        BackOfficePicker.SelectedIndex = 0;
    }

    private async void BackOffice_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (BackOfficePicker.SelectedIndex <= 0 || pages == null) return;
        var name = (string)BackOfficePicker.SelectedItem;
        BackOfficePicker.SelectedIndex = 0;
        if (pages.Current is not { } shopId)
        {
            PageState.Text = "请先在左侧选择一家店铺";
            return;
        }
        var link = BackOfficeLinks.Load(settings!).First(l => l.Name == name);
        var shopName = shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName ?? shopId;
        await pages.OpenWindowAsync(shopId, $"{shopName} · {link.Name}", link.Url);
    }

    // ───────────── 快捷短语 ─────────────

    private void PhraseToggle_Changed(object sender, RoutedEventArgs e)
    {
        PhrasePanel.Visibility = PhraseToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (PhraseToggle.IsChecked == true) ReloadPhrases();
    }

    private const string AllGroups = "全部分组";

    private void ReloadPhrases()
    {
        if (phrases == null) return;
        var current = PhraseGroup.SelectedItem as string;
        var groups = new List<string> { AllGroups };
        groups.AddRange(phrases.Groups());
        PhraseGroup.ItemsSource = groups;
        PhraseGroup.SelectedItem = groups.Contains(current ?? "") ? current : AllGroups;
        PhraseList.ItemsSource = phrases.Search(PhraseSearch.Text, PhraseGroup.SelectedItem as string is AllGroups or null ? null : (string)PhraseGroup.SelectedItem);
    }

    private void PhraseSearch_Changed(object sender, TextChangedEventArgs e) => ReloadPhrases();
    private void PhraseGroup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (phrases == null) return;
        PhraseList.ItemsSource = phrases.Search(PhraseSearch.Text, PhraseGroup.SelectedItem as string is AllGroups or null ? null : (string)PhraseGroup.SelectedItem);
    }

    private async void PhraseList_Click(object sender, MouseButtonEventArgs e)
    {
        if (PhraseList.SelectedItem is not PhraseRow p || pages?.Current is not { } shopId) return;
        PhraseList.SelectedItem = null;
        try
        {
            var core = await pages.ShowAsync(shopId, shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName ?? shopId);
            var r = await PageActions.InsertTextAsync(core, p.Text);
            if (r.Ok) phrases!.RecordUse(p.Id);
            PageState.Text = r.Ok ? "短语已填入输入框，确认后在页面里发送" : $"{r.Message}。{CopyToClipboard(p.Text, "短语")}，可在输入框里粘贴";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or TaskCanceledException)
        {
            PageState.Text = $"短语没有填入：{ex.Message}。{CopyToClipboard(p.Text, "短语")}";
        }
    }

    private void PhraseAdd_Click(object sender, RoutedEventArgs e)
    {
        var group = PhraseGroup.SelectedItem as string is AllGroups or null ? PhraseService.DefaultGroup : (string)PhraseGroup.SelectedItem;
        if (PromptWindow.Ask(this, "新增快捷短语", $"内容（分组：{group}）：", multiline: true) is { Length: > 0 } text)
        {
            phrases!.Add(group, text);
            ReloadPhrases();
        }
    }

    private void PhraseEdit_Click(object sender, RoutedEventArgs e)
    {
        if (PhraseList.SelectedItem is not PhraseRow p && (PhraseList.Items.CurrentItem as PhraseRow) is not { } _) return;
        var target = PhraseList.SelectedItem as PhraseRow ?? (PhraseRow)PhraseList.Items.CurrentItem;
        if (PromptWindow.Ask(this, "编辑快捷短语", "内容：", target.Text, multiline: true) is { Length: > 0 } text)
        {
            phrases!.Update(target with { Text = text });
            ReloadPhrases();
        }
    }

    private void PhraseDelete_Click(object sender, RoutedEventArgs e)
    {
        var target = PhraseList.SelectedItem as PhraseRow ?? PhraseList.Items.CurrentItem as PhraseRow;
        if (target == null) return;
        if (MessageBox.Show(this, $"删除这条短语？\n{target.Text}", "快捷短语", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
        {
            phrases!.Delete(target.Id);
            ReloadPhrases();
        }
    }

    private void PhraseImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "文本或 CSV|*.txt;*.csv|所有文件|*.*", Title = "导入快捷短语（每行一条，可写「分组,内容」）" };
        if (dlg.ShowDialog(this) != true) return;
        var count = phrases!.Import(File.ReadAllText(dlg.FileName));
        PageState.Text = $"导入快捷短语 {count} 条";
        ReloadPhrases();
    }

    // ───────────── 自动更新 ─────────────

    private async Task CheckUpdateAsync()
    {
        var manifest = settings!.Get("updateManifest", UpdateConfig.ManifestUrl);
        if (string.IsNullOrWhiteSpace(manifest) || !Uri.TryCreate(manifest, UriKind.Absolute, out var url)) return;
        updater ??= new UpdateService(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, url, UpdateConfig.AllowedHosts, version,
            Path.Combine(DataRoot, "updates"), Log);
        while (!stop.IsCancellationRequested)
        {
            pendingRelease = null;
            // 先查发布中心（按软件账号和产品返回，管理员在「在线更新」上传）；查不到或出错再查 COS 的 version.json
            if (licenseSession != null)
            {
                if (licenseSession.AccessExpiresAt <= DateTimeOffset.Now.AddMinutes(1)) await EnsureLicenseAsync(interactive: false);
                if (licenseSession != null)
                    pendingRelease = await updater.CheckReleaseCenterAsync(new Uri(LicenseCenter), licenseSession.AccessToken, LicenseProduct, stop.Token);
            }
            pendingRelease ??= await updater.CheckAsync(stop.Token);
            if (pendingRelease != null)
            {
                UpdateText.Text = $"有新版本 {pendingRelease.Version}：{pendingRelease.ReleaseNotes}";
                UpdateLater.Visibility = pendingRelease.Required ? Visibility.Collapsed : Visibility.Visible;
                UpdateBar.Visibility = Visibility.Visible;
                return;
            }
            try { await Task.Delay(TimeSpan.FromHours(6), stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (pendingRelease == null || updater == null) return;
        UpdateNow.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p => UpdateText.Text = $"正在下载 {pendingRelease.Version}… {p:P0}");
            var path = await updater.DownloadAsync(pendingRelease, progress, stop.Token);
            Log($"更新包已下载并校验：{pendingRelease.Version}");
            UpdateService.LaunchInstaller(path);
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"更新失败：{ex.Message}");
            UpdateText.Text = $"更新失败（{ex.Message}），稍后会再检查";
            UpdateNow.IsEnabled = true;
        }
    }

    // ───────────── 任务栏闪烁 ─────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Hwnd; public uint Flags; public uint Count; public uint Timeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    private void Flash()
    {
        var info = new FlashInfo { Hwnd = new WindowInteropHelper(this).Handle, Flags = 3 | 12 };
        info.Size = (uint)Marshal.SizeOf(info);
        FlashWindowEx(ref info);
    }
}
