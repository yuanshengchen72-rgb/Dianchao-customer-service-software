using FeigeCore.Robot;

namespace FeigeCore.BreakReply;

/// <summary>
/// 休息开始关闭智能客服、结束后按原场景恢复。被本软件关掉的店及其场景保存在 load/save 里（软件重启后仍能恢复）。
/// 原本就关着或读不到状态的店不碰。不能并发调用。
/// </summary>
public sealed class BreakRobotSwitcher(IRobotApi api, Func<Dictionary<string, string[]>> load,
    Action<Dictionary<string, string[]>> save, Action<string> log)
{
    public const string StoreKey = "breakRobotClosed";

    // 本次休息里已查过、原本就关着的店，不再每轮重复查询
    private readonly HashSet<string> checkedShops = [];

    /// <summary>新的休息段开始时调用，重新检查所有店。</summary>
    public void ResetChecked() => checkedShops.Clear();

    public bool HasPending => load().Count > 0;

    public async Task CloseAsync(IEnumerable<string> shopIds, CancellationToken ct)
    {
        var closed = load();
        foreach (var shop in shopIds)
        {
            if (closed.ContainsKey(shop) || checkedShops.Contains(shop)) continue;
            var open = await api.IsOpenAsync(shop, ct);
            if (open == null) continue; // 读不到，下一轮再试
            if (open == false) { checkedShops.Add(shop); continue; }
            var scenes = await api.OpenScenesAsync(shop, ct) ?? RobotClient.DefaultScenes;
            var r = await api.CloseAsync(shop, ct);
            if (!r.Ok) { log($"休息时间关闭智能客服失败（店铺 {shop}）：{r.Message}"); continue; }
            closed[shop] = scenes;
            save(closed);
            log($"休息时间已关闭智能客服（店铺 {shop}，原场景 {string.Join(",", scenes)}）");
        }
    }

    public async Task RestoreAsync(CancellationToken ct)
    {
        var closed = load();
        foreach (var (shop, scenes) in closed.ToList())
        {
            var r = await api.OpenAsync(shop, scenes, ct);
            if (!r.Ok) { log($"休息结束恢复智能客服失败（店铺 {shop}），稍后重试：{r.Message}"); continue; }
            closed.Remove(shop);
            save(closed);
            log($"休息结束已恢复智能客服（店铺 {shop}）");
        }
        checkedShops.Clear();
    }

    /// <summary>
    /// 手动开启/关闭一家店的智能客服（批量操作用）。开启时优先用休息前记下的场景，其次读当前场景，最后用默认售前+售后。
    /// 手动操作过的店：从「休息结束要恢复」的记录里去掉，本次休息也不再自动关闭。
    /// </summary>
    public async Task<StatusResult> SetAsync(string shop, bool open, CancellationToken ct)
    {
        var closed = load();
        StatusResult r;
        if (open)
        {
            var scenes = closed.TryGetValue(shop, out var saved) ? saved : await api.OpenScenesAsync(shop, ct) ?? RobotClient.DefaultScenes;
            r = await api.OpenAsync(shop, scenes, ct);
        }
        else r = await api.CloseAsync(shop, ct);
        if (!r.Ok) return r;
        checkedShops.Add(shop);
        if (closed.Remove(shop)) save(closed);
        log($"手动{(open ? "开启" : "关闭")}智能客服（店铺 {shop}）");
        return r;
    }
}
