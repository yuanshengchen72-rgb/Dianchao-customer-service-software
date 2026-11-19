namespace FeigeCore.Tests;

public class PushParserTests
{
    private const string Shop = "198981200";

    private static byte[] Fixture(string name) =>
        Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".b64")).Trim());

    private static ChatMessageEvent Single(string name) =>
        Assert.IsType<ChatMessageEvent>(Assert.Single(PushParser.Parse(Fixture(name), Shop)));

    [Fact]
    public void BuyerTextIsBuyerWithContent()
    {
        var e = Single("buyer_text");
        Assert.Equal(SenderKind.Buyer, e.Sender);
        Assert.Equal("新钱男装", e.Nickname);
        Assert.Equal("文本样本文字", e.Preview);
        Assert.Equal(Shop, e.ShopId);
        Assert.Equal("7709842182458377533", e.Conversation);
        Assert.False(string.IsNullOrEmpty(e.ServerMessageId));
        Assert.Equal(1000, e.MsgType);
        Assert.True(e.At.Year == 2026);
    }

    [Theory]
    [InlineData("buyer_image", "[图片]")]
    [InlineData("buyer_video", "[视频]")]
    [InlineData("buyer_emoji", "[表情]")]
    [InlineData("buyer_goods_card", "[商品卡片]")]
    public void BuyerNonTextHasTypePreview(string fixture, string preview)
    {
        var e = Single(fixture);
        Assert.Equal(SenderKind.Buyer, e.Sender);
        Assert.Equal(preview, e.Preview);
    }

    [Fact]
    public void BuyerVoiceIsMarkedAsVoice()
    {
        var e = Single("buyer_voice");
        Assert.Equal(SenderKind.Buyer, e.Sender);
        Assert.StartsWith("[语音] ", e.Preview);
    }

    [Fact]
    public void GoodsCardWithoutNicknameIsStillBuyer() =>
        Assert.Equal("", Single("buyer_goods_card").Nickname);

    [Theory]
    [InlineData("agent_reply_page")]
    [InlineData("agent_reply_phone")]
    public void AgentRepliesAreHuman(string fixture) => Assert.Equal(SenderKind.HumanAgent, Single(fixture).Sender);

    [Fact]
    public void AutoWelcomeIsAutomatic() => Assert.Equal(SenderKind.Automatic, Single("auto_welcome").Sender);

    [Fact]
    public void AllocationNoticeIsSystem() => Assert.Equal(SenderKind.System, Single("system_assign").Sender);

    [Theory]
    [InlineData("buyer_image_update")]
    [InlineData("auto_welcome_update")]
    public void StatusUpdatesAreNotNewMessages(string fixture) => Assert.Empty(PushParser.Parse(Fixture(fixture), Shop));

    [Fact]
    public void TimeoutCloseEndsConversation()
    {
        var e = Assert.IsType<ConversationEndedEvent>(Assert.Single(PushParser.Parse(Fixture("conv_closed_timeout"), Shop)));
        Assert.Equal("7709842182458377533", e.Conversation);
        Assert.Equal("timeout", e.Reason);
        Assert.Equal(Shop, e.ShopId);
    }

    [Fact]
    public void CorruptFrameYieldsNothing() => Assert.Empty(PushParser.Parse(new byte[] { 0x0A, 0xFF, 0xFF, 0x01 }, Shop));

    [Fact]
    public void NonMessageCommandYieldsNothing()
    {
        var inner = new PbWriter().Varint(1, 16001).Str(4, "OK").ToArray();
        var frame = new PbWriter().Varint(1, 1).Varint(3, 10001).Str(7, "pb").Bytes(8, inner).ToArray();
        Assert.Empty(PushParser.Parse(frame, Shop));
    }
}
