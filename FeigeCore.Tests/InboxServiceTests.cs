using FeigeCore.Inbox;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public class InboxServiceTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");
    private int seq;

    private ChatMessageEvent Msg(string shop, string conv, SenderKind who, int sec, string text = "在吗", string? id = null, string nick = "买家") =>
        new(shop, conv, id ?? $"m{++seq}", who, who == SenderKind.Buyer ? nick : "", text, 1000, T0.AddSeconds(sec), "tk");

    [Fact]
    public void BuyerMessageStartsWaiting()
    {
        var inbox = new InboxService([]);
        var affected = inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        Assert.Equal(["s1"], affected);
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal(1, shop.WaitingBuyers);
        Assert.Equal(T0, shop.OldestWaiting);
        Assert.Equal("在吗", shop.LastPreview);
    }

    [Fact]
    public void SecondBuyerMessageKeepsOneWaitingBuyerAndOldestTime()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 30, "人呢"));
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal(1, shop.WaitingBuyers);
        Assert.Equal(T0, shop.OldestWaiting);
        Assert.Equal("人呢", shop.LastPreview);
        Assert.Equal(2, inbox.Dirty().Single().Unreplied);
    }

    [Fact]
    public void BuyerMessageWithoutNicknameKeepsKnownNickname()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0, nick: "新钱男装"));
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 5, "[商品卡片]", nick: ""));
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal("新钱男装", shop.LastNick);
        Assert.Equal("[商品卡片]", shop.LastPreview);
    }

    [Fact]
    public void BuyerImageCountsAsWaiting()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0, "[图片]"));
        Assert.Equal("[图片]", Assert.Single(inbox.Waiting()).LastPreview);
    }

    [Fact]
    public void HumanReplyClearsWaiting()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s1", "c1", SenderKind.HumanAgent, 10, "您好"));
        Assert.Empty(inbox.Waiting());
    }

    [Theory]
    [InlineData(SenderKind.Automatic)]
    [InlineData(SenderKind.System)]
    [InlineData(SenderKind.Unknown)]
    public void NonHumanMessagesDoNotClearWaiting(SenderKind kind)
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s1", "c1", kind, 10, "欢迎光临"));
        Assert.Single(inbox.Waiting());
    }

    [Fact]
    public void ConversationEndedClearsWaiting()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(new ConversationEndedEvent("s1", "c1", "timeout", T0.AddMinutes(5)));
        Assert.Empty(inbox.Waiting());
    }

    [Fact]
    public void StaleCloseEventDoesNotClearNewerBuyerMessage()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 60));
        inbox.Apply(new ConversationEndedEvent("s1", "c1", "timeout", T0.AddSeconds(30), "close-1"));  // 迟到的旧关闭事件
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal(T0.AddSeconds(60), shop.OldestWaiting);
    }

    [Fact]
    public void DuplicateCloseEventIsIgnored()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        Assert.Equal(["s1"], inbox.Apply(new ConversationEndedEvent("s1", "c1", "timeout", T0.AddSeconds(30), "close-1")));
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 40));
        Assert.Empty(inbox.Apply(new ConversationEndedEvent("s1", "c1", "timeout", T0.AddSeconds(30), "close-1")));
        Assert.Single(inbox.Waiting());
    }

    [Fact]
    public void DuplicatePushIsCountedOnce()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0, id: "same"));
        var affected = inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0, id: "same"));
        Assert.Empty(affected);
        Assert.Equal(1, inbox.Dirty().Single().Unreplied);
    }

    [Fact]
    public void OutOfOrderReplyDoesNotClearLaterBuyerMessage()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 60, "还在吗"));
        inbox.Apply(Msg("s1", "c1", SenderKind.HumanAgent, 30, "在的"));   // 回复在两条买家消息之间
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal(T0.AddSeconds(60), shop.OldestWaiting);
    }

    [Fact]
    public void BuyerMessageOlderThanKnownReplyDoesNotStartWaiting()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.HumanAgent, 30, "在的"));
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));                  // 迟到的旧买家消息
        Assert.Empty(inbox.Waiting());
    }

    [Fact]
    public void ShopsAreOrderedByOldestWaiting()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s2", "c1", SenderKind.Buyer, 50));
        inbox.Apply(Msg("s1", "c9", SenderKind.Buyer, 10));
        inbox.Apply(Msg("s2", "c2", SenderKind.Buyer, 5));
        var order = inbox.Waiting().Select(s => s.ShopId).ToArray();
        Assert.Equal(["s2", "s1"], order);
        Assert.Equal(2, inbox.Get("s2")!.WaitingBuyers);
        Assert.Equal("买家", inbox.OldestWaitingNick("s2"));
    }

    [Fact]
    public void MarkHandledClearsWholeShopOrOneConversation()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s1", "c2", SenderKind.Buyer, 5));
        inbox.MarkHandled("s1", "c1");
        Assert.Equal(1, inbox.Get("s1")!.WaitingBuyers);
        inbox.MarkHandled("s1");
        Assert.Empty(inbox.Waiting());
    }

    [Fact]
    public void RemoveShopForgetsItsConversations()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0));
        inbox.Apply(Msg("s2", "c2", SenderKind.Buyer, 5));
        inbox.RemoveShop("s1");
        Assert.Equal(["s2"], inbox.Waiting().Select(w => w.ShopId));
        Assert.Null(inbox.Get("s1"));
        Assert.DoesNotContain(inbox.Dirty(), r => r.ShopId == "s1");
    }

    [Fact]
    public void MaybeMissedFlagIsSetAndClearedOnOpen()
    {
        var inbox = new InboxService([]);
        inbox.Apply(new ShopStatusEvent("s1", "店一", "小贰", ShopConnState.Online, "", true, T0));
        Assert.Equal("maybe-missed", inbox.Get("s1")!.Flag);
        inbox.ClearFlag("s1");
        Assert.Equal("", inbox.Get("s1")?.Flag ?? "");
    }

    [Fact]
    public void RestoredWaitingConversationsAreFlaggedRestart()
    {
        var restored = new[] { new ConversationRow("s1", "c1", "甲", "在吗", T0, T0, 2, "tk", "") };
        var inbox = new InboxService(restored);
        var shop = Assert.Single(inbox.Waiting());
        Assert.Equal("restart", shop.Flag);
        Assert.Equal("甲", shop.LastNick);
        inbox.Apply(Msg("s1", "c1", SenderKind.HumanAgent, 60, "好的"));
        Assert.Empty(inbox.Waiting());
    }

    [Fact]
    public void NickOfReturnsKnownNickname()
    {
        var inbox = new InboxService([]);
        inbox.Apply(Msg("s1", "c1", SenderKind.Buyer, 0, nick: "新钱男装"));
        Assert.Equal("新钱男装", inbox.NickOf("s1", "c1"));
        Assert.Null(inbox.NickOf("s1", "c2"));
    }
}
