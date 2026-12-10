using System.Net;
using FeigeCore.Sessions;

namespace FeigeCore.Tests;

public class OfflineAlertTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-01T10:00:00+08:00");

    [Theory]
    [InlineData(HttpStatusCode.OK, "", "10005", "未登录", true)]
    [InlineData(HttpStatusCode.OK, "", "10006", "", true)]
    [InlineData(HttpStatusCode.OK, "", "10008", "登录已失效", true)]
    [InlineData(HttpStatusCode.OK, "", "99999", "cookie已过期", true)]
    [InlineData(HttpStatusCode.OK, "", "99999", "请重新登录", true)]
    [InlineData(HttpStatusCode.Unauthorized, "", null, null, true)]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", null, null, true)]
    [InlineData(HttpStatusCode.OK, "<!doctype html><title>登录抖店</title>", null, null, true)]
    [InlineData(HttpStatusCode.OK, "<html><script>location='https://fxg.jinritemai.com/login'</script></html>", null, null, true)]
    [InlineData(HttpStatusCode.OK, "", "0", "登录成功", false)]
    [InlineData(HttpStatusCode.OK, "", "50001", "系统繁忙，请稍后再试", false)]
    [InlineData(HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>", null, null, false)]
    public void IsAuthExpiredResponseClassifiesAccurately(HttpStatusCode status, string body, string? code, string? msg, bool expected)
    {
        Assert.Equal(expected, ShopListener.IsAuthExpiredResponse(status, body, code, msg));
    }

    [Fact]
    public void BriefDisconnectUnder15SecondsDoesNotAlert()
    {
        var tracker = new OfflineAlertTracker();
        var shops = new[] { ("s1", "acc1"), ("s2", "acc1") };
        var states = new Dictionary<string, ShopConnState> { ["s1"] = ShopConnState.Disconnected, ["s2"] = ShopConnState.Online };
        var downSince = new Dictionary<string, DateTimeOffset?> { ["s1"] = T0, ["s2"] = null };

        var snap = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(14));
        Assert.False(snap.HasAnyIssue);
        Assert.False(snap.ShowBanner);
        Assert.False(snap.ShouldAlertNow);
    }

    [Fact]
    public void SustainedDisconnectAlertsOnceThenRespects3MinuteCooldown()
    {
        var tracker = new OfflineAlertTracker();
        var shops = new[] { ("s1", "acc1"), ("s2", "acc1") };
        var states = new Dictionary<string, ShopConnState> { ["s1"] = ShopConnState.Disconnected, ["s2"] = ShopConnState.Online };
        var downSince = new Dictionary<string, DateTimeOffset?> { ["s1"] = T0, ["s2"] = null };

        var first = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(15));
        Assert.True(first.ShowBanner);
        Assert.True(first.ShouldAlertNow);
        Assert.False(first.HasLoginExpired);
        Assert.Equal(["s1"], first.SustainedDisconnectedShopIds);

        // 2 秒后另一家也满 15 秒：横幅持续显示并更新数量，但语音仍在 3 分钟冷却期内不刷屏
        states["s2"] = ShopConnState.Disconnected;
        downSince["s2"] = T0.AddSeconds(2);
        var second = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(17));
        Assert.True(second.ShowBanner);
        Assert.False(second.ShouldAlertNow);
        Assert.Equal(2, second.TotalAlertedShops);

        // 满 3 分钟仍未恢复且未点击「稍后」：再次提醒
        var remind = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(15).AddMinutes(3));
        Assert.True(remind.ShowBanner);
        Assert.True(remind.ShouldAlertNow);
    }

    [Fact]
    public void ConfirmedExpiredAccountAlertsImmediatelyWithout15SecondDelay()
    {
        var tracker = new OfflineAlertTracker();
        var shops = new[] { ("s1", "acc1") };
        var states = new Dictionary<string, ShopConnState> { ["s1"] = ShopConnState.LoginExpired };
        var downSince = new Dictionary<string, DateTimeOffset?> { ["s1"] = T0 };

        var snap = tracker.Evaluate(shops, states, downSince, ["acc1"], T0.AddSeconds(1));
        Assert.True(snap.ShowBanner);
        Assert.True(snap.ShouldAlertNow);
        Assert.True(snap.HasLoginExpired);
        Assert.Equal(["s1"], snap.LoginExpiredShopIds);
        Assert.Equal(["acc1"], snap.ExpiredAccountKeys);
    }

    [Fact]
    public void SingleShopAutoReloginWindowDoesNotFalseAlarmBefore15Seconds()
    {
        var tracker = new OfflineAlertTracker();
        var shops = new[] { ("s1", "acc1") };
        var states = new Dictionary<string, ShopConnState> { ["s1"] = ShopConnState.LoginExpired };
        var downSince = new Dictionary<string, DateTimeOffset?> { ["s1"] = T0 };

        // 子账号尚未标记过期：留出 15 秒给自动换票静默自愈
        var early = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(5));
        Assert.False(early.ShowBanner);
        Assert.False(early.ShouldAlertNow);

        // 若 15 秒仍未自愈，则明确按登录过期报警
        var sustained = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(15));
        Assert.True(sustained.ShowBanner);
        Assert.True(sustained.ShouldAlertNow);
        Assert.True(sustained.HasLoginExpired);
    }

    [Fact]
    public void DismissHidesCurrentBatchUntilNewShopDropsOrFullRecovery()
    {
        var tracker = new OfflineAlertTracker();
        var shops = new[] { ("s1", "acc1"), ("s2", "acc1") };
        var states = new Dictionary<string, ShopConnState> { ["s1"] = ShopConnState.Disconnected, ["s2"] = ShopConnState.Online };
        var downSince = new Dictionary<string, DateTimeOffset?> { ["s1"] = T0, ["s2"] = null };

        var first = tracker.Evaluate(shops, states, downSince, [], T0.AddSeconds(20));
        Assert.True(first.ShowBanner);
        tracker.Dismiss(first);

        // 同一批掉线在 5 分钟后仍保持静默，不再打扰
        var dismissed = tracker.Evaluate(shops, states, downSince, [], T0.AddMinutes(5));
        Assert.False(dismissed.ShowBanner);
        Assert.False(dismissed.ShouldAlertNow);

        // 新增 s2 掉线超 15 秒：横幅重新弹出，且超过冷却期重新播报
        states["s2"] = ShopConnState.Disconnected;
        downSince["s2"] = T0.AddMinutes(5);
        var reopened = tracker.Evaluate(shops, states, downSince, [], T0.AddMinutes(5).AddSeconds(20));
        Assert.True(reopened.ShowBanner);
        Assert.True(reopened.ShouldAlertNow);

        // 全部恢复在线后，重置状态；下一次掉线会立即重新触发
        states["s1"] = ShopConnState.Online;
        states["s2"] = ShopConnState.Online;
        downSince["s1"] = null;
        downSince["s2"] = null;
        var recovered = tracker.Evaluate(shops, states, downSince, [], T0.AddMinutes(6));
        Assert.False(recovered.HasAnyIssue);
        Assert.False(recovered.ShowBanner);

        states["s1"] = ShopConnState.Disconnected;
        downSince["s1"] = T0.AddMinutes(6).AddSeconds(10);
        var nextOutage = tracker.Evaluate(shops, states, downSince, [], T0.AddMinutes(6).AddSeconds(30));
        Assert.True(nextOutage.ShowBanner);
        Assert.True(nextOutage.ShouldAlertNow);
    }
}
