using System.Net.Http;
using System.Windows.Threading;
using FeigeCore.AiReply;
using FeigeCore.BreakReply;
using FeigeCore.Inbox;
using FeigeCore.Store;
using FeigeWorkbench.Pages;
using Microsoft.Web.WebView2.Core;

namespace FeigeWorkbench.BreakReply;

/// <summary>
/// 统一自动回复、AI 智能客服与客服休息值守调度器：
/// 1. 在岗时段：精准红线转人工 → 特殊消息引导 → 关键词规则秒回 → AI 智能解答；
/// 2. 客服休息时段：问候/找人直接发休息话术（不谎称在岗），售前具体问题由关键词+AI接棒促单（或纯休息留言模式），超纲/售后无缝发休息话术；
/// 3. 转人工等待期间绝不“永久装死”：跨入休息时段自动补发休息话术，买家超时催问（如“人呢/人工”）礼貌补安抚并响铃提醒。
/// </summary>
internal sealed class BreakReplyRunner
{
    private static readonly TimeSpan DebounceQuiet = TimeSpan.FromSeconds(2.8);
    private static readonly TimeSpan GoodsCardDebounceQuiet = TimeSpan.FromSeconds(4.2);
    private static readonly TimeSpan DebounceMaxWait = TimeSpan.FromSeconds(6.5);
    private static readonly TimeSpan UrgingFollowUpCooldown = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan NormalFollowUpCooldown = TimeSpan.FromSeconds(120);
    private const int MaxHandoffFollowUps = 2;

    private sealed class DebounceBatch(ChatMessageEvent first, DateTimeOffset now)
    {
        public DateTimeOffset FirstAt { get; } = now;
        public DateTimeOffset LastAt { get; set; } = now;
        public ChatMessageEvent Latest { get; set; } = first;
        public List<string> BuyerTexts { get; } = [EffectiveBuyerText(first)];
    }

    private sealed class HandoffState
    {
        public DateTimeOffset LastComfortAt { get; set; }
        public bool LastWasRest { get; set; }
        public string LastText { get; set; } = "";
        public int FollowUpCount { get; set; }
    }

    private sealed record WorkItem(ChatMessageEvent Latest, IReadOnlyList<string> BuyerTexts);

    private readonly SettingsRepository settingsRepo;
    private readonly MessageRepository msgRepo;
    private readonly AiKeyStore aiKeys;
    private readonly HttpClient aiHttp;
    private readonly Func<SessionManager?> sessions;
    private readonly PagePool pages;
    private readonly InboxService inbox;
    private readonly Func<string, string> shopName;
    private readonly Func<bool> licenseValid;
    private readonly Action<string> log;
    private readonly Dispatcher dispatcher;
    private readonly CancellationToken stop;

    private readonly Queue<WorkItem> queue = new();
    private readonly HashSet<(string, string)> queued = [];
    private readonly Dictionary<(string ShopId, string ConvId), DebounceBatch> debouncing = [];
    private readonly Dictionary<(string ShopId, string ConvId), HandoffState> handoffStates = [];
    private readonly Dictionary<(string ShopId, string ConvId), (string Text, DateTimeOffset At)> recentRestGreetings = [];
    private readonly Dictionary<(string ShopId, string ConvId), int> consecutiveCount = [];
    private readonly Dictionary<(string ShopId, string ConvId), DateTimeOffset> lastHistoryPulled = [];

    private readonly object sentLock = new();
    private readonly Dictionary<(string ShopId, string ConvId), List<(string Text, DateTimeOffset At)>> recentSent = [];

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer debounceTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private volatile BreakReplySettings legacyBreak;
    private volatile AiReplySettings aiCurrent;
    private volatile string cachedApiKey;
    private bool lastActive;
    private bool lastInRest;
    private bool ticking, sending;
    private BreakRobotSwitcher? switcher;
    private SessionManager? switcherFor;

