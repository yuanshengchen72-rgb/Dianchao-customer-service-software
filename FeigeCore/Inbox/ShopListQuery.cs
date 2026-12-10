using FeigeCore.Store;

namespace FeigeCore.Inbox;

public enum NavView { Waiting, All, Groups, Offline, Settings }

/// <summary>左侧店铺列表的筛选与排序。调用方需持有收件箱锁。</summary>
public static class ShopListQuery
{
    /// <param name="groupId">分组视图选中的分组；0 表示未分组。</param>
    public static IReadOnlyList<ShopRow> Filter(IEnumerable<ShopRow> shops, NavView view, string search, long? groupId,
        IReadOnlyDictionary<string, ShopConnState> states, InboxService inbox)
    {
        var q = search.Trim();
        var list = shops.Where(s => !s.Hidden)
            .Where(s => q == "" || s.ShopName.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Note.Contains(q, StringComparison.OrdinalIgnoreCase));
        list = view switch
        {
            NavView.Waiting => list.Where(s => inbox.Get(s.ShopId) is { } info && (info.WaitingBuyers > 0 || info.Flag == "maybe-missed")),
            NavView.Offline => list.Where(s => states.TryGetValue(s.ShopId, out var st) && st is ShopConnState.Disconnected or ShopConnState.LoginExpired),
            NavView.Groups => list.Where(s => groupId is null || (groupId == 0 ? s.GroupId is null : s.GroupId == groupId)),
            _ => list,
        };
        return list
            .Select(s => (Shop: s, Info: inbox.Get(s.ShopId)))
            .OrderBy(x => x.Info?.OldestWaiting is null)                // 有等待买家的最前
            .ThenBy(x => x.Info?.OldestWaiting)                         // 等待最久的在前
            .ThenBy(x => x.Info?.Flag != "maybe-missed")                // 掉线重连待核对的其次
            .ThenBy(x => x.Shop.Sort)
            .ThenBy(x => x.Shop.ShopName, StringComparer.CurrentCulture)
            .Select(x => x.Shop)
            .ToList();
    }
}
