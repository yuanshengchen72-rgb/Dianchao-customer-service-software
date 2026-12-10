using FeigeCore.Store;

namespace FeigeCore.Inbox;

/// <summary>店铺在列表里的汇总。Flag：""、"restart"、"maybe-missed"。</summary>
public sealed record ShopInbox(string ShopId, int WaitingBuyers, DateTimeOffset? OldestWaiting,
    string LastNick, string LastPreview, DateTimeOffset? LastAt, string Flag);

/// <summary>
/// 会话状态机：买家消息进入等待，真人客服回复（或手动标记已处理）后清除。
/// 平台超时关闭会话不清除未回复买家消息（休息自动回复或欢迎语发出约 15 分钟后平台会自动关闭会话，但问题尚未由人工处理）。
/// 每个会话记录未回复买家消息的时间点，回复只清除它之前的消息，以容忍乱序推送。
/// 不是线程安全的：由事件泵单线程调用，界面读取前由调用方加锁或在同一线程。
/// </summary>
public sealed class InboxService
{
    public const string AllocationPlaceholder = "[新会话接入，请查看]";
    private const int SeenLimit = 500;

    private sealed class Conv
    {
        public required string ShopId;
        public required string ConvId;
        public string Nick = "";
        public string LastText = "";
        public DateTimeOffset LastAt;
        public string Ticket = "";
        public string Flag = "";
        public bool HasAllocationPending;
        public DateTimeOffset? LastReplyAt;
        public DateTimeOffset LastActive;
        public readonly List<DateTimeOffset> Pending = [];
        public readonly HashSet<string> Seen = [];
        public readonly Queue<string> SeenOrder = new();

        public bool MarkSeen(string id)
        {
            if (!Seen.Add(id)) return false;
            SeenOrder.Enqueue(id);
            if (SeenOrder.Count > SeenLimit) Seen.Remove(SeenOrder.Dequeue());
            return true;
        }

        public ConversationRow ToRow() => new(ShopId, ConvId, Nick, LastText, LastAt,
            Pending.Count == 0 ? null : Pending.Min(), Pending.Count, Ticket, Flag);
    }

    private readonly Dictionary<(string, string), Conv> convs = [];
    // 按店索引：全部会话、只含等待中的会话。列表读取只看等待索引，不随历史会话数增长变慢。
    private readonly Dictionary<string, Dictionary<string, Conv>> byShop = [];
    private readonly Dictionary<string, HashSet<Conv>> waitingByShop = [];
    private readonly Dictionary<string, string> shopFlags = [];
    private readonly HashSet<(string, string)> dirty = [];

    public InboxService(IEnumerable<ConversationRow> restored)
    {
        foreach (var r in restored)
        {
            if (r.WaitingSince is not { } since) continue;
            var c = GetConv(r.ShopId, r.ConvId);
            c.Nick = r.BuyerNick;
            c.LastText = r.LastText;
            c.LastAt = r.LastAt;
            c.Ticket = r.Ticket;
            c.Flag = "restart";
            for (var i = 0; i < Math.Max(1, r.Unreplied); i++) c.Pending.Add(since);
            c.LastActive = r.LastAt;
            Track(c);
        }
        dirty.Clear();
    }

    private Conv GetConv(string shop, string conv)
    {
        if (!convs.TryGetValue((shop, conv), out var c))
        {
            convs[(shop, conv)] = c = new Conv { ShopId = shop, ConvId = conv };
            if (!byShop.TryGetValue(shop, out var map)) byShop[shop] = map = [];
            map[conv] = c;
        }
        return c;
    }

    /// <summary>会话等待状态变化后更新按店索引。</summary>
    private void Track(Conv c)
    {
        if (c.Pending.Count > 0)
        {
            if (!waitingByShop.TryGetValue(c.ShopId, out var set)) waitingByShop[c.ShopId] = set = [];
            set.Add(c);
        }
        else if (waitingByShop.TryGetValue(c.ShopId, out var set))
        {
            set.Remove(c);
            if (set.Count == 0) waitingByShop.Remove(c.ShopId);
        }
    }

    /// <summary>该消息是否已在去重表里处理过（供事件泵跳过周期性 301 对账里的重复历史消息）。</summary>
    public bool HasSeen(string shopId, string convId, string messageId) =>
        convs.TryGetValue((shopId, convId), out var c) && c.Seen.Contains(messageId);

    /// <summary>该消息所属会话当前是否仍在等待、且该消息未被后续真人回复覆盖。</summary>
    public bool IsMessageStillUnreplied(string shopId, string convId, DateTimeOffset at) =>
        convs.TryGetValue((shopId, convId), out var c) &&
        c.Pending.Count > 0 &&
        (c.LastReplyAt is not { } replied || at > replied);

