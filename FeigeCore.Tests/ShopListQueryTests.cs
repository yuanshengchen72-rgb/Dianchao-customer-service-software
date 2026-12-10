using FeigeCore.Inbox;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public class ShopListQueryTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");

    private static ShopRow Row(string id, string name, long? group = null, string note = "", int sort = 0) =>
        new(id, name, "acc", "小贰", group, note, sort, false);

    private static readonly ShopRow[] Shops =
    [
        Row("1", "珀羽优品", group: 1),
        Row("2", "泽顺甄选", note: "珀羽同主体"),
        Row("3", "老裁缝新衣", group: 1),
        Row("4", "LEMO手袋箱包店"),
    ];

    private static InboxService InboxWith(params (string shop, int sec)[] waiting)
    {
        var inbox = new InboxService([]);
        var i = 0;
        foreach (var (shop, sec) in waiting)
            inbox.Apply(new ChatMessageEvent(shop, "c" + i, "m" + i++, SenderKind.Buyer, "买家", "在吗", 1000, T0.AddSeconds(sec), "tk"));
        return inbox;
    }

    private static readonly Dictionary<string, ShopConnState> AllOnline =
        Shops.ToDictionary(s => s.ShopId, _ => ShopConnState.Online);

    [Fact]
    public void WaitingViewShowsWaitingAndMaybeMissedShops()
    {
        var inbox = InboxWith(("3", 50), ("1", 10));
        inbox.Apply(new ShopStatusEvent("4", "LEMO手袋箱包店", "小贰", ShopConnState.Online, "", true, T0));
        var ids = ShopListQuery.Filter(Shops, NavView.Waiting, "", null, AllOnline, inbox).Select(s => s.ShopId);
        Assert.Equal(["1", "3", "4"], ids);
    }

    [Fact]
    public void AllViewPutsWaitingShopsFirstThenByName()
    {
        var inbox = InboxWith(("3", 5));
        var ids = ShopListQuery.Filter(Shops, NavView.All, "", null, AllOnline, inbox).Select(s => s.ShopId).ToArray();
        Assert.Equal("3", ids[0]);
        Assert.Equal(4, ids.Length);
    }

    [Fact]
    public void SearchMatchesNameOrNote()
    {
        var ids = ShopListQuery.Filter(Shops, NavView.All, "珀羽", null, AllOnline, InboxWith()).Select(s => s.ShopId).Order();
        Assert.Equal(["1", "2"], ids);
    }

    [Fact]
    public void SearchIsCaseInsensitive() =>
        Assert.Single(ShopListQuery.Filter(Shops, NavView.All, "lemo", null, AllOnline, InboxWith()));

    [Fact]
    public void OfflineViewShowsDisconnectedAndExpiredOnly()
    {
        var states = new Dictionary<string, ShopConnState>(AllOnline) { ["2"] = ShopConnState.LoginExpired, ["4"] = ShopConnState.Disconnected };
        var ids = ShopListQuery.Filter(Shops, NavView.Offline, "", null, states, InboxWith()).Select(s => s.ShopId).Order();
        Assert.Equal(["2", "4"], ids);
    }

    [Fact]
    public void ShopsWithoutStateAreNotOffline()
    {
        var states = new Dictionary<string, ShopConnState>();
        Assert.Empty(ShopListQuery.Filter(Shops, NavView.Offline, "", null, states, InboxWith()));
    }

    [Fact]
    public void GroupViewShowsOnlyThatGroup()
    {
        var ids = ShopListQuery.Filter(Shops, NavView.Groups, "", 1, AllOnline, InboxWith()).Select(s => s.ShopId).Order();
        Assert.Equal(["1", "3"], ids);
    }

    [Fact]
    public void GroupViewWithZeroShowsUngrouped()
    {
        var ids = ShopListQuery.Filter(Shops, NavView.Groups, "", 0, AllOnline, InboxWith()).Select(s => s.ShopId).Order();
        Assert.Equal(["2", "4"], ids);
    }
}
