namespace FeigeCore.Sessions;

public sealed record OfflineAlertSnapshot(
    IReadOnlyList<string> SustainedDisconnectedShopIds,
    IReadOnlyList<string> LoginExpiredShopIds,
    IReadOnlyList<string> ExpiredAccountKeys,
    bool ShowBanner,
    bool ShouldAlertNow)
{
    public int TotalAlertedShops => SustainedDisconnectedShopIds.Count + LoginExpiredShopIds.Count;
    public bool HasLoginExpired => ExpiredAccountKeys.Count > 0 || LoginExpiredShopIds.Count > 0;
    public bool HasAnyIssue => TotalAlertedShops > 0 || ExpiredAccountKeys.Count > 0;
}

/// <summary>
/// 店铺掉线 / 登录过期提醒状态机：
/// 1) 过滤 15 秒内的短时网络闪断与 1～3 秒自动换票；
/// 2) 子账号明确过期时立即触发醒目横幅 + 语音提醒；
/// 3) 语音提醒默认 3 分钟冷却防刷屏；用户点击「稍后」后静默当前这批掉线，直到有新店铺/新子账号掉线或全部恢复后再次掉线。
/// </summary>
public sealed class OfflineAlertTracker
{
    public static readonly TimeSpan SustainedOfflineThreshold = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan VoiceRepeatCooldown = TimeSpan.FromMinutes(3);

    private readonly HashSet<string> dismissedShopIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> dismissedAccountKeys = new(StringComparer.Ordinal);
    private bool hasDismissed;
    private DateTimeOffset? lastAlertAt;

    public OfflineAlertSnapshot Evaluate(
        IEnumerable<(string ShopId, string AccountKey)> activeShops,
        IReadOnlyDictionary<string, ShopConnState> states,
        IReadOnlyDictionary<string, DateTimeOffset?> downSinceMap,
        IEnumerable<string> knownExpiredAccountKeys,
        DateTimeOffset now)
    {
        var expiredAccountSet = new HashSet<string>(
            knownExpiredAccountKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.Ordinal);
        var sustainedDisconnected = new List<string>();
        var loginExpired = new List<string>();

        foreach (var (shopId, accountKey) in activeShops)
        {
            if (!states.TryGetValue(shopId, out var state)) continue;
            if (state == ShopConnState.LoginExpired)
            {
                // 若所属子账号已确认过期，立即报警；否则等满 15 秒（留给 1～3 秒自动换票静默自愈）
                var accountConfirmedExpired = !string.IsNullOrEmpty(accountKey) && expiredAccountSet.Contains(accountKey);
                var downSince = downSinceMap.GetValueOrDefault(shopId);
                if (accountConfirmedExpired || downSince == null || now - downSince.Value >= SustainedOfflineThreshold)
                    loginExpired.Add(shopId);
            }
            else if (state == ShopConnState.Disconnected)
            {
                var downSince = downSinceMap.GetValueOrDefault(shopId);
                if (downSince == null || now - downSince.Value >= SustainedOfflineThreshold)
                    sustainedDisconnected.Add(shopId);
            }
        }

        var expiredAccounts = expiredAccountSet.ToList();
        var hasIssue = sustainedDisconnected.Count > 0 || loginExpired.Count > 0 || expiredAccounts.Count > 0;
        if (!hasIssue)
        {
            Reset();
            return new OfflineAlertSnapshot(sustainedDisconnected, loginExpired, expiredAccounts, ShowBanner: false, ShouldAlertNow: false);
        }

        var allAlertedShops = sustainedDisconnected.Concat(loginExpired).ToList();
        var isNewBeyondDismissed = !hasDismissed
            || allAlertedShops.Any(id => !dismissedShopIds.Contains(id))
            || expiredAccounts.Any(k => !dismissedAccountKeys.Contains(k));

        if (isNewBeyondDismissed && hasDismissed)
        {
            hasDismissed = false;
            dismissedShopIds.Clear();
            dismissedAccountKeys.Clear();
        }

        var showBanner = isNewBeyondDismissed;
        var shouldAlertNow = false;
        if (showBanner && (lastAlertAt == null || now - lastAlertAt.Value >= VoiceRepeatCooldown))
        {
            lastAlertAt = now;
            shouldAlertNow = true;
        }

        return new OfflineAlertSnapshot(sustainedDisconnected, loginExpired, expiredAccounts, showBanner, shouldAlertNow);
    }

    public void Dismiss(OfflineAlertSnapshot snapshot)
    {
        dismissedShopIds.Clear();
        dismissedAccountKeys.Clear();
        foreach (var id in snapshot.SustainedDisconnectedShopIds) dismissedShopIds.Add(id);
        foreach (var id in snapshot.LoginExpiredShopIds) dismissedShopIds.Add(id);
        foreach (var k in snapshot.ExpiredAccountKeys) dismissedAccountKeys.Add(k);
        hasDismissed = dismissedShopIds.Count > 0 || dismissedAccountKeys.Count > 0;
    }

    public void Reset()
    {
        hasDismissed = false;
        dismissedShopIds.Clear();
        dismissedAccountKeys.Clear();
        lastAlertAt = null;
    }
}
