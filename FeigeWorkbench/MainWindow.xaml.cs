using System.Collections.Concurrent;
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
using FeigeCore.AiReply;
using FeigeCore.Inbox;
using FeigeCore.Licensing;
using FeigeCore.Phrases;
using FeigeCore.Security;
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
    private static readonly int[] PageChoices = [4, 6, 8, 12, 16];

    private readonly string logPath = Path.Combine(DataRoot, "workbench.log");
    private readonly object logLock = new();
    private readonly ShopVault vault = new();
    private readonly ObservableCollection<ShopRowViewModel> rows = [];
    private readonly Dictionary<string, ShopRowViewModel> rowById = [];
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationTokenSource pumpStop = new();
    private readonly string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private WorkbenchDb? db;
    private ShopRepository? shopRepo;
    private GroupRepository? groupRepo;
    private ConversationRepository? convRepo;
    private SettingsRepository? settings;
    private PhraseService? phrases;
    private InboxService inbox = new([]);
    private readonly RecentChatHistory recentChats = new(20);
    private readonly OfflineAlertTracker offlineAlerts = new();
    private OfflineAlertSnapshot? lastOfflineSnapshot;
    private int lastAlertedOfflineCount;
    private Channel<FeigeEvent>? channel;
    private Task? pumpTask;
    private SessionManager? sessions;
    private PagePool? pages;
    private BreakReplyRunner? breakReply;
    private string breakStatus = "";
    private AccountRelogin? relogin;
    private CommonConfig? common;
    private UpdateService? updater;
    private ReleaseInfo? pendingRelease;
    private List<ShopRow> shopRows = [];
    private List<AccountRecord> vaultAccounts = [];
    private Dictionary<string, ShopRecord> vaultShops = [];
    private List<string> notOnlineShopIds = [];
    private string? selectedBeforeMouseDown;
    private NavView view = NavView.Waiting;
    private bool refreshing;
    private bool loading = true;
    private bool loggingIn;
    private bool syncingRestToggle;
    private long lastMemSampleTick = -30_000;
    private int samplingMem;
    private string cachedMemTip = "正在统计内存…";
    private string? openingShop;
    private readonly ConcurrentDictionary<string, string> authoritativeDoudianNames = new(StringComparer.Ordinal);
    private int syncingShopNames;
    private static string LicenseCenter => SecretVault.Get("license_center_url");
    private static string LicenseProduct => SecretVault.Get("license_product");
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
        tick.Tick += (_, _) =>
        {
            if (!RuntimeGuard.IsCleanRuntime()) { Application.Current.Shutdown(); return; }
            Refresh();
            UpdateStatus();
        };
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
        if (!RuntimeGuard.IsCleanRuntime())
        {
            Application.Current.Shutdown();
            return;
        }
        Directory.CreateDirectory(DataRoot);
        Title = "电潮抖店客服平台";
        license = new LicenseClient(DirectNet.CreateHttpClient(TimeSpan.FromSeconds(20), new Uri(LicenseCenter)), LicenseProduct, version);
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
        var pruned = vault.PruneEmptyAccounts();
        if (pruned > 0) Log($"已自动清理 {pruned} 条无店铺残留子账号记录");
        shopRepo.SyncFromVault(vault.Load());
        var imported = db.ImportLegacyConversations(Path.Combine(DataRoot, "conversations.json"));
        if (imported > 0) Log($"导入旧版消息列表 {imported} 条（作为历史，不计等待）");

        var msgRepo = new MessageRepository(db);
        inbox = new InboxService(convRepo.Waiting());
        channel = EventChannel.Create();
        var pump = new EventPump(channel.Reader, inbox, convRepo, msgRepo, TimeSpan.FromMilliseconds(200), 100, Log);
        pump.Changed += (shops, buyers) => Dispatcher.BeginInvoke(() => OnInboxChanged(buyers));
        pump.ShopIdentities += updates => ApplyExternalShopIdentities(updates, fromAuthoritativeDoudian: false);
        pumpTask = Task.Run(() => pump.RunAsync(pumpStop.Token));

        relogin = new AccountRelogin(vault, common.UserAgent, Log, _ => Dispatcher.BeginInvoke(() =>
        {
            ReloadShops();
            Refresh();
            UpdateStatus();
        }));
        var maxPages = settings.Get("pageLimit", 8);
        if (maxPages > 16)
        {
            maxPages = 12;
            settings.Set("pageLimit", maxPages);
        }
        pages = new PagePool(PageHost, WarmHost, id => vault.LoadShop(id), Path.Combine(DataRoot, "Workbench"), maxPages, Log,
            id =>
            {
                var accKey = shopRows.FirstOrDefault(s => s.ShopId == id)?.AccountKey;
                if (string.IsNullOrEmpty(accKey)) return null;
                var cred = vault.LoadCredential(accKey);
                if (cred != null) return cred;
                var loginId = vaultAccounts.FirstOrDefault(a => a.Key == accKey)?.LoginId ?? "";
                return ShopVault.IsValidLoginAccount(loginId) ? new SavedAccountCredential(loginId, "") : null;
            });
        pages.PageStatus += (shopId, text) => { if (shopId == openingShop || shopId == pages.Current) PageState.Text = text; };
        pages.BackRequested += () => _ = StepBackChatAsync();
        _ = pages.WarmUpAsync();
        breakReply = new BreakReplyRunner(settings, msgRepo, new AiKeyStore(DataRoot), new HttpClient(), () => sessions, pages, inbox,
            id => shopRows.FirstOrDefault(s => s.ShopId == id)?.ShopName ?? id,
            () => RuntimeGuard.HasValidLicenseState(licenseSession, licenseStore, DateTimeOffset.Now),
            Log, Dispatcher, stop.Token);
        pump.Classify = breakReply.Classify;
        breakReply.Status += s => { breakStatus = s; UpdateTitle(); UpdateAiSummary(); };
        breakReply.HumanReplied += (shopId, convId) =>
        {
            string? repliedNick;
            lock (inbox) repliedNick = inbox.NickOf(shopId, convId);
            if (!string.IsNullOrEmpty(repliedNick))
            {
                var sName = shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName ?? shopId;
                recentChats.RecordActivity(shopId, sName, repliedNick, isCurrentPage: pages?.Current == shopId, DateTimeOffset.Now);
                UpdateBackChatUi();
            }
        };
        breakReply.UrgentAlert += () =>
        {
            if (settings?.Get("sound", true) == true) AlertSound.Play();
            if (!IsActive) Flash();
        };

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
        _ = SyncShopNamesLoopAsync();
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
            AccountInfo.Text = offline ? "离线宽限使用中" : "未登录";
            return;
        }
        var s = licenseSession;
        var who = string.IsNullOrEmpty(s.DisplayName) ? s.Login : $"{s.DisplayName}（{s.Login}）";
        var exp = s.AccountExpiresAt is { } e ? e.ToLocalTime().ToString("yyyy-MM-dd") : "长期";
        AccountInfo.Text = $"{who}　·　有效期：{exp}　·　设备 {s.ActiveDeviceCount} / {s.MaxDevices}";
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
        if (!RuntimeGuard.HasValidLicenseState(licenseSession, licenseStore, DateTimeOffset.Now)) return; // 多点复核授权完整性，防止单点绕过登录框
        if (sessions == null)
            sessions = SessionManager.Create(vault, common!, channel!.Writer, Log, settings!.Get("autoOnline", true),
                relogin, shopId => Dispatcher.BeginInvoke(() => pages?.Close(shopId)));
        sessions.StartAll(shopRows.Select(ToRecord));
    }

    private ShopRecord ToRecord(ShopRow r) =>
        vaultShops.TryGetValue(r.ShopId, out var v)
            ? new ShopRecord { ShopId = v.ShopId, ShopName = v.ShopName, AccountKey = r.AccountKey, Agent = v.Agent, SubjectId = v.SubjectId, MemberId = v.MemberId, Status = v.Status }
            : new ShopRecord { ShopId = r.ShopId, ShopName = r.ShopName, AccountKey = r.AccountKey, Agent = r.Agent, Status = "已登录" };

    private void ReloadShops()
    {
        shopRows = shopRepo!.All().ToList();
        var ix = vault.Load();
        vaultAccounts = ix.Accounts;
        vaultShops = ix.Shops.GroupBy(s => s.ShopId).ToDictionary(g => g.Key, g => g.Last());
    }

    private static string DisplayAccountName(AccountRecord a, IEnumerable<ShopRecord> shops)
    {
        var agent = shops.FirstOrDefault(s => s.AccountKey == a.Key && !string.IsNullOrWhiteSpace(s.Agent))?.Agent ?? "";
        var validLogin = ShopVault.IsValidLoginAccount(a.LoginId) ? a.LoginId.Trim() : "";
        string baseName;
        if (validLogin != "")
            baseName = agent != "" && !string.Equals(validLogin, agent, StringComparison.OrdinalIgnoreCase) ? $"{validLogin}（{agent}）" : validLogin;
        else if (!string.IsNullOrWhiteSpace(a.Label) && a.Label != a.Key)
            baseName = a.Label;
        else if (agent != "")
            baseName = agent;
        else
            baseName = "抖店子账号";

        return string.IsNullOrWhiteSpace(a.Remark) ? baseName : $"{baseName} [{a.Remark}]";
    }

    private List<AccountRecord> ExpiredAccounts(IReadOnlyDictionary<string, ShopConnState> states) =>
        vaultAccounts.Where(a =>
            a.Status == "需要重新登录" ||
            vaultShops.Values.Any(s => s.AccountKey == a.Key && states.GetValueOrDefault(s.ShopId) == ShopConnState.LoginExpired))
        .ToList();

    private void Shutdown()
    {
        stop.Cancel();
        tick.Stop();
        try { sessions?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        channel?.Writer.TryComplete();
        try
        {
            if (pumpTask != null && !pumpTask.Wait(TimeSpan.FromSeconds(2))) pumpStop.Cancel();
        }
        catch (Exception) { }
        db?.Dispose();
    }

    // ───────────── 列表 ─────────────

    private int lastWaitingBuyers;

    private static readonly SolidColorBrush DotGreen = new(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush DotAmber = new(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush DotSlate = new(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly SolidColorBrush AlertRedBg = new(Color.FromRgb(0xFE, 0xF2, 0xF2));
    private static readonly SolidColorBrush AlertRedBorder = new(Color.FromRgb(0xFC, 0xA5, 0xA5));
    private static readonly SolidColorBrush AlertRedIcon = new(Color.FromRgb(0xDC, 0x26, 0x26));
    private static readonly SolidColorBrush AlertRedText = new(Color.FromRgb(0x99, 0x1B, 0x1B));
    private static readonly SolidColorBrush AlertAmberBg = new(Color.FromRgb(0xFF, 0xF7, 0xED));
    private static readonly SolidColorBrush AlertAmberBorder = new(Color.FromRgb(0xFD, 0xBA, 0x74));
    private static readonly SolidColorBrush AlertAmberIcon = new(Color.FromRgb(0xEA, 0x58, 0x0C));
    private static readonly SolidColorBrush AlertAmberText = new(Color.FromRgb(0x9A, 0x34, 0x12));

    private void UpdateTitle()
    {
        var offlineTag = lastAlertedOfflineCount > 0
            ? $"[掉线 {lastAlertedOfflineCount}] "
            : lastOfflineSnapshot is { ExpiredAccountKeys.Count: > 0 }
                ? "[登录过期] "
                : "";
        Title = offlineTag + (lastWaitingBuyers > 0 ? $"（{lastWaitingBuyers}）" : "") + "电潮抖店客服平台";
        if (breakReply == null) return;

        var s = breakReply.AiSettings;
        var now = DateTimeOffset.Now;
        var active = AiReplyEngine.IsActiveNow(s, now);
        var inRest = AiReplyEngine.IsInRestPeriod(s, now);

        if (ManualRestToggle != null && ManualRestLabel != null)
        {
            syncingRestToggle = true;
            ManualRestToggle.IsChecked = s.ManualRestMode;
            ManualRestLabel.Text = s.ManualRestMode ? "休息中" : "临时休息";
            syncingRestToggle = false;
        }

        if (AutoReplyDot != null && AutoReplyLabel != null)
        {
            if (active && inRest)
            {
                AutoReplyDot.Fill = DotAmber;
                AutoReplyDot.Visibility = Visibility.Visible;
                AutoReplyLabel.Text = "自动回复 · 休息";
            }
            else if (active)
            {
                AutoReplyDot.Fill = DotGreen;
                AutoReplyDot.Visibility = Visibility.Visible;
                AutoReplyLabel.Text = "自动回复 · 在岗";
            }
            else if (s.Enabled)
            {
                AutoReplyDot.Fill = DotSlate;
                AutoReplyDot.Visibility = Visibility.Visible;
                AutoReplyLabel.Text = "自动回复 · 待休息";
            }
            else
            {
                AutoReplyDot.Visibility = Visibility.Collapsed;
                AutoReplyLabel.Text = "自动回复";
            }
        }

        if (AutoReplyBtn != null)
            AutoReplyBtn.ToolTip = breakStatus == "" ? AiReplyEngine.DescribeCurrentState(s, now) : breakStatus;
    }

    private void OnInboxChanged(IReadOnlyList<ChatMessageEvent> buyers)
    {
        // 先同步刷新左侧店铺列表与红标，同一时刻播放提示音，最后再执行后台预加载与自动回复调度，确保声音与画面严格同时到达
        Refresh();
        if (buyers.Count > 0)
        {
            if (settings?.Get("sound", true) == true) AlertSound.Play();
            if (!IsActive) Flash();
        }
        UpdateStatus();
        breakReply?.OnBuyers(buyers);
        if (buyers.Count > 0)
        {
            foreach (var shopId in buyers.Select(b => b.ShopId).Distinct())
                if (shopRows.FirstOrDefault(s => s.ShopId == shopId) is { } s) pages?.Preload(s.ShopId, s.ShopName);
        }
    }

    private void Refresh()
    {
        if (loading || sessions == null) return;
        var states = sessions.States;
        var agentStatuses = sessions.AgentStatuses;
        var now = DateTimeOffset.Now;
        long? group = (GroupPicker.SelectedItem as GroupRow)?.Id;
        List<(ShopRow Row, ShopInbox? Info)> list;
        int waitingShops, waitingBuyers, flaggedOnly, totalFlagged;
        lock (inbox)
        {
            list = ShopListQuery.Filter(shopRows, view == NavView.Settings ? NavView.All : view, SearchBox.Text, view == NavView.Groups ? group : null, states, inbox)
                .Select(r => (r, inbox.Get(r.ShopId))).ToList();
            var waiting = inbox.Waiting();
            waitingShops = waiting.Count;
            waitingBuyers = waiting.Sum(w => w.WaitingBuyers);
            flaggedOnly = inbox.FlaggedWithoutWaitingCount;
            totalFlagged = inbox.FlaggedCount;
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
            // 原位增量同步（避免 rows.Clear 全量销毁重建导致的列表闪烁与滚动跳动），同时保留多选
            var selected = ShopList.SelectedItems.Cast<ShopRowViewModel>().ToHashSet();
            var wanted = ordered.ToHashSet();
            refreshing = true;
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                if (!wanted.Contains(rows[i])) rows.RemoveAt(i);
            }
            for (var i = 0; i < ordered.Count; i++)
            {
                var target = ordered[i];
                if (i < rows.Count && ReferenceEquals(rows[i], target)) continue;
                var existingIdx = rows.IndexOf(target);
                if (existingIdx >= 0) rows.Move(existingIdx, i);
                else rows.Insert(i, target);
            }
            foreach (var vm in selected.Where(wanted.Contains))
            {
                if (!ShopList.SelectedItems.Contains(vm)) ShopList.SelectedItems.Add(vm);
            }
            refreshing = false;
        }

        var snapshot = offlineAlerts.Evaluate(
            shopRows.Where(s => !s.Hidden).Select(s => (s.ShopId, s.AccountKey)),
            states,
            sessions.DownSinceMap,
            vaultAccounts.Where(a => a.Status == "需要重新登录").Select(a => a.Key),
            now);
        lastOfflineSnapshot = snapshot;
        lastAlertedOfflineCount = snapshot.TotalAlertedShops;

        var alertedLoginExpiredSet = snapshot.LoginExpiredShopIds.ToHashSet(StringComparer.Ordinal);
        var expiredAccs = vaultAccounts.Where(a =>
            a.Status == "需要重新登录" ||
            vaultShops.Values.Any(s => s.AccountKey == a.Key && alertedLoginExpiredSet.Contains(s.ShopId)))
            .ToList();

        if (expiredAccs.Count > 0)
        {
            var firstLabel = DisplayAccountName(expiredAccs[0], vaultShops.Values);
            ExpiredWarnText.Text = expiredAccs.Count == 1
                ? $"子账号「{firstLabel}」登录已过期"
                : $"「{firstLabel}」等 {expiredAccs.Count} 个子账号登录已过期";
            ExpiredWarnBar.Visibility = Visibility.Visible;
        }
        else
        {
            ExpiredWarnBar.Visibility = Visibility.Collapsed;
        }

        if (snapshot.SustainedDisconnectedShopIds.Count > 0)
        {
            var firstOffName = ShopNameOf(snapshot.SustainedDisconnectedShopIds[0]);
            OfflineWarnText.Text = snapshot.SustainedDisconnectedShopIds.Count == 1
                ? $"{firstOffName} 已掉线"
                : $"{firstOffName} 等 {snapshot.SustainedDisconnectedShopIds.Count} 家店铺已掉线";
            OfflineWarnBar.Visibility = Visibility.Visible;
        }
        else
        {
            OfflineWarnBar.Visibility = Visibility.Collapsed;
        }

        if (snapshot.ShowBanner)
        {
            if (snapshot.HasLoginExpired)
            {
                OfflineAlertBar.Background = AlertRedBg;
                OfflineAlertBar.BorderBrush = AlertRedBorder;
                OfflineAlertIcon.Foreground = AlertRedIcon;
                OfflineAlertText.Foreground = AlertRedText;
                OfflineReloginBtn.Visibility = expiredAccs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (expiredAccs.Count == 1)
                {
                    var label = DisplayAccountName(expiredAccs[0], vaultShops.Values);
                    OfflineAlertText.Text = snapshot.TotalAlertedShops > 0
                        ? $"子账号「{label}」登录已过期（当前 {snapshot.TotalAlertedShops} 家店铺掉线），请重新登录"
                        : $"子账号「{label}」登录已过期，请重新登录";
                }
                else if (expiredAccs.Count > 1)
                {
                    var label = DisplayAccountName(expiredAccs[0], vaultShops.Values);
                    OfflineAlertText.Text = snapshot.TotalAlertedShops > 0
                        ? $"「{label}」等 {expiredAccs.Count} 个子账号登录已过期（当前 {snapshot.TotalAlertedShops} 家店铺掉线），请重新登录"
                        : $"「{label}」等 {expiredAccs.Count} 个子账号登录已过期，请重新登录";
                }
                else
                {
                    var firstShop = ShopNameOf(snapshot.LoginExpiredShopIds[0]);
                    OfflineAlertText.Text = snapshot.LoginExpiredShopIds.Count == 1
                        ? $"店铺「{firstShop}」登录已失效，请重新登录"
                        : $"「{firstShop}」等 {snapshot.LoginExpiredShopIds.Count} 家店铺登录已失效，请重新登录";
                }
            }
            else
            {
                OfflineAlertBar.Background = AlertAmberBg;
                OfflineAlertBar.BorderBrush = AlertAmberBorder;
                OfflineAlertIcon.Foreground = AlertAmberIcon;
                OfflineAlertText.Foreground = AlertAmberText;
                OfflineReloginBtn.Visibility = Visibility.Collapsed;
                var firstShop = ShopNameOf(snapshot.SustainedDisconnectedShopIds[0]);
                OfflineAlertText.Text = snapshot.SustainedDisconnectedShopIds.Count == 1
                    ? $"店铺「{firstShop}」已掉线，正在自动重连，请检查网络或重新登录"
                    : $"「{firstShop}」等 {snapshot.SustainedDisconnectedShopIds.Count} 家店铺已掉线，正在自动重连，请检查网络或重新登录";
            }
            OfflineAlertBar.Visibility = Visibility.Visible;
        }
        else
        {
            OfflineAlertBar.Visibility = Visibility.Collapsed;
        }

        if (snapshot.ShouldAlertNow && !loggingIn)
        {
            Log($"掉线提醒触发：{OfflineAlertText.Text}");
            if (settings?.Get("offlineSound", true) == true)
                AlertSound.PlayOfflineAlert(snapshot.HasLoginExpired);
            if (!IsActive) Flash();
        }

        var notOnlineRows = shopRows
            .Where(s => !s.Hidden && states.GetValueOrDefault(s.ShopId) == ShopConnState.Online &&
                        agentStatuses.TryGetValue(s.ShopId, out var ag) && ag is AgentStatus.Rest or AgentStatus.Offline)
            .ToList();
        notOnlineShopIds = notOnlineRows.Select(s => s.ShopId).ToList();
        if (notOnlineRows.Count > 0)
        {
            RestWarnText.Text = notOnlineRows.Count == 1
                ? $"{notOnlineRows[0].ShopName} 处于小休/离线"
                : $"{notOnlineRows[0].ShopName} 等 {notOnlineRows.Count} 家处于小休/离线";
            RestWarnBar.Visibility = Visibility.Visible;
        }
        else
        {
            RestWarnBar.Visibility = Visibility.Collapsed;
        }

        if (totalFlagged > 0)
        {
            MissedWarnText.Text = $"{totalFlagged} 家店有断线核对提示";
            MissedWarnBar.Visibility = Visibility.Visible;
        }
        else
        {
            MissedWarnBar.Visibility = Visibility.Collapsed;
        }

        var attentionShops = waitingShops + flaggedOnly;
        var offline = states.Count(s => s.Value is ShopConnState.Disconnected or ShopConnState.LoginExpired);
        WaitingBadge.Visibility = attentionShops > 0 ? Visibility.Visible : Visibility.Collapsed;
        WaitingBadgeText.Text = attentionShops.ToString();
        OfflineBadge.Visibility = offline > 0 ? Visibility.Visible : Visibility.Collapsed;
        OfflineBadge.Background = snapshot.HasLoginExpired ? AlertRedIcon : DotAmber;
        OfflineBadgeText.Text = offline.ToString();
        lastWaitingBuyers = waitingBuyers;
        UpdateTitle();
        EmptyHint.Text = rows.Count > 0 ? "" : view switch
        {
            NavView.Waiting => shopRows.Count == 0 ? "前往左下角「设置」登录子账号" : "暂无待回复消息",
            NavView.Offline => "全部店铺在线",
            _ => SearchBox.Text.Trim() == "" ? "暂无店铺" : "无匹配结果",
        };
    }

    private void UpdateStatus()
    {
        if (sessions == null || pages == null) return;
        var states = sessions.States;
        var agentStatuses = sessions.AgentStatuses;
        var connCount = states.Count(s => s.Value == ShopConnState.Online);
        var restOrOff = shopRows.Count(s => !s.Hidden && states.GetValueOrDefault(s.ShopId) == ShopConnState.Online &&
            agentStatuses.TryGetValue(s.ShopId, out var ag) && ag is AgentStatus.Rest or AgentStatus.Offline);
        if (lastAlertedOfflineCount > 0 || lastOfflineSnapshot is { ExpiredAccountKeys.Count: > 0 })
        {
            OnlineState.Text = lastAlertedOfflineCount > 0
                ? $"{connCount}/{shopRows.Count} 在线 · {lastAlertedOfflineCount} 掉线"
                : $"{connCount}/{shopRows.Count} 在线 · 登录过期";
            OnlineState.Foreground = AlertRedIcon;
            OnlineState.FontWeight = FontWeights.SemiBold;
            OnlineState.Cursor = Cursors.Hand;
            OnlineState.ToolTip = "点击查看掉线店铺";
        }
        else
        {
            OnlineState.Text = restOrOff > 0
                ? $"{connCount}/{shopRows.Count} 在线 · {restOrOff} 小休"
                : $"{connCount}/{shopRows.Count} 在线";
            OnlineState.Foreground = (Brush)FindResource("Muted");
            OnlineState.FontWeight = FontWeights.Normal;
            OnlineState.Cursor = Cursors.Arrow;
            OnlineState.ToolTip = null;
        }
        ResourceState.Text = $"活跃页面 {pages.Count} / {pages.Limit}";
        ResourceState.ToolTip = cachedMemTip;

        // 进程内存统计移出界面线程，每 30 秒在后台线程异步低频采样一次，彻底消除每 2 秒遍历系统进程导致的界面微卡顿
        var nowTick = Environment.TickCount64;
        if (nowTick - lastMemSampleTick >= 30_000 && Interlocked.CompareExchange(ref samplingMem, 1, 0) == 0)
        {
            lastMemSampleTick = nowTick;
            var pids = pages.BrowserProcessIds().ToArray();
            _ = Task.Run(() =>
            {
                try
                {
                    using var proc = Process.GetCurrentProcess();
                    long total = proc.PrivateMemorySize64;
                    var browsers = 0;
                    foreach (var id in pids)
                    {
                        try { using var p = Process.GetProcessById(id); total += p.PrivateMemorySize64; browsers++; }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                    var tip = $"内存占用约 {total / 1048576.0:N0} MB（浏览器进程 {browsers} 个）";
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        cachedMemTip = tip;
                        if (ResourceState != null) ResourceState.ToolTip = tip;
                    });
                }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref samplingMem, 0); }
            });
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        view = tag switch
        {
            "All" => NavView.All,
            "Groups" => NavView.Groups,
            "Offline" => NavView.Offline,
            "Settings" => NavView.Settings,
            _ => NavView.Waiting,
        };
        ListTitle.Text = view switch
        {
            NavView.Waiting => "有消息",
            NavView.All => "全部店铺",
            NavView.Groups => "分组",
            NavView.Offline => "掉线店铺",
            _ => "全部店铺",
        };
        if (GroupBar == null) return;
        GroupBar.Visibility = view == NavView.Groups ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = view == NavView.Settings ? Visibility.Visible : Visibility.Collapsed;
        // 官方页面是原生浏览器窗口，总是画在 WPF 内容之上；显示设置时必须把页面区隐藏，否则设置被挡住
        PageHost.Visibility = view == NavView.Settings ? Visibility.Collapsed : Visibility.Visible;
        if (view == NavView.Groups) LoadGroups();
        if (view == NavView.Settings)
        {
            RefreshAccounts();
            if (!loading && Environment.TickCount64 - lastUpdateProbeTick >= 60_000)
                _ = ProbeUpdateOnceAsync(manual: false);
        }
        Refresh();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Refresh();
    private void GroupPicker_Changed(object sender, SelectionChangedEventArgs e) => Refresh();

    private string ShopNameOf(string shopId) =>
        shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName is { Length: > 0 } n ? n : shopId;

    private void ViewOffline_Click(object sender, RoutedEventArgs e) => NavOffline.IsChecked = true;

    private void OnlineState_Click(object sender, MouseButtonEventArgs e)
    {
        if (lastAlertedOfflineCount > 0 || lastOfflineSnapshot is { ExpiredAccountKeys.Count: > 0 })
            NavOffline.IsChecked = true;
    }

    private void DismissOfflineAlert_Click(object sender, RoutedEventArgs e)
    {
        if (lastOfflineSnapshot != null) offlineAlerts.Dismiss(lastOfflineSnapshot);
        OfflineAlertBar.Visibility = Visibility.Collapsed;
    }

    private void TestOfflineSound_Click(object sender, RoutedEventArgs e) =>
        AlertSound.PlayOfflineAlert(hasLoginExpired: true);

    private void RestWarn_Click(object sender, MouseButtonEventArgs e) => NavAll.IsChecked = true;

    private async void RestOnline_Click(object sender, RoutedEventArgs e)
    {
        if (notOnlineShopIds.Count > 0)
            await ApplyStatusAsync(notOnlineShopIds.ToList(), AgentStatus.Online, confirm: true);
    }

    private void ShopList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        selectedBeforeMouseDown = ShopList.SelectedItems.Count == 1 && ShopList.SelectedItem is ShopRowViewModel cur ? cur.ShopId : null;

    private async void ShopList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 已选中的店铺再次单击时，SelectionChanged 不会触发，这里补触发以定位新进来的等待买家
        if (refreshing || Keyboard.Modifiers != ModifierKeys.None) return;
        var hit = e.OriginalSource as DependencyObject;
        while (hit != null && hit is not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        if ((hit as ListBoxItem)?.DataContext is ShopRowViewModel vm &&
            selectedBeforeMouseDown == vm.ShopId &&
            ShopList.SelectedItems.Count == 1 && ShopList.SelectedItem == vm)
        {
            await OpenShopAsync(vm.ShopId, vm.Name);
        }
    }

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

    /// <summary>显示该店官方页面，并自动点开等待最久（或指定回退）的买家。</summary>
    private async Task OpenShopAsync(string shopId, string name, string? overrideNick = null, bool recordHistory = true)
    {
        if (pages == null) return;
        if (view == NavView.Settings) NavAll.IsChecked = true;
        openingShop = shopId;
        PageHint.Visibility = Visibility.Collapsed;
        string? nick;
        bool hasWaiting;
        lock (inbox)
        {
            inbox.ClearFlag(shopId);
            nick = !string.IsNullOrEmpty(overrideNick) ? overrideNick : inbox.OldestWaitingNick(shopId);
            hasWaiting = inbox.Get(shopId)?.WaitingBuyers > 0;
        }
        var latestName = shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName;
        if (!string.IsNullOrWhiteSpace(latestName)) name = latestName;
        if (recordHistory)
        {
            recentChats.Visit(shopId, name, nick, DateTimeOffset.Now);
            UpdateBackChatUi();
        }
        var agent = AgentOf(shopId);
        var baseTitle = string.IsNullOrEmpty(agent) ? name : $"{name} · {agent}";
        try
        {
            var core = await pages.ShowAsync(shopId, name);
            if (openingShop != shopId) return;
            var refreshedName = shopRows.FirstOrDefault(s => s.ShopId == shopId)?.ShopName;
            if (!string.IsNullOrWhiteSpace(refreshedName) && refreshedName != name)
            {
                name = refreshedName;
                agent = AgentOf(shopId);
                baseTitle = string.IsNullOrEmpty(agent) ? name : $"{name} · {agent}";
            }
            if (string.IsNullOrEmpty(nick))
            {
                PageState.Text = hasWaiting ? $"{baseTitle} · 请在列表查看新会话" : baseTitle;
                Refresh();
                return;
            }
            var r = await PageActions.OpenConversationAsync(core, nick);
            if (openingShop != shopId) return;
            PageState.Text = r.Ok
                ? $"{baseTitle} · {nick}"
                : $"{baseTitle} · {CopyToClipboard(nick, "已复制昵称")}（Ctrl+F 搜索）";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or TaskCanceledException)
        {
            if (openingShop == shopId) PageState.Text = $"{name} · 加载失败（{ex.Message}）";
        }
        Refresh();
    }

    private void UpdateBackChatUi()
    {
        if (BackChatBtn != null)
        {
            var prev = recentChats.Previous;
            BackChatBtn.IsEnabled = prev != null;
            BackChatBtn.ToolTip = prev != null
                ? $"退回上一个聊天：{prev.DisplayTitle}（快捷键 Alt + ←）"
                : "退回上一个接待的聊天（Alt + ←）";
        }
        if (RecentChatsBtn != null)
        {
            RecentChatsBtn.IsEnabled = recentChats.Count > 0;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.Left || e.Key == Key.Left))
        {
            e.Handled = true;
            _ = StepBackChatAsync();
        }
    }

    private async void BackChat_Click(object sender, RoutedEventArgs e) => await StepBackChatAsync();

    private async Task StepBackChatAsync()
    {
        if (recentChats.StepBack() is not { } target) return;
        UpdateBackChatUi();
        SelectRowSilently(target.ShopId);
        await OpenShopAsync(target.ShopId, target.ShopName, overrideNick: target.BuyerNick, recordHistory: false);
    }

    private void RecentChats_Click(object sender, RoutedEventArgs e)
    {
        var list = recentChats.ListRecent(15);
        if (list.Count == 0 || sender is not UIElement anchor) return;
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        foreach (var (entry, isCurrent) in list)
        {
            var timeStr = entry.At.ToLocalTime().ToString("HH:mm");
            var item = new MenuItem
            {
                Header = $"{entry.DisplayTitle}   ({timeStr})",
                IsChecked = isCurrent,
            };
            var captured = entry;
            item.Click += async (_, _) =>
            {
                SelectRowSilently(captured.ShopId);
                await OpenShopAsync(captured.ShopId, captured.ShopName, overrideNick: captured.BuyerNick, recordHistory: true);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SelectRowSilently(string shopId)
    {
        refreshing = true;
        try
        {
            var vm = rows.FirstOrDefault(r => r.ShopId == shopId);
            ShopList.SelectedItem = vm;
            if (vm != null) ShopList.ScrollIntoView(vm);
        }
        finally
        {
            refreshing = false;
        }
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

    private void ClearMissedFlags_Click(object sender, RoutedEventArgs e)
    {
        int cleared;
        lock (inbox) cleared = inbox.ClearAllFlags();
        if (cleared > 0) Log($"已一键清除 {cleared} 家店铺的「断线重连，请核对」提示");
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
                var acc = vault.Load().Accounts.FirstOrDefault(a => a.Key == record.AccountKey);
                await LoginOrReloginQueueAsync(acc != null ? [acc] : null);
                return;
            }
            await sessions!.RestartAsync(record);
            lock (inbox) inbox.ClearFlag(row.ShopId);
            pages!.Close(row.ShopId);
            PageState.Text = $"{row.ShopName}：已重新登录";
            Refresh();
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
        var targetStatus = tag switch
        {
            "Rest" => AgentStatus.Rest,
            "Offline" => AgentStatus.Offline,
            _ => AgentStatus.Online,
        };
        await ApplyStatusAsync(targets.Select(t => t.ShopId).ToList(), targetStatus, confirm: targets.Count > 1);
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
        OfflineSoundOn.IsChecked = settings.Get("offlineSound", true);
        AutoOnline.IsChecked = settings.Get("autoOnline", true);
        UpdateAiSummary();
        AboutText.Text = $"电潮抖店客服平台  v{version}";
    }

    private void UpdateAiSummary()
    {
        if (AiReplySummary == null || breakReply == null) return;
        AiReplySummary.Text = AiReplyEngine.DescribeCurrentState(breakReply.AiSettings, DateTimeOffset.Now);
    }

    private void ManualRest_Changed(object sender, RoutedEventArgs e)
    {
        if (loading || syncingRestToggle || breakReply == null || ManualRestToggle == null) return;
        breakReply.SetManualRestMode(ManualRestToggle.IsChecked == true);
        UpdateTitle();
        UpdateAiSummary();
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
        settings.Set("offlineSound", OfflineSoundOn.IsChecked == true);
        settings.Set("autoOnline", AutoOnline.IsChecked == true);
    }

    private void AiReply_Click(object sender, RoutedEventArgs e)
    {
        if (breakReply == null) return;
        var w = new AiReplyWindow(breakReply.AiSettings, breakReply.LoadAiKey(), shopRows, breakReply.AiHttp) { Owner = this };
        if (w.ShowDialog() == true && w.Result != null && w.ApiKeyResult != null)
        {
            breakReply.SaveAi(w.Result, w.ApiKeyResult);
            UpdateAiSummary();
        }
    }

    private async void RobotAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) await ApplyRobotAsync(shopRows.Select(s => s.ShopId).ToList(), tag == "open");
    }

    private void RefreshAccounts()
    {
        AccountPanel.Children.Clear();
        vault.PruneEmptyAccounts();
        var ix = vault.Load();
        vaultAccounts = ix.Accounts;
        var states = sessions?.States ?? new Dictionary<string, ShopConnState>();
        var expiredSet = ExpiredAccounts(states).Select(a => a.Key).ToHashSet();

        if (ReloginAllBtn != null)
        {
            if (ix.Accounts.Count == 0)
            {
                ReloginAllBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                ReloginAllBtn.Visibility = Visibility.Visible;
                ReloginAllBtn.Content = expiredSet.Count > 0 ? $"一键重登 ({expiredSet.Count})" : "全部重登";
            }
        }

        if (ix.Accounts.Count == 0)
        {
            AccountPanel.Children.Add(new TextBlock { Text = "暂无已登录子账号", Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0xA2, 0xB3)), FontSize = 12.5 });
            return;
        }
        var ordered = ix.Accounts
            .Select(a => (Account: a, Count: ix.Shops.Count(s => s.AccountKey == a.Key && s.Status == "已登录")))
            .OrderByDescending(x => expiredSet.Contains(x.Account.Key))
            .ThenByDescending(x => x.Count)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var (a, count) = ordered[i];
            var isExp = expiredSet.Contains(a.Key);
            if (i > 0)
                AccountPanel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF7)), Margin = new Thickness(0, 6, 0, 6) });

            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var accCopy = a;
            var key = a.Key;
            var name = DisplayAccountName(a, ix.Shops);

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var remarkBtn = new Button
            {
                Content = "备注",
                Padding = new Thickness(10, 3, 10, 3),
                MinHeight = 28,
                FontSize = 12,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "设置子账号备注名称（方便区分多个客服号）",
            };
            remarkBtn.Click += (_, _) =>
            {
                if (PromptWindow.Ask(this, "子账号备注", $"「{name}」的备注（留空清除）：", accCopy.Remark) is { } rmk)
                {
                    vault.SetAccountRemark(key, rmk);
                    ReloadShops();
                    RefreshAccounts();
                    Refresh();
                }
            };

            var reloginBtn = new Button
            {
                Content = "重登",
                Padding = new Thickness(12, 3, 12, 3),
                MinHeight = 28,
                FontSize = 12,
                ToolTip = a.HasSavedPassword ? "自动填入已保存的邮箱与密码，核对后手动点击登录" : "打开登录页手动登录一次，勾选保存后下次自动填入",
            };
            if (isExp && TryFindResource("AccentButton") is Style accent)
                reloginBtn.Style = accent;
            reloginBtn.Click += async (_, _) => await LoginOrReloginQueueAsync([accCopy]);

            var logoutBtn = new Button { Content = "退出", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 3, 12, 3), MinHeight = 28, FontSize = 12 };
            logoutBtn.Click += async (_, _) => await LogoutAccountAsync(key, name, count);

            rightBtns.Children.Add(remarkBtn);
            rightBtns.Children.Add(reloginBtn);
            rightBtns.Children.Add(logoutBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            row.Children.Add(rightBtns);

            var infoLine = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            infoLine.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)),
                MaxWidth = 280,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            infoLine.Children.Add(new TextBlock
            {
                Text = $"   {count} 家店铺",
                Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85)),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (isExp)
            {
                infoLine.Children.Add(new TextBlock
                {
                    Text = "   · 登录已过期",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else if (a.HasSavedPassword)
            {
                infoLine.Children.Add(new TextBlock
                {
                    Text = "   · 支持一键重登",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            row.Children.Add(infoLine);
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
            recentChats.RemoveShop(id);
            rowById.Remove(id);
        }
        UpdateBackChatUi();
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

    private async void Login_Click(object sender, RoutedEventArgs e) =>
        await LoginOrReloginQueueAsync(null);

    private async void ReloginExpired_Click(object sender, RoutedEventArgs e)
    {
        var states = sessions?.States ?? new Dictionary<string, ShopConnState>();
        var targets = ExpiredAccounts(states);
        if (targets.Count > 0) await LoginOrReloginQueueAsync(targets);
    }

    private async void ReloginAll_Click(object sender, RoutedEventArgs e)
    {
        var states = sessions?.States ?? new Dictionary<string, ShopConnState>();
        var expired = ExpiredAccounts(states);
        var targets = expired.Count > 0 ? expired : vault.Load().Accounts;
        if (targets.Count > 0) await LoginOrReloginQueueAsync(targets);
    }

    private async Task LoginOrReloginQueueAsync(IReadOnlyList<AccountRecord>? queueTargets)
    {
        if (loggingIn || common == null || pages == null) return;
        Microsoft.Web.WebView2.Core.CoreWebView2Environment env;
        try { env = await pages.Environment(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法启动浏览器组件（需要 Microsoft Edge WebView2 运行时）：{ex.Message}", "登录子账号");
            return;
        }

        loggingIn = true;
        LoginButton.IsEnabled = false;
        if (ReloginAllBtn != null) ReloginAllBtn.IsEnabled = false;
        try
        {
            var items = queueTargets ?? [new AccountRecord()];
            var totalSucceededShops = 0;
            var completedAccounts = 0;

            for (var idx = 0; idx < items.Count; idx++)
            {
                var targetAcc = items[idx];
                var isRelogin = queueTargets != null;
                var cred = isRelogin ? vault.LoadCredential(targetAcc.Key) : null;
                var prefillLogin = cred?.LoginId is { Length: > 0 } cl ? cl : targetAcc.LoginId;
                var prefillPwd = cred?.Password ?? "";
                var displayName = isRelogin ? DisplayAccountName(targetAcc, vaultShops.Values) : "";
                var queueHint = isRelogin && items.Count > 1 ? $"({idx + 1}/{items.Count}) {displayName}" : null;

                var dialog = new LoginWindow(
                    env, common.UserAgent,
                    prefillLogin: prefillLogin,
                    prefillPassword: prefillPwd,
                    defaultRememberPwd: true,
                    queueHint: queueHint)
                { Owner = this };

                if (dialog.ShowDialog() != true || dialog.Account == null)
                {
                    if (dialog.Skipped) continue;
                    break;
                }

                var total = dialog.Probe?.Shops.Count(s => s.CanLogin) ?? 0;
                var done = 0;
                LoginState.Text = $"子账号已验证，正在同步名下 {total} 家店铺…";

                var account = dialog.Account;
                var loginId = dialog.CapturedLoginId;
                var result = await Task.Run(() => BatchLogin.RunAsync(vault, account, common.UserAgent, "", _ => true, 20,
                    line =>
                    {
                        Log(line);
                        if (line.StartsWith("  ")) Dispatcher.BeginInvoke(() => LoginState.Text = $"正在登录店铺 {Interlocked.Increment(ref done)}/{total} …");
                    }, stop.Token, loginId: loginId));

                vault.SaveCredential(result.AccountKey, loginId, dialog.RememberPassword ? dialog.CapturedPassword : "");
                relogin?.Invalidate(result.AccountKey);
                vault.PruneEmptyAccounts();

                var failed = result.Shops.Where(s => s.Status != "已登录").ToList();
                LoginState.Text = $"完成：{result.Succeeded}/{result.Attempted} 家成功，用时 {result.Elapsed.TotalSeconds:N1} 秒" +
                    (failed.Count == 0 ? "" : $"；失败 {failed.Count} 家：{string.Join("、", failed.Take(3).Select(s => s.ShopName))}");
                PageState.Text = LoginState.Text;

                shopRepo!.SyncFromVault(vault.Load());
                var refreshedShops = result.Shops.Where(s => s.Status == "已登录").ToList();
                foreach (var s in refreshedShops)
                {
                    if (!string.IsNullOrWhiteSpace(s.ShopName)) authoritativeDoudianNames[s.ShopId] = s.ShopName.Trim();
                    shopRepo.SetAccount(s.ShopId, result.AccountKey);
                    pages?.Close(s.ShopId);
                }
                ReloadShops();
                var hadSessions = sessions != null;
                StartSessions();
                if (hadSessions && sessions != null)
                {
                    foreach (var s in refreshedShops)
                        if (shopRows.FirstOrDefault(r => r.ShopId == s.ShopId) is { } row)
                            await sessions.RestartAsync(ToRecord(row));
                }
                lock (inbox)
                {
                    foreach (var s in refreshedShops) inbox.ClearFlag(s.ShopId);
                }
                totalSucceededShops += result.Succeeded;
                completedAccounts++;
                RefreshAccounts();
                Refresh();
            }

            if (queueTargets is { Count: > 1 } && completedAccounts > 0)
            {
                LoginState.Text = $"批量重登完成：共恢复 {completedAccounts}/{queueTargets.Count} 个子账号、{totalSucceededShops} 家店铺";
                PageState.Text = LoginState.Text;
            }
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
            if (ReloginAllBtn != null) ReloginAllBtn.IsEnabled = true;
        }
    }

    // ───────────── 后台快捷入口 ─────────────

    private void LoadBackOffice()
    {
        var items = new List<string> { "抖店后台" };
        items.AddRange(BackOfficeLinks.Load(settings!).Select(l => l.Name));
        BackOfficePicker.ItemsSource = items;
        BackOfficePicker.SelectedIndex = 0;
    }

    private async void ReloadPage_Click(object sender, RoutedEventArgs e)
    {
        pages?.ReloadCurrent();
        if (pages?.Current is { } curShopId)
            await RefreshSingleShopIdentityAsync(curShopId);
    }

    /// <summary>后台定时与启动后自动向抖店后台同步各子账号名下最新店铺名（每 30 分钟一轮，静默无感）。</summary>
    private async Task SyncShopNamesLoopAsync()
    {
        try { await Task.Delay(TimeSpan.FromSeconds(2), stop.Token); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            await SyncShopNamesFromDoudianAsync();
            try { await Task.Delay(TimeSpan.FromMinutes(30), stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task SyncShopNamesFromDoudianAsync(string? onlyAccountKey = null)
    {
        if (common == null || shopRepo == null) return;
        if (onlyAccountKey == null && Interlocked.CompareExchange(ref syncingShopNames, 1, 0) != 0) return;
        try
        {
            var accountKeys = onlyAccountKey != null
                ? [onlyAccountKey]
                : vault.Load().Accounts.Select(a => a.Key).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();

            var batch = new List<(string ShopId, string ShopName, string Agent)>();
            foreach (var accKey in accountKeys)
            {
                if (stop.IsCancellationRequested) return;
                var jar = vault.LoadAccount(accKey);
                if (jar == null) continue;
                var map = await FeigeCore.Login.ShopLoginClient.FetchShopNamesAsync(jar, common.UserAgent, stop.Token);
                foreach (var (id, sName) in map)
                {
                    authoritativeDoudianNames[id] = sName;
                    batch.Add((id, sName, ""));
                }
            }
            if (batch.Count > 0)
                ApplyExternalShopIdentities(batch, fromAuthoritativeDoudian: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"后台同步店铺名异常：{ex.Message}"); }
        finally
        {
            if (onlyAccountKey == null) Interlocked.Exchange(ref syncingShopNames, 0);
        }
    }

    private async Task RefreshSingleShopIdentityAsync(string shopId)
    {
        try
        {
            var accKey = shopRows.FirstOrDefault(s => s.ShopId == shopId)?.AccountKey;
            if (!string.IsNullOrWhiteSpace(accKey))
                await SyncShopNamesFromDoudianAsync(onlyAccountKey: accKey);
            if (sessions != null)
            {
                var idInfo = await sessions.FetchIdentityAsync(shopId, stop.Token);
                if (idInfo is { } info)
                    ApplyExternalShopIdentities([(shopId, info.ShopName, info.Agent)], fromAuthoritativeDoudian: false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"刷新店铺名称失败（{shopId}）：{ex.Message}"); }
    }

    /// <summary>后台/工作线程统一写入最新店铺名与客服昵称；仅在实际发生变更时通知界面无闪烁刷新。</summary>
    private void ApplyExternalShopIdentities(
        IReadOnlyList<(string ShopId, string ShopName, string Agent)> updates, bool fromAuthoritativeDoudian)
    {
        if (shopRepo == null || updates.Count == 0) return;

        var normalized = new List<(string ShopId, string? ShopName, string? Agent)>(updates.Count);
        foreach (var (id, sName, ag) in updates)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var effectiveName = sName;
            if (fromAuthoritativeDoudian && !string.IsNullOrWhiteSpace(sName))
            {
                authoritativeDoudianNames[id] = sName.Trim();
            }
            else if (!fromAuthoritativeDoudian && authoritativeDoudianNames.TryGetValue(id, out var authName))
            {
                // 若已从抖店后台 getallshop 拿到权威最新店名，防止飞鸽 currentuser 短暂缓存旧店名反向覆盖
                effectiveName = authName;
            }
            normalized.Add((id, effectiveName, ag));
        }
        if (normalized.Count == 0) return;

        var dbChanged = shopRepo.UpdateIdentities(normalized);
        var vaultChanged = vault.UpdateShopIdentities(normalized);
        if (dbChanged.Count == 0 && vaultChanged.Count == 0) return;

        var changedSet = dbChanged.Concat(vaultChanged).ToHashSet(StringComparer.Ordinal);
        _ = Dispatcher.BeginInvoke(() =>
        {
            ReloadShops();
            foreach (var id in changedSet)
            {
                if (shopRows.FirstOrDefault(s => s.ShopId == id) is not { } row) continue;
                Log($"店铺名称已自动同步更新：{row.ShopName}（{id}）");
                pages?.UpdateShopName(id, row.ShopName);
                recentChats.UpdateShopName(id, row.ShopName);
                if (pages?.Current == id || openingShop == id)
                {
                    var baseTitle = string.IsNullOrEmpty(row.Agent) ? row.ShopName : $"{row.ShopName} · {row.Agent}";
                    var curNick = recentChats.Current is { } cur && cur.ShopId == id && !string.IsNullOrEmpty(cur.BuyerNick)
                        ? cur.BuyerNick : "";
                    PageState.Text = curNick != "" ? $"{baseTitle} · {curNick}" : baseTitle;
                }
            }
            UpdateBackChatUi();
            Refresh();
        });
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

    private bool checkingUpdate;
    private long lastUpdateProbeTick = -120_000;
    private string? dismissedUpdateVersion;

    private UpdateService? EnsureUpdater()
    {
        if (updater != null) return updater;
        if (settings == null) return null;
        var manifest = settings.Get("updateManifest", UpdateConfig.ManifestUrl);
        if (string.IsNullOrWhiteSpace(manifest) || !Uri.TryCreate(manifest, UriKind.Absolute, out var url)) return null;
        return updater = new UpdateService(DirectNet.CreateHttpClient(TimeSpan.FromMinutes(10)), url, UpdateConfig.AllowedHosts, version,
            Path.Combine(DataRoot, "updates"), Log);
    }

    private async Task<ReleaseInfo?> ProbeUpdateOnceAsync(bool manual)
    {
        if (checkingUpdate || stop.IsCancellationRequested) return pendingRelease;
        var svc = EnsureUpdater();
        if (svc == null) return null;

        checkingUpdate = true;
        lastUpdateProbeTick = Environment.TickCount64;
        try
        {
            ReleaseInfo? found = null;
            // 先查发布中心（按软件账号和产品返回，管理员在「在线更新」上传）；查不到或出错再查 COS 的 version.json
            if (licenseSession != null)
            {
                if (licenseSession.AccessExpiresAt <= DateTimeOffset.Now.AddMinutes(1)) await EnsureLicenseAsync(interactive: false);
                if (licenseSession != null)
                    found = await svc.CheckReleaseCenterAsync(new Uri(LicenseCenter), licenseSession.AccessToken, LicenseProduct, stop.Token);
            }
            found ??= await svc.CheckAsync(stop.Token);
            pendingRelease = found;

            if (found != null)
            {
                if (manual || found.Required || found.Version != dismissedUpdateVersion)
                {
                    if (manual) dismissedUpdateVersion = null;
                    UpdateText.Text = $"有新版本 {found.Version}：{found.ReleaseNotes}";
                    UpdateLater.Visibility = found.Required ? Visibility.Collapsed : Visibility.Visible;
                    UpdateBar.Visibility = Visibility.Visible;
                }
                if (UpdateCheckStatus != null)
                {
                    UpdateCheckStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
                    UpdateCheckStatus.Text = $"发现新版本 v{found.Version}";
                }
            }
            else if (manual && UpdateCheckStatus != null)
            {
                UpdateCheckStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
                UpdateCheckStatus.Text = $"当前已是最新版本（{DateTime.Now:HH:mm}）";
            }
            return found;
        }
        finally
        {
            checkingUpdate = false;
        }
    }

    private async Task CheckUpdateAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            await ProbeUpdateOnceAsync(manual: false);
            // 每 15 分钟后台自动巡检一次，无需重启软件即可弹出新版升级条
            try { await Task.Delay(TimeSpan.FromMinutes(15), stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (checkingUpdate || UpdateNow.IsEnabled == false) return;
        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = "检查中…";
        UpdateCheckStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85));
        UpdateCheckStatus.Text = "正在检查更新…";
        try
        {
            var found = await ProbeUpdateOnceAsync(manual: true);
            if (found != null)
            {
                var msg = $"发现新版本 v{found.Version}：\n{found.ReleaseNotes}\n\n是否立即下载并安装更新？";
                if (MessageBox.Show(this, msg, "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                {
                    await DownloadAndInstallUpdateAsync();
                }
            }
        }
        finally
        {
            CheckUpdateBtn.Content = "检查更新";
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        dismissedUpdateVersion = pendingRelease?.Version;
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    private async void UpdateNow_Click(object sender, RoutedEventArgs e) => await DownloadAndInstallUpdateAsync();

    private async Task DownloadAndInstallUpdateAsync()
    {
        if (pendingRelease == null || updater == null || !UpdateNow.IsEnabled) return;
        UpdateBar.Visibility = Visibility.Visible;
        UpdateNow.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p =>
            {
                var txt = $"正在下载 {pendingRelease.Version}… {p:P0}";
                UpdateText.Text = txt;
                if (UpdateCheckStatus != null) UpdateCheckStatus.Text = txt;
            });
            var path = await updater.DownloadAsync(pendingRelease, progress, stop.Token);
            Log($"更新包已下载并校验：{pendingRelease.Version}");
            UpdateService.LaunchInstaller(path);
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"更新失败：{ex.Message}");
            UpdateText.Text = $"更新失败（{ex.Message}），稍后会再检查";
            if (UpdateCheckStatus != null) UpdateCheckStatus.Text = $"下载更新失败：{ex.Message}";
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