    /// <summary>状态栏/按钮提示说明；状态变化时通知主窗口刷新按钮与设置摘要。</summary>
    public event Action<string>? Status;
    /// <summary>转人工等待期间买家再次发消息催促时触发，提醒人工优先处理。</summary>
    public event Action? UrgentAlert;
    /// <summary>检测到真人客服回复某会话时在界面线程触发（shopId, convId），供最近接待历史补全买家昵称。</summary>
    public event Action<string, string>? HumanReplied;
    public int RuleSentCount { get; private set; }
    public int AiSentCount { get; private set; }
    public int HandoffCount => handoffStates.Count;
    public bool IsActiveNow => lastActive;
    public bool IsInRestNow => lastInRest;

    public BreakReplyRunner(SettingsRepository settingsRepo, MessageRepository msgRepo, AiKeyStore aiKeys, HttpClient aiHttp,
        Func<SessionManager?> sessions, PagePool pages, InboxService inbox, Func<string, string> shopName,
        Func<bool> licenseValid, Action<string> log, Dispatcher dispatcher, CancellationToken stop)
    {
        this.settingsRepo = settingsRepo;
        this.msgRepo = msgRepo;
        this.aiKeys = aiKeys;
        this.aiHttp = aiHttp;
        this.sessions = sessions;
        this.pages = pages;
        this.inbox = inbox;
        this.shopName = shopName;
        this.licenseValid = licenseValid;
        this.log = log;
        this.dispatcher = dispatcher;
        this.stop = stop;

        cachedApiKey = aiKeys.Load();
        legacyBreak = settingsRepo.Get(BreakReplySettings.Key, new BreakReplySettings());
        var loadedAi = settingsRepo.Get(AiReplySettings.Key, new AiReplySettings());
        var migrated = AiReplySettings.MigrateIfNeeded(loadedAi, legacyBreak, cachedApiKey != "");
        aiCurrent = migrated;
        if (!ReferenceEquals(migrated, loadedAi))
        {
            settingsRepo.Set(AiReplySettings.Key, migrated);
            if (legacyBreak.Enabled)
            {
                legacyBreak = legacyBreak with { Enabled = false };
                settingsRepo.Set(BreakReplySettings.Key, legacyBreak);
            }
        }

        timer.Tick += async (_, _) => await TickAsync();
        debounceTimer.Tick += (_, _) => FlushDebounced(DateTimeOffset.Now);
    }

    public AiReplySettings AiSettings => aiCurrent;
    public HttpClient AiHttp => aiHttp;
    public MessageRepository Messages => msgRepo;
    public string LoadAiKey() => cachedApiKey;

    public void Start()
    {
        timer.Start();
        _ = TickAsync();
    }

    public void SaveAi(AiReplySettings s, string apiKey)
    {
        aiKeys.Save(apiKey);
        cachedApiKey = apiKey.Trim();
        var keepManualRest = s.Enabled ? s.ManualRestMode : false;
        var normalized = s with { SchemaVersion = 3, ManualRestMode = keepManualRest };
        settingsRepo.Set(AiReplySettings.Key, normalized);
        aiCurrent = normalized;
        if (legacyBreak.Enabled)
        {
            legacyBreak = legacyBreak with { Enabled = false };
            settingsRepo.Set(BreakReplySettings.Key, legacyBreak);
        }
        if (normalized.PureAiMode)
        {
            handoffStates.Clear();
            consecutiveCount.Clear();
        }
        var mode = normalized.AllDay ? "全天启用（休息时段自动切休息话术）" : $"仅休息时段（{string.Join(" ", normalized.Periods.Split('\n').Select(l => l.Trim()))}）";
        var engineMode = normalized.PureAiMode
            ? $"纯 AI 全程接管（{normalized.Model}）"
            : $"规则 {(normalized.EnableKeywordRules ? normalized.EffectiveKeywordRules().Count.ToString() : "已关")} 条，AI 兜底：{(normalized.UseAiFallback ? normalized.Model : "关闭")}";
        log($"自动回复/AI 设置已保存：{(normalized.Enabled ? "开启" : "关闭")}，时段：{mode}，策略：{engineMode}");
        _ = TickAsync();
    }