    /// <summary>处理一个事件，返回受影响的店铺。</summary>
    public IReadOnlyCollection<string> Apply(FeigeEvent e)
    {
        switch (e)
        {
            case ChatMessageEvent m:
            {
                var c = GetConv(m.ShopId, m.Conversation);
                if (!c.MarkSeen(m.ServerMessageId)) return [];
                if (m.Ticket != "") c.Ticket = m.Ticket;
                if (m.At > c.LastActive) c.LastActive = m.At;
                switch (m.Sender)
                {
                    case SenderKind.Buyer:
                        if (c.LastReplyAt is { } replied && m.At <= replied) return []; // 已被之后的回复覆盖，不再响铃或计等待
                        if (c.Flag == "restart" && c.Pending.Count > 0 && m.At <= c.LastAt)
                        {
                            // 重启前已落库计入等待的历史未读消息：补全缺失昵称或正文，不重复累加计数与响铃
                            var changed = false;
                            if (c.Nick == "" && m.Nickname != "") { c.Nick = m.Nickname; changed = true; }
                            if (c.LastText is "" or AllocationPlaceholder && m.Preview != "") { c.LastText = m.Preview; changed = true; }
                            if (changed) { dirty.Add((c.ShopId, c.ConvId)); return [m.ShopId]; }
                            return [];
                        }
                        if (c.HasAllocationPending)
                        {
                            // 用真实买家消息替换掉纯「新会话接入」占位项，确保单条咨询未读数仍为 1
                            c.Pending.Clear();
                            c.HasAllocationPending = false;
                        }
                        if (m.At >= c.LastAt || c.LastText is "" or AllocationPlaceholder)
                        {
                            if (m.Nickname != "") c.Nick = m.Nickname; // 商品卡片等不带昵称
                            c.LastText = m.Preview;
                            if (m.At > c.LastAt || c.LastAt == default) c.LastAt = m.At;
                        }
                        else if (c.Nick == "" && m.Nickname != "")
                        {
                            c.Nick = m.Nickname;
                        }
                        c.Pending.Add(m.At);
                        break;
                    case SenderKind.System:
                    {
                        var nickUpdated = false;
                        if (c.Nick == "" && m.Nickname != "")
                        {
                            c.Nick = m.Nickname; // 从「用户正在查看商品/订单」等系统帧提前捕获买家真实昵称
                            nickUpdated = true;
                        }
                        if (!m.OpensCountdown)
                        {
                            if (nickUpdated && c.Pending.Count > 0)
                            {
                                dirty.Add((c.ShopId, c.ConvId));
                                return [m.ShopId];
                            }
                            return [];
                        }
                        // 新会话分配接入 / 智能客服转人工（allocated_service 等开启响应倒计时的系统帧）
                        if (c.LastReplyAt is { } repliedSys && m.At <= repliedSys) return [];
                        if (c.Flag == "restart" && c.Pending.Count > 0 && m.At <= c.LastAt) return [];
                        if (c.Pending.Count > 0)
                        {
                            if (nickUpdated) { dirty.Add((c.ShopId, c.ConvId)); return [m.ShopId]; }
                            return [];
                        }
                        c.HasAllocationPending = true;
                        if (c.LastText == "" || m.At >= c.LastAt)
                        {
                            c.LastText = AllocationPlaceholder;
                            c.LastAt = m.At;
                        }
                        c.Pending.Add(m.At);
                        break;
                    }
                    case SenderKind.HumanAgent:
                        if (c.LastReplyAt is null || m.At > c.LastReplyAt) c.LastReplyAt = m.At;
                        c.Pending.RemoveAll(t => t <= m.At);
                        if (c.Pending.Count == 0)
                        {
                            c.HasAllocationPending = false;
                            c.Flag = "";
                        }
                        break;
                    default:
                        return [];
                }
                Track(c);
                dirty.Add((c.ShopId, c.ConvId));
                return [m.ShopId];
            }
            case ConversationEndedEvent end:
            {
                var c = GetConv(end.ShopId, end.Conversation);
                if (end.EventId != "" && !c.MarkSeen(end.EventId)) return [];
                if (end.At > c.LastActive) c.LastActive = end.At;
                // 若会话明确转接给其他客服子账号（transfer），结束当前子账号的等待；
                // 平台超时关闭会话（timeout/closed）不清除未人工处理的等待红标。
                if (end.Reason == "transfer" && c.Pending.Count > 0)
                {
                    Clear(c);
                    return [end.ShopId];
                }
                return [];
            }
            case ShopStatusEvent s when s.MaybeMissed:
                shopFlags[s.ShopId] = "maybe-missed";
                return [s.ShopId];
            default:
                return [];
        }
    }

    private void Clear(Conv c)
    {
        if (c.LastAt != default && (c.LastReplyAt is null || c.LastAt > c.LastReplyAt))
            c.LastReplyAt = c.LastAt;
        c.Pending.Clear();
        c.HasAllocationPending = false;
        c.Flag = "";
        Track(c);
        dirty.Add((c.ShopId, c.ConvId));
    }

