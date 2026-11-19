namespace FeigeCore.Pages;

/// <summary>
/// 官方页面池的淘汰策略（纯逻辑）：最近使用的排最前；预载只占空闲名额且排在最后，先被淘汰。
/// </summary>
public sealed class PagePolicy(int limit)
{
    private readonly LinkedList<string> order = new();
    public int Limit { get; private set; } = Math.Max(1, limit);
    public IReadOnlyList<string> Order => order.ToList();
    public bool Contains(string shopId) => order.Contains(shopId);

    /// <summary>用户打开或切到该店，返回需要关闭的页面。</summary>
    public IReadOnlyList<string> Touch(string shopId, bool preload)
    {
        if (preload)
        {
            TryPreload(shopId);
            return [];
        }
        order.Remove(shopId);
        order.AddFirst(shopId);
        return Trim();
    }

    /// <summary>有空闲名额时加入到最后并返回该店；已满或已存在时返回 null。</summary>
    public string? TryPreload(string shopId)
    {
        if (order.Contains(shopId) || order.Count >= Limit) return null;
        order.AddLast(shopId);
        return shopId;
    }

    /// <summary>修改上限，返回需要关闭的页面（最久未用的先关）。</summary>
    public IReadOnlyList<string> SetLimit(int newLimit)
    {
        Limit = Math.Max(1, newLimit);
        return Trim();
    }

    public void Remove(string shopId) => order.Remove(shopId);

    private List<string> Trim()
    {
        var evicted = new List<string>();
        while (order.Count > Limit)
        {
            evicted.Add(order.Last!.Value);
            order.RemoveLast();
        }
        return evicted;
    }
}