    /// <summary>一键切换「临时休息值守」模式。</summary>
    public void SetManualRestMode(bool manualRest)
    {
        var updated = aiCurrent with { SchemaVersion = 3, ManualRestMode = manualRest };
        settingsRepo.Set(AiReplySettings.Key, updated);
        aiCurrent = updated;
        log(manualRest ? "已开启「临时休息值守」：当前按客服休息话术接待" : "已退出「临时休息值守」：恢复常规排班计划");
        _ = TickAsync();
    }

    /// <summary>
    /// 事件泵入库前调用（后台线程）：
    /// 1. 本软件页面代发的消息（关键词回复、特殊规则、AI 回复、在岗/休息安抚语）一律改为 Automatic，保留左侧红标；
    /// 2. 若确认是真人客服回复，通知界面线程解除该会话的自动回复暂停与连续次数计数。
    /// </summary>
    public ChatMessageEvent Classify(ChatMessageEvent m)
    {
        if (m.Sender != SenderKind.HumanAgent) return m;

        var now = DateTimeOffset.Now;
        lock (sentLock)
        {
            if (recentSent.TryGetValue((m.ShopId, m.Conversation), out var list))
            {
                var maxWindow = m.Preview == "[表情]" ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(8);
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (now - list[i].At <= maxWindow &&
                        BreakReplyPolicy.MatchesReplyText(list[i].Text, m.Preview))
                    {
                        return m with { Sender = SenderKind.Automatic };
                    }
                }
            }
        }