    public void MarkHandled(string shopId, string? convId = null)
    {
        if (convId == null) shopFlags.Remove(shopId);
        if (!byShop.TryGetValue(shopId, out var map)) return;
        foreach (var c in map.Values.Where(c => convId == null || c.ConvId == convId).ToList())
            Clear(c);
    }

    /// <summary>有「掉线期间可能有遗漏」标记但当前没有待回复买家的店铺数。</summary>
    public int FlaggedWithoutWaitingCount =>
        shopFlags.Keys.Count(s => !waitingByShop.TryGetValue(s, out var set) || set.Count == 0);

    /// <summary>当前带有「断线重连，请核对」标记的店铺总数（含同时有未读消息的店铺）。</summary>
    public int FlaggedCount => shopFlags.Count;

    /// <summary>退出店铺时清掉该店在内存里的全部会话。</summary>
    public void RemoveShop(string shopId)
    {
        if (byShop.Remove(shopId, out var map))
            foreach (var c in map.Values) { convs.Remove((c.ShopId, c.ConvId)); dirty.Remove((c.ShopId, c.ConvId)); }
        waitingByShop.Remove(shopId);
        shopFlags.Remove(shopId);
    }

    /// <summary>打开该店页面或重新登录成功时调用：取消“掉线期间可能有遗漏”标记。</summary>
    public void ClearFlag(string shopId) => shopFlags.Remove(shopId);

    /// <summary>一键清除全部店铺的「断线重连，请核对」标记（不影响真正待回复的买家消息），返回清除条数。</summary>
    public int ClearAllFlags()
    {
        var count = shopFlags.Count;
        shopFlags.Clear();
        return count;
    }

    public IReadOnlyList<ShopInbox> Waiting() =>
        waitingByShop.Keys.Select(s => Get(s)!).OrderBy(s => s.OldestWaiting).ThenBy(s => s.ShopId, StringComparer.Ordinal).ToList();

    public ShopInbox? Get(string shopId)
    {
        shopFlags.TryGetValue(shopId, out var shopFlag);
        if (!waitingByShop.TryGetValue(shopId, out var waiting) || waiting.Count == 0)
            return shopFlag == null ? null : new ShopInbox(shopId, 0, null, "", "", null, shopFlag);
        var latest = waiting.MaxBy(c => c.LastAt)!;
        var flag = shopFlag ?? (waiting.Any(c => c.Flag == "restart") ? "restart" : "");
        return new ShopInbox(shopId, waiting.Count, waiting.Min(c => c.Pending.Min()), latest.Nick, latest.LastText, latest.LastAt, flag);
    }

    /// <summary>等待最久的买家昵称（点店铺时自动点开这个会话）。</summary>
    public string? OldestWaitingNick(string shopId) =>
        waitingByShop.TryGetValue(shopId, out var set) ? set.MinBy(c => c.Pending.Min())?.Nick : null;

    /// <summary>会话里记下的买家昵称（商品卡片等消息不带昵称时用）；没有记录返回 null。</summary>
    public string? NickOf(string shopId, string convId) =>
        convs.TryGetValue((shopId, convId), out var c) && c.Nick != "" ? c.Nick : null;

    /// <summary>会话里记下的最新 ticket（供调用 AI 前主动发 301 补拉完整历史记录用）。</summary>
    public string? TicketOf(string shopId, string convId) =>
        convs.TryGetValue((shopId, convId), out var c) && c.Ticket != "" ? c.Ticket : null;

    /// <summary>该会话当前是否仍有未人工回复的买家消息。</summary>
    public bool IsConversationWaiting(string shopId, string convId) =>
        convs.TryGetValue((shopId, convId), out var c) && c.Pending.Count > 0;

    /// <summary>
    /// 淘汰超过 <paramref name="idle"/> 没有活动、且不在等待的会话（含其去重记录），防止长时间运行后内存和读取耗时增长。
    /// 尚未落库的会话保留到下次。返回淘汰数量。
    /// </summary>
    public int Prune(DateTimeOffset now, TimeSpan idle)
    {
        var stale = convs.Values.Where(c => c.Pending.Count == 0 && now - c.LastActive > idle && !dirty.Contains((c.ShopId, c.ConvId))).ToList();
        foreach (var c in stale)
        {
            convs.Remove((c.ShopId, c.ConvId));
            if (byShop.TryGetValue(c.ShopId, out var map))
            {
                map.Remove(c.ConvId);
                if (map.Count == 0) byShop.Remove(c.ShopId);
            }
        }
        return stale.Count;
    }

    /// <summary>自上次调用以来变化的会话（供落库）。</summary>
    public IReadOnlyList<ConversationRow> Dirty()
    {
        var rows = dirty.Select(k => convs[k].ToRow()).ToList();
        dirty.Clear();
        return rows;
    }
}
