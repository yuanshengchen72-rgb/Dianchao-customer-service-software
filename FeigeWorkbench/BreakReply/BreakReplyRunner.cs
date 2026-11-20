using System.Windows.Threading;
using FeigeCore.BreakReply;
using FeigeCore.Inbox;
using FeigeCore.Store;
using FeigeWorkbench.Pages;

namespace FeigeWorkbench.BreakReply;

/// <summary>
/// 休息时间自动回复：每 30 秒按设置开关智能客服；休息时段收到买家消息时，在该店官方页面后台逐条代发固定话术。
/// 只在界面线程使用（<see cref="Classify"/> 除外，可在后台线程调用）。
/// </summary>
internal sealed class BreakReplyRunner
{
    private readonly SettingsRepository settingsRepo;
    private readonly Func<SessionManager?> sessions;
    private readonly PagePool pages;
    private readonly InboxService inbox;
    private readonly Func<string, string> shopName;
    private readonly Action<string> log;
    private readonly BreakReplyPolicy policy = new();
    private readonly Queue<ChatMessageEvent> queue = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly CancellationToken stop;
    private volatile BreakReplySettings current;
    private DateTimeOffset? lastWindow;
    private bool ticking, sending;

    /// <summary>状态文字变化（如「休息中，已自动回复 3 位买家」）。</summary>
    public event Action<string>? Status;
    public int SentThisBreak { get; private set; }

    public BreakReplyRunner(SettingsRepository settingsRepo, Func<SessionManager?> sessions, PagePool pages, InboxService inbox,
        Func<string, string> shopName, Action<string> log, CancellationToken stop)
    {
        this.settingsRepo = settingsRepo;
        this.sessions = sessions;
        this.pages = pages;
        this.inbox = inbox;
        this.shopName = shopName;
        this.log = log;
        this.stop = stop;
        current = settingsRepo.Get(BreakReplySettings.Key, new BreakReplySettings());
        timer.Tick += async (_, _) => await TickAsync();
    }

    public BreakReplySettings Settings => current;

    public void Start()
    {
        timer.Start();
        _ = TickAsync();
    }

    public void Save(BreakReplySettings s)
    {
        settingsRepo.Set(BreakReplySettings.Key, s);
        current = s;
        log($"休息时间自动回复设置：{(s.Enabled ? "开启" : "关闭")}，时段 {s.Periods.Replace("\n", " ").Replace("\r", "")}，{(s.ToggleRobot ? "" : "不")}开关智能客服");
        _ = TickAsync();
    }

    /// <summary>事件泵入库前调用：自己代发的话术推送回来时不算人工回复。</summary>
    public ChatMessageEvent Classify(ChatMessageEvent m) => BreakReplyPolicy.Reclassify(current, m);

    /// <summary>当前是否在休息时段（设置开启时）。</summary>
    public DateTimeOffset? Window(DateTimeOffset now)
    {
        var s = current;
        if (!s.Enabled) return null;
        var (periods, error) = BreakSchedule.Parse(s.Periods);
        return error == null ? BreakSchedule.CurrentStart(periods, now) : null;
    }

    private BreakRobotSwitcher? switcher;
    private SessionManager? switcherFor;

    private BreakRobotSwitcher? Switcher()
    {
        if (sessions() is not { } sm) return null;
        if (switcher != null && switcherFor == sm) return switcher;
        switcherFor = sm;
        return switcher = new BreakRobotSwitcher(sm,
            () => settingsRepo.Get(BreakRobotSwitcher.StoreKey, new Dictionary<string, string[]>()),
            d => settingsRepo.Set(BreakRobotSwitcher.StoreKey, d), log);
    }

    /// <summary>手动开启/关闭一家店的平台智能客服（批量操作用）。</summary>
    public Task<StatusResult> SetRobotAsync(string shopId, bool open) =>
        Switcher() is { } sw ? sw.SetAsync(shopId, open, stop) : Task.FromResult(new StatusResult(false, "店铺还没有连接"));

    private async Task TickAsync()
    {
        if (ticking) return;
        ticking = true;
        try
        {
            var window = Window(DateTimeOffset.Now);
            if (window != lastWindow)
            {
                lastWindow = window;
                SentThisBreak = 0;
                switcher?.ResetChecked();
                if (window != null) log($"进入休息时间（{window:HH:mm} 开始），开始自动回复");
                else log("休息时间结束");
            }
            if (Switcher() is { } sw)
            {
                if (window != null && current.ToggleRobot && sessions() is { } sm)
                    await sw.CloseAsync(sm.States.Where(kv => kv.Value == ShopConnState.Online).Select(kv => kv.Key).ToList(), stop);
                else if (sw.HasPending)
                    await sw.RestoreAsync(stop);
            }
            ReportStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log($"休息时间检查出错：{ex.Message}"); }
        finally { ticking = false; }
    }

    private void ReportStatus() =>
        Status?.Invoke(lastWindow != null ? $"休息时间自动回复中 · 已回复 {SentThisBreak} 位买家" + (queue.Count > 0 ? $"，排队 {queue.Count}" : "") : "");

    /// <summary>新收到的买家消息（界面线程）。</summary>
    public void OnBuyers(IReadOnlyList<ChatMessageEvent> buyers)
    {
        var now = DateTimeOffset.Now;
        foreach (var m in buyers)
            if (policy.ShouldReply(current, m, now)) queue.Enqueue(m);
        if (queue.Count > 0 && !sending) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        sending = true;
        try
        {
            while (queue.Count > 0 && !stop.IsCancellationRequested)
            {
                var m = queue.Dequeue();
                ReportStatus();
                var s = current;
                if (Window(DateTimeOffset.Now) == null) continue; // 排队期间休息已结束
                var name = shopName(m.ShopId);
                string? nick = m.Nickname;
                if (nick == "") lock (inbox) nick = inbox.NickOf(m.ShopId, m.Conversation);
                if (string.IsNullOrEmpty(nick))
                {
                    log($"自动回复跳过（{name}）：消息里没有买家昵称");
                    policy.Forget(s, m, DateTimeOffset.Now);
                    continue;
                }
                try
                {
                    var core = await pages.EnsureAsync(m.ShopId, name);
                    var r = await PageActions.OpenConversationAsync(core, nick);
                    if (r.Ok) r = await PageActions.FillAndSendAsync(core, s.Text.Trim());
                    if (r.Ok)
                    {
                        SentThisBreak++;
                        log($"自动回复已发送（{name} · 会话 {m.Conversation}）");
                    }
                    else
                    {
                        policy.Forget(s, m, DateTimeOffset.Now);
                        log($"自动回复失败（{name} · 会话 {m.Conversation}）：{r.Message}");
                    }
                }
                catch (Exception ex)
                {
                    policy.Forget(s, m, DateTimeOffset.Now);
                    log($"自动回复失败（{name} · 会话 {m.Conversation}）：{ex.Message}");
                }
            }
        }
        finally
        {
            sending = false;
            ReportStatus();
        }
    }
}
