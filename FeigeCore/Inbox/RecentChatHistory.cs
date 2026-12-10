namespace FeigeCore.Inbox;

public sealed record RecentChatEntry(string ShopId, string ShopName, string BuyerNick, DateTimeOffset At)
{
    public string DisplayTitle => string.IsNullOrEmpty(BuyerNick) ? ShopName : $"{ShopName} · {BuyerNick}";
}

/// <summary>
/// 最近接待/查看会话轨迹：支持「← 上一个聊天」连续后退与「最近接待 ▾」列表直达。
/// 最多保留最近 <paramref name="capacity"/> 条（默认 20 条）。非线程安全，仅在界面线程调用。
/// </summary>
public sealed class RecentChatHistory(int capacity = 20)
{
    private readonly int maxCapacity = Math.Max(2, capacity);
    private readonly List<RecentChatEntry> trail = [];
    private int cursor = -1;

    public int Count => trail.Count;
    public bool CanStepBack => cursor > 0 && trail.Count > 1;
    public RecentChatEntry? Current => cursor >= 0 && cursor < trail.Count ? trail[cursor] : null;
    public RecentChatEntry? Previous => CanStepBack ? trail[cursor - 1] : null;

    /// <summary>打开一家店铺（及可选买家昵称）时记录访问轨迹。</summary>
    public void Visit(string shopId, string shopName, string? buyerNick, DateTimeOffset at)
    {
        if (string.IsNullOrEmpty(shopId)) return;
        var name = string.IsNullOrWhiteSpace(shopName) ? shopId : shopName;
        var nick = buyerNick?.Trim() ?? "";

        // 若之前按过「← 上一个」停在中间位置，先将刚正在看的会话提至末尾，保证新打开会话的「上一个」就是刚刚看的会话
        if (cursor >= 0 && cursor < trail.Count - 1)
        {
            var active = trail[cursor];
            trail.RemoveAt(cursor);
            if (active.ShopId == shopId && (nick == "" || active.BuyerNick == nick || active.BuyerNick == ""))
            {
                var mergedNick = nick != "" ? nick : active.BuyerNick;
                trail.Add(new RecentChatEntry(shopId, name, mergedNick, at));
                cursor = trail.Count - 1;
                return;
            }
            trail.Add(active);
            cursor = trail.Count - 1;
        }

        if (trail.Count > 0 && trail[^1].ShopId == shopId)
        {
            var last = trail[^1];
            if (nick == "" || last.BuyerNick == "" || last.BuyerNick == nick)
            {
                var mergedNick = nick != "" ? nick : last.BuyerNick;
                trail[^1] = new RecentChatEntry(shopId, name, mergedNick, at);
                cursor = trail.Count - 1;
                return;
            }
        }

        // 若未指定新买家昵称，沿用该店最近一次已知的买家昵称
        if (nick == "")
        {
            for (var i = trail.Count - 1; i >= 0; i--)
            {
                if (trail[i].ShopId == shopId && trail[i].BuyerNick != "")
                {
                    nick = trail[i].BuyerNick;
                    break;
                }
            }
        }

        trail.RemoveAll(e => e.ShopId == shopId && (e.BuyerNick == nick || e.BuyerNick == ""));
        trail.Add(new RecentChatEntry(shopId, name, nick, at));
        while (trail.Count > maxCapacity) trail.RemoveAt(0);
        cursor = trail.Count - 1;
    }

    /// <summary>客服在页面内发送消息时补全或记录当前接待的买家昵称。</summary>
    public void RecordActivity(string shopId, string shopName, string buyerNick, bool isCurrentPage, DateTimeOffset at)
    {
        var nick = buyerNick.Trim();
        if (string.IsNullOrEmpty(shopId) || nick == "") return;
        if (isCurrentPage)
        {
            Visit(shopId, shopName, nick, at);
            return;
        }
        for (var i = trail.Count - 1; i >= 0; i--)
        {
            if (trail[i].ShopId == shopId && trail[i].BuyerNick == "")
            {
                trail[i] = trail[i] with { BuyerNick = nick, At = at };
                break;
            }
        }
    }

    /// <summary>退回上一个聊天，返回目标项；已到最早一项时返回 null。</summary>
    public RecentChatEntry? StepBack()
    {
        if (!CanStepBack) return null;
        cursor--;
        return trail[cursor];
    }

    /// <summary>按时间倒序列出最近接待记录（供下拉菜单展示）。</summary>
    public IReadOnlyList<(RecentChatEntry Entry, bool IsCurrent)> ListRecent(int maxCount = 15)
    {
        var take = Math.Min(maxCount, trail.Count);
        var list = new List<(RecentChatEntry, bool)>(take);
        for (var i = trail.Count - 1; i >= 0 && list.Count < take; i--)
            list.Add((trail[i], i == cursor));
        return list;
    }

    /// <summary>店铺改名同步后更新最近接待轨迹中的店铺显示名。</summary>
    public void UpdateShopName(string shopId, string newShopName)
    {
        if (string.IsNullOrWhiteSpace(shopId) || string.IsNullOrWhiteSpace(newShopName)) return;
        var trimmed = newShopName.Trim();
        for (var i = 0; i < trail.Count; i++)
        {
            if (trail[i].ShopId == shopId && trail[i].ShopName != trimmed)
                trail[i] = trail[i] with { ShopName = trimmed };
        }
    }

    /// <summary>退出店铺时清理该店记录。</summary>
    public void RemoveShop(string shopId)
    {
        if (trail.Count == 0) return;
        var currentEntry = Current;
        trail.RemoveAll(e => e.ShopId == shopId);
        if (trail.Count == 0)
        {
            cursor = -1;
            return;
        }
        if (currentEntry != null && currentEntry.ShopId != shopId)
        {
            var idx = trail.IndexOf(currentEntry);
            if (idx >= 0) { cursor = idx; return; }
        }
        cursor = Math.Min(cursor, trail.Count - 1);
    }
}