        var shopId = m.ShopId;
        var convId = m.Conversation;
        var repliedAt = m.At;
        _ = dispatcher.BeginInvoke(() => OnHumanReply(shopId, convId, repliedAt));
        return m;
    }

    private void OnHumanReply(string shopId, string convId, DateTimeOffset repliedAt)
    {
        var key = (shopId, convId);
        // 仅当人工回复不早于当前待回复的买家消息时才取消本轮防抖，防止 301 补拉历史人工记录误取消买家刚发的新问题
        if (debouncing.TryGetValue(key, out var batch) && repliedAt < batch.Latest.At)
            return;
        debouncing.Remove(key);
        handoffStates.Remove(key);
        recentRestGreetings.Remove(key);
        consecutiveCount.Remove(key);
        if (debouncing.Count == 0) debounceTimer.Stop();
        ReportStatus();
        if (DateTimeOffset.Now - repliedAt <= TimeSpan.FromMinutes(2))
            HumanReplied?.Invoke(shopId, convId);
    }

    private void RegisterOwnSent(string shopId, string convId, string text)
    {
        var now = DateTimeOffset.Now;
        lock (sentLock)
        {
            if (!recentSent.TryGetValue((shopId, convId), out var list))
                recentSent[(shopId, convId)] = list = [];
            list.RemoveAll(x => now - x.At > TimeSpan.FromMinutes(10));
            list.Add((text, now));
        }
    }

    private BreakRobotSwitcher? Switcher()
    {
        if (sessions() is not { } sm) return null;
        if (switcher != null && switcherFor == sm) return switcher;
        switcherFor = sm;
        return switcher = new BreakRobotSwitcher(sm,
            () => settingsRepo.Get(BreakRobotSwitcher.StoreKey, new Dictionary<string, string[]>()),
            d => settingsRepo.Set(BreakRobotSwitcher.StoreKey, d), log);
    }

    /// <summary>手动开启/关闭一家店的官方智能客服。</summary>
    public Task<StatusResult> SetRobotAsync(string shopId, bool open) =>
        Switcher() is { } sw ? sw.SetAsync(shopId, open, stop) : Task.FromResult(new StatusResult(false, "店铺还没有连接"));

    private async Task TickAsync()
    {
        if (ticking) return;
        ticking = true;
        try
        {
            var now = DateTimeOffset.Now;
            var cfg = aiCurrent;
            var activeNow = AiReplyEngine.IsActiveNow(cfg, now);
            var restNow = AiReplyEngine.IsInRestPeriod(cfg, now);

            if (activeNow != lastActive || (activeNow && restNow != lastInRest))
            {
                if (activeNow && !lastActive)
                {
                    RuleSentCount = 0;
                    AiSentCount = 0;
                }
                lastActive = activeNow;
                lastInRest = restNow;
                log(activeNow
                    ? $"自动回复/AI 值守中（当前时段：{(restNow ? "客服休息时段" : "在岗辅助时段")}）"
                    : "自动回复/AI 已退出生效时段（当前为纯人工接待）");
            }

            if (Switcher() is { HasPending: true } sw) await sw.RestoreAsync(stop);
            foreach (var k in recentRestGreetings.Where(kv => now - kv.Value.At > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
                recentRestGreetings.Remove(k);
            foreach (var k in lastHistoryPulled.Where(kv => now - kv.Value > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
                lastHistoryPulled.Remove(k);
            foreach (var k in handoffStates.Where(kv => now - kv.Value.LastComfortAt > TimeSpan.FromHours(6)).Select(kv => kv.Key).ToList())
                handoffStates.Remove(k);
            lock (sentLock)
            {
                foreach (var key in recentSent.Keys.ToList())
                {
                    recentSent[key].RemoveAll(x => now - x.At > TimeSpan.FromMinutes(10));
                    if (recentSent[key].Count == 0) recentSent.Remove(key);
                }
            }
            ReportStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log($"自动回复巡检出错：{ex.Message}"); }
        finally { ticking = false; }
    }

    private void ReportStatus()
    {
        if (!lastActive)
        {
            Status?.Invoke("");
            return;
        }
        var waitingCount = queue.Count + debouncing.Count;
        var stage = lastInRest ? "休息值守中" : "自动辅助中";
        var handoffNote = HandoffCount > 0 ? $" · 待人工 {HandoffCount}" : "";
        var queueNote = waitingCount > 0 ? $" · 排队 {waitingCount}" : "";
        Status?.Invoke($"{stage} · 规则回 {RuleSentCount} / AI回 {AiSentCount}{handoffNote}{queueNote}");
    }

    private static string EffectiveBuyerText(ChatMessageEvent m) =>
        m.GoodsTitle != "" && m.Preview == "[商品卡片]" ? $"[商品卡片：{m.GoodsTitle}]" : m.Preview;

    private static bool CanFollowUpHandoff(HandoffState hs, IEnumerable<string> buyerTexts, bool restNow, DateTimeOffset now)
    {
        // 若挂起发生在在岗时段、但当前已经进入客服休息时段，立即允许补发一次客服休息话术告知买家
        if (restNow && !hs.LastWasRest) return true;
        if (hs.FollowUpCount >= MaxHandoffFollowUps) return false;

        var elapsed = now - hs.LastComfortAt;
        var isUrging = buyerTexts.Any(KeywordRuleEngine.IsUrgingMessage);
        return elapsed >= (isUrging ? UrgingFollowUpCooldown : NormalFollowUpCooldown);
    }

    /// <summary>新收到的买家消息（界面线程）。</summary>
    public void OnBuyers(IReadOnlyList<ChatMessageEvent> buyers)
    {
        if (!licenseValid()) return;
        var now = DateTimeOffset.Now;
        var cfg = aiCurrent;
        if (!AiReplyEngine.IsActiveNow(cfg, now)) return;
        var restNow = AiReplyEngine.IsInRestPeriod(cfg, now);

        foreach (var m in buyers)
        {
            if (m.Sender != SenderKind.Buyer) continue;
            if (now - m.At > AiReplyEngine.MaxMessageAge) continue;

            var key = (m.ShopId, m.Conversation);
            var text = EffectiveBuyerText(m);
            if (!cfg.PureAiMode)
            {
                if (handoffStates.TryGetValue(key, out var hs))
                {
                    if (!CanFollowUpHandoff(hs, [text], restNow, now)) continue;
                }
                else if (consecutiveCount.GetValueOrDefault(key) >= Math.Max(1, cfg.MaxConsecutiveReplies))
                {
                    continue;
                }
            }

            if (debouncing.TryGetValue(key, out var batch))
            {
                batch.LastAt = now;
                batch.Latest = m;
                batch.BuyerTexts.Add(text);
            }
            else
            {
                debouncing[key] = new DebounceBatch(m, now);
            }
            if (!debounceTimer.IsEnabled) debounceTimer.Start();
        }

        ReportStatus();
    }

    private static bool IsOnlyGoodsCard(IReadOnlyList<string> texts) =>
        texts.Count > 0 && texts.All(t => t == "[商品卡片]" || t.StartsWith("[商品卡片：", StringComparison.Ordinal));

    private void FlushDebounced(DateTimeOffset now)
    {
        if (debouncing.Count == 0) { debounceTimer.Stop(); return; }
        var readyKeys = debouncing
            .Where(kv =>
            {
                var quiet = IsOnlyGoodsCard(kv.Value.BuyerTexts) ? GoodsCardDebounceQuiet : DebounceQuiet;
                return now - kv.Value.LastAt >= quiet || now - kv.Value.FirstAt >= DebounceMaxWait;
            })
            .Select(kv => kv.Key)
            .ToList();
        if (readyKeys.Count == 0) return;

        foreach (var key in readyKeys)
        {
            if (queued.Contains(key)) continue;
            var batch = debouncing[key];
            debouncing.Remove(key);
            queued.Add(key);
            queue.Enqueue(new WorkItem(batch.Latest, batch.BuyerTexts));
        }
        if (debouncing.Count == 0) debounceTimer.Stop();
        ReportStatus();
        if (queue.Count > 0 && !sending) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        sending = true;
        try
        {
            while (queue.Count > 0 && !stop.IsCancellationRequested)
            {
                var item = queue.Dequeue();
                var m = item.Latest;
                var key = (m.ShopId, m.Conversation);
                try
                {
                    ReportStatus();
                    await ProcessItemAsync(item);
                }
                finally
                {
                    queued.Remove(key);
                    ReportStatus();
                }
            }
        }
        finally
        {
            sending = false;
            ReportStatus();
        }
    }

    private WorkItem AbsorbPendingForConversation((string ShopId, string ConvId) key, WorkItem current)
    {
        if (!debouncing.TryGetValue(key, out var extra)) return current;
        debouncing.Remove(key);
        if (debouncing.Count == 0) debounceTimer.Stop();
        var merged = new List<string>(current.BuyerTexts.Count + extra.BuyerTexts.Count);
        merged.AddRange(current.BuyerTexts);
        merged.AddRange(extra.BuyerTexts);
        return new WorkItem(extra.Latest, merged);
    }

    private string SelectHandoffComfortText(AiReplySettings cfg, (string ShopId, string ConvId) key, bool restNow, DateTimeOffset now, HandoffState? existing)
    {
        if (!cfg.SendHandoffComfort) return "";

        var avoid = existing?.LastText;
        if (restNow && avoid == null && recentRestGreetings.TryGetValue(key, out var rg) && now - rg.At < TimeSpan.FromSeconds(90))
            avoid = rg.Text;

        var picked = AiReplyEngine.PickComfortText(cfg, now, avoidPrevious: avoid);
        if (picked == "") return "";

        // 若同一休息会话 90 秒内刚发过完整休息问候语、紧接着买家提了售后诉求且休息话术只有单句，改发简短留言确认避免机械复读
        if (existing == null && restNow && avoid != null && string.Equals(picked, avoid, StringComparison.Ordinal))
            return "亲，您的问题已为您标红留言记录，客服上班后会第一时间优先为您处理哈~";

        // 在岗时段买家超时催问（如“人呢/人工”）且在岗话术只有单句时，改用致歉加急话术避免原话复读
        if (existing != null && !restNow && existing.LastWasRest == false && string.Equals(picked, existing.LastText, StringComparison.Ordinal))
            return "亲实在抱歉让您久等啦，人工客服正在加急核实中，马上就来回复您哈~";

        return picked;
    }

    private async Task RecordAndSendHandoffAsync(
        AiReplySettings cfg, (string ShopId, string ConvId) key, CoreWebView2 core,
        string name, string nick, bool restNow, string logReason, string sendTag)
    {
        var now = DateTimeOffset.Now;
        handoffStates.TryGetValue(key, out var existing);
        var crossedIntoRest = existing != null && restNow && !existing.LastWasRest;
        var comfort = SelectHandoffComfortText(cfg, key, restNow, now, existing);

        var state = existing ?? new HandoffState();
        state.LastComfortAt = now;
        state.LastWasRest = restNow;
        if (comfort != "") state.LastText = comfort;
        if (existing != null && !crossedIntoRest) state.FollowUpCount++;
        handoffStates[key] = state;

        log($"{logReason}（{name} · 会话 {key.ConvId}）");
        if (comfort != "")
            await SendViaCoreAsync(core, key.ShopId, name, key.ConvId, nick, comfort, sendTag, restNow);
        if (existing != null)
            UrgentAlert?.Invoke();
    }

    private async Task ProcessItemAsync(WorkItem item)
    {
        var m = item.Latest;
        var key = (m.ShopId, m.Conversation);
        var now = DateTimeOffset.Now;
        var cfg = aiCurrent;
        if (!AiReplyEngine.IsActiveNow(cfg, now) || now - m.At > AiReplyEngine.MaxMessageAge) return;

        var (stillWaiting, nick) = ResolveWaitingBuyer(m);
        if (!stillWaiting) return;
        var name = shopName(m.ShopId);
        if (string.IsNullOrEmpty(nick))
        {
            // 商品卡片推送帧不含买家昵称，稍等 301 只读补拉回前序进店帧昵称后再核对一次
            try { await Task.Delay(TimeSpan.FromMilliseconds(1200), stop); } catch (OperationCanceledException) { return; }
            (stillWaiting, nick) = ResolveWaitingBuyer(m);
            if (!stillWaiting) return;
        }
        if (string.IsNullOrEmpty(nick))
        {
            log($"自动回复跳过（{name}）：消息里没有买家昵称");
            return;
        }

        // 先确保店铺官方页面就绪，再吸收等待打开页面期间该买家追发的新消息，彻底消除首次开页导致的连回两条
        CoreWebView2 core;
        try
        {
            core = await pages.EnsureAsync(m.ShopId, name);
        }
        catch (Exception ex)
        {
            log($"打开页面失败，跳过自动回复（{name} · 会话 {m.Conversation}）：{ex.Message}");
            return;
        }

        item = AbsorbPendingForConversation(key, item);
        m = item.Latest;
        now = DateTimeOffset.Now;
        cfg = aiCurrent;
        if (!AiReplyEngine.IsActiveNow(cfg, now)) return;
        var restNow = AiReplyEngine.IsInRestPeriod(cfg, now);

        (stillWaiting, nick) = ResolveWaitingBuyer(m);
        if (!stillWaiting || string.IsNullOrEmpty(nick)) return;

        // 已处于待人工接手状态（纯 AI 全程模式下永不挂起冻结）：仅在跨入休息时段或买家等待超时催促时礼貌补发一次话术
        if (!cfg.PureAiMode && handoffStates.TryGetValue(key, out var pausedState))
        {
            if (!CanFollowUpHandoff(pausedState, item.BuyerTexts, restNow, now)) return;
            var tag = restNow ? "休息时段跟进告知" : "超时催促加急安抚";
            await RecordAndSendHandoffAsync(cfg, key, core, name, nick, restNow, $"买家继续催问，执行{tag}", tag);
            return;
        }

        var remergedAfterAi = false;
    EvaluateAgain:
        // ── 第 1～3 步：本地红线拦截 + 特殊消息规则 + 休息问候衔接 + 自定义关键词表 ──
        var decision = KeywordRuleEngine.EvaluatePipeline(cfg, m.ShopId, name, item.BuyerTexts, inRestPeriod: restNow);
        switch (decision.Kind)
        {
            case LocalRuleKind.WaitMoreInput:
                return;

            case LocalRuleKind.Handoff:
                await RecordAndSendHandoffAsync(cfg, key, core, name, nick, restNow,
                    $"触发转人工/休息留言（{decision.MatchedSource}）", restNow ? "休息留言" : "转人工安抚");
                return;

            case LocalRuleKind.DirectReply:
            {
                if (await SendViaCoreAsync(core, m.ShopId, name, m.Conversation, nick, decision.ReplyText, decision.MatchedSource, restNow))
                {
                    RuleSentCount++;
                    consecutiveCount[key] = consecutiveCount.GetValueOrDefault(key) + 1;
                    if (restNow && decision.MatchedSource.Contains("休息"))
                        recentRestGreetings[key] = (decision.ReplyText, DateTimeOffset.Now);
                }
                return;
            }
        }

        // ── 第 4 步：未命中任何本地规则 → AI 智能回复兜底 或 未匹配等待话术 ──
        var apiKey = cachedApiKey;
        if ((cfg.UseAiFallback || cfg.PureAiMode) && apiKey != "")
        {
            await EnsureFreshHistoryAsync(m);
            var (waitingAfterPull, nickAfterPull) = ResolveWaitingBuyer(m);
            if (!waitingAfterPull) return;
            if (!string.IsNullOrEmpty(nickAfterPull)) nick = nickAfterPull;

            var history = msgRepo.Recent(m.ShopId, m.Conversation);
            var promptMsgs = AiReplyEngine.BuildMessages(cfg, m.ShopId, name, history, item.BuyerTexts, inRestPeriod: restNow);
            var call = await AiChatClient.CompleteAsync(aiHttp, cfg.BaseUrl, apiKey, cfg.Model, promptMsgs, stop);

            // 调用模型期间若真人已经回复或手动标为已处理，立即放弃代发，绝不顶撞人工回复
            var (waitingAfterCall, latestNick) = ResolveWaitingBuyer(m);
            if (!waitingAfterCall) return;
            if (!string.IsNullOrEmpty(latestNick)) nick = latestNick;

            // 若在 1～2 秒 AI 推理期间买家又追发了一句补充问题，吸收合并后重算一次，确保只发一条完整回复
            if (!remergedAfterAi && debouncing.ContainsKey(key))
            {
                remergedAfterAi = true;
                item = AbsorbPendingForConversation(key, item);
                m = item.Latest;
                restNow = AiReplyEngine.IsInRestPeriod(cfg, DateTimeOffset.Now);
                goto EvaluateAgain;
            }

            if (!call.Ok)
            {
                log($"AI 调用失败（{name} · 会话 {m.Conversation}）：{call.Error}");
                if (cfg.PureAiMode)
                {
                    var fallback = SelectHandoffComfortText(cfg, key, restNow, DateTimeOffset.Now, null);
                    if (fallback != "")
                        await SendViaCoreAsync(core, m.ShopId, name, m.Conversation, nick, fallback, "AI 异常临时安抚", restNow);
                }
                else if (cfg.SendUnmatchedFallback || (restNow && cfg.SendHandoffComfort))
                {
                    await RecordAndSendHandoffAsync(cfg, key, core, name, nick, restNow,
                        "AI 接口异常降级转人工", restNow ? "休息留言" : "AI 异常降级安抚");
                }
                return;
            }

            var parsed = AiReplyEngine.ParseReply(call.Reply, allowHandoff: !cfg.PureAiMode);
            if (parsed.IsHandoff)
            {
                if (cfg.PureAiMode)
                {
                    var fallback = SelectHandoffComfortText(cfg, key, restNow, DateTimeOffset.Now, null);
                    if (fallback == "") fallback = restNow ? "亲实在抱歉让您久等啦，当前客服已休息，您的留言已优先记录，上班后第一时间为您处理哈~" : "亲别着急，您的情况已经帮您详细记录好啦，马上为您核实跟进哈~";
                    if (await SendViaCoreAsync(core, m.ShopId, name, m.Conversation, nick, fallback, "纯AI安抚", restNow))
                        AiSentCount++;
                    return;
                }
                await RecordAndSendHandoffAsync(cfg, key, core, name, nick, restNow,
                    $"AI 判定转人工（耗时 {call.Elapsed.TotalSeconds:N1}s）", restNow ? "休息留言" : "AI 转人工安抚");
                return;
            }

            if (await SendViaCoreAsync(core, m.ShopId, name, m.Conversation, nick, parsed.Text, "AI 回复", restNow))
            {
                AiSentCount++;
                consecutiveCount[key] = consecutiveCount.GetValueOrDefault(key) + 1;
            }
            return;
        }

        // 未开启 AI（或未填 API Key）：在岗按 SendUnmatchedFallback 控制；休息时段只要开着安抚话术即必发休息留言防漏回判责
        if (cfg.SendUnmatchedFallback || (restNow && cfg.SendHandoffComfort))
        {
            await RecordAndSendHandoffAsync(cfg, key, core, name, nick, restNow,
                "未匹配规则发送等待话术", restNow ? "休息留言" : "未匹配等待话术");
            RuleSentCount++;
        }
    }

    private async Task EnsureFreshHistoryAsync(ChatMessageEvent m)
    {
        var key = (m.ShopId, m.Conversation);
        var now = DateTimeOffset.Now;
        if (lastHistoryPulled.TryGetValue(key, out var prevAt) && now - prevAt < TimeSpan.FromSeconds(25))
            return;

        var ticket = m.Ticket;
        if (string.IsNullOrEmpty(ticket))
        {
            lock (inbox) ticket = inbox.TicketOf(m.ShopId, m.Conversation) ?? "";
        }
        if (string.IsNullOrEmpty(ticket) || sessions() is not { } mgr) return;

        var pulled = await mgr.PullConversationHistoryAsync(m.ShopId, m.Conversation, ticket, stop);
        if (pulled)
        {
            lastHistoryPulled[key] = DateTimeOffset.Now;
            // 等待事件泵（200ms 批窗口）把刚拉到的完整历史消息写入 SQLite，保证随后 msgRepo.Recent 读到最新记录
            try { await Task.Delay(260, stop); } catch (OperationCanceledException) { }
        }
    }

    private (bool StillWaiting, string? Nick) ResolveWaitingBuyer(ChatMessageEvent m)
    {
        lock (inbox)
        {
            if (!inbox.IsConversationWaiting(m.ShopId, m.Conversation)) return (false, null);
            var nick = m.Nickname != "" ? m.Nickname : inbox.NickOf(m.ShopId, m.Conversation);
            // 极端情况下商品卡片仍未拿到买家昵称、且本店当前仅有这 1 个未读等待会话时，允许定位飞鸽首个待处理会话兜底发送
            if (string.IsNullOrEmpty(nick) && inbox.Get(m.ShopId)?.WaitingBuyers == 1)
                nick = "__FIRST_UNREAD__";
            return (true, nick);
        }
    }

    private async Task<bool> SendViaCoreAsync(
        CoreWebView2 core, string shopId, string name, string convId, string nick, string replyText, string tag, bool restNow)
    {
        try
        {
            // 仅在在岗时段且该店正在前台展示时避让未发草稿；客服休息时段不因残留草稿卡死其他买家的休息自动回复
            var skipIfDraft = pages.Current == shopId && !restNow;
            var r = await PageActions.OpenConversationAsync(core, nick, skipIfDraft: skipIfDraft);
            if (r.Ok)
            {
                RegisterOwnSent(shopId, convId, replyText);
                r = await PageActions.FillAndSendAsync(core, replyText);
            }
            if (r.Ok)
            {
                log($"{tag}已发送（{name} · 会话 {convId}）");
                return true;
            }
            log($"{tag}跳过/失败（{name} · 会话 {convId}）：{r.Message}");
            return false;
        }
        catch (Exception ex)
        {
            log($"{tag}失败（{name} · 会话 {convId}）：{ex.Message}");
            return false;
        }
    }
}
