using FeigeCore.Store;

namespace FeigeCore.Inbox;

/// <summary>店铺在列表里的汇总。Flag：""、"restart"、"maybe-missed"。</summary>
public sealed record ShopInbox(string ShopId, int WaitingBuyers, DateTimeOffset? OldestWaiting,
    string LastNick, string LastPreview, DateTimeOffset? LastAt, string Flag);

/// <summary>
/// 会话状态机：买家消息进入等待，真人客服回复（或会话关闭、手动标记）后清除。
/// 每个会话记录未回复买家消息的时间点，回复只清除它之前的消息，以容忍乱序推送。
/// 不是线程安全的：由事件泵单线程调用，界面读取前由调用方加锁或在同一线程。
/// </summary>
public sealed class InboxService
{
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
                        if (m.At >= c.LastAt)
                        {
                            if (m.Nickname != "") c.Nick = m.Nickname; // 商品卡片等不带昵称
                            c.LastText = m.Preview;
                            c.LastAt = m.At;
                        }
                        if (c.LastReplyAt is { } replied && m.At <= replied) break; // 已被之后的回复覆盖
                        c.Pending.Add(m.At);
                        break;
                    case SenderKind.HumanAgent:
                        if (c.LastReplyAt is null || m.At > c.LastReplyAt) c.LastReplyAt = m.At;
                        c.Pending.RemoveAll(t => t <= m.At);
                        if (c.Pending.Count == 0) c.Flag = "";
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
                // 只清除关闭时间之前的买家消息（迟到的旧关闭事件不能清掉之后的新消息），并按 ID 去重
                var c = GetConv(end.ShopId, end.Conversation);
                if (end.EventId != "" && !c.MarkSeen(end.EventId)) return [];
                if (c.LastReplyAt is null || end.At > c.LastReplyAt) c.LastReplyAt = end.At;
                if (end.At > c.LastActive) c.LastActive = end.At;
                var removed = c.Pending.RemoveAll(t => t <= end.At);
                if (removed == 0) return [];
                if (c.Pending.Count == 0) c.Flag = "";
                Track(c);
                dirty.Add((c.ShopId, c.ConvId));
                return [end.ShopId];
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
        c.Pending.Clear();
        c.Flag = "";
        Track(c);
        dirty.Add((c.ShopId, c.ConvId));
    }

    public void MarkHandled(string shopId, string? convId = null)
    {
        if (!byShop.TryGetValue(shopId, out var map)) return;
        foreach (var c in map.Values.Where(c => convId == null || c.ConvId == convId).ToList())
            Clear(c);
    }

    /// <summary>退出店铺时清掉该店在内存里的全部会话。</summary>
    public void RemoveShop(string shopId)
    {
        if (byShop.Remove(shopId, out var map))
            foreach (var c in map.Values) { convs.Remove((c.ShopId, c.ConvId)); dirty.Remove((c.ShopId, c.ConvId)); }
        waitingByShop.Remove(shopId);
        shopFlags.Remove(shopId);
    }

    /// <summary>打开该店页面时调用：取消“掉线期间可能有遗漏”标记。</summary>
    public void ClearFlag(string shopId) => shopFlags.Remove(shopId);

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
