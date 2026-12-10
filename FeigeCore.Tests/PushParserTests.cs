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
    public void AllocationNoticeIsSystem()
    {
        var e = Single("system_assign");
        Assert.Equal(SenderKind.System, e.Sender);
        Assert.True(e.OpensCountdown);
        Assert.False(Single("auto_welcome").OpensCountdown);
    }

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
    public void Non1000BuyerCardAndMissingTimestampAreParsedSafely()
    {
        var msg = new PbWriter()
            .Varint(3, 999001)
            .Varint(5, 7709842182458377533)
            .Varint(6, 1002) // 非 1000 的买家卡片消息类型，且不带字段 10 时间戳
            .Str(8, "")
            .Kv(9, "s:sender_biz_role", "Buyer")
            .Kv(9, "sender_role", "1")
            .Kv(9, "uname", "测试买家")
            .Kv(9, "type", "order_card");
        var notify = new PbWriter().Msg(500, new PbWriter().Msg(5, msg));
        var inner = new PbWriter().Varint(1, 500).Msg(6, notify);
        var frame = new PbWriter().Varint(1, 1).Varint(3, 10001).Str(7, "pb").Bytes(8, inner.ToArray()).ToArray();

        var e = Assert.IsType<ChatMessageEvent>(Assert.Single(PushParser.Parse(frame, Shop)));
        Assert.Equal(SenderKind.Buyer, e.Sender);
        Assert.Equal("测试买家", e.Nickname);
        Assert.Equal("[订单卡片]", e.Preview);
        Assert.True(e.At.Year >= 2026);
    }

    [Fact]
    public void NonMessageCommandYieldsNothing()
    {
        var inner = new PbWriter().Varint(1, 16001).Str(4, "OK").ToArray();
        var frame = new PbWriter().Varint(1, 1).Varint(3, 10001).Str(7, "pb").Bytes(8, inner).ToArray();
        Assert.Empty(PushParser.Parse(frame, Shop));
    }

    [Fact]
    public void ClassifyRecognizesCustomerReenterAndShopTemplateCard()
    {
        var reenter = new Dictionary<string, string>
        {
            ["s:sender_biz_role"] = "CurrentServer",
            ["sender_role"] = "3",
            ["type"] = "customer_enter_from_close",
        };
        Assert.Equal(SenderKind.System, PushParser.Classify(reenter));

        var officialBot = new Dictionary<string, string>
        {
            ["s:sender_biz_role"] = "CurrentServer",
            ["sender_role"] = "3",
            ["type"] = "text",
        };
        Assert.Equal(SenderKind.Automatic, PushParser.Classify(officialBot));

        var shopCard = new Dictionary<string, string>
        {
            ["s:sender_biz_role"] = "Shop",
            ["sender_role"] = "4",
            ["type"] = "template_card",
        };
        Assert.Equal(SenderKind.Automatic, PushParser.Classify(shopCard));

        var specialBuyerCard = new Dictionary<string, string>
        {
            ["s:sender_biz_role"] = "Buyer",
            ["sender_role"] = "",
            ["type"] = "modify_address_card",
            ["p:open_countdown"] = "true",
        };
        Assert.Equal(SenderKind.Buyer, PushParser.Classify(specialBuyerCard));

        // 换班的另一客服子账号（如 OtherServer + sender_role=2）也应识别为真人客服历史回复，不再被当作 Unknown 丢弃
        var otherHuman = new Dictionary<string, string>
        {
            ["s:sender_biz_role"] = "OtherServer",
            ["sender_role"] = "2",
            ["type"] = "text",
        };
        Assert.Equal(SenderKind.HumanAgent, PushParser.Classify(otherHuman));
    }

    [Fact]
    public void Lz4CompressedFrameIsDecompressedAndParsed()
    {
        var raw = Fixture("buyer_text");
        var outer = Pb.Parse(raw);
        var plainPayload = outer.First(8)!.Value.Data.ToArray();
        // 构造合法的 LZ4 裸块（全字面量序列）压缩载荷，外层 f6="__lz4"
        var lz4 = BuildLiteralLz4(plainPayload);
        var compressedFrame = new PbWriter()
            .Varint(1, 1).Varint(3, 10001).Str(6, "__lz4").Str(7, "pb").Bytes(8, lz4).ToArray();

        var e = Assert.IsType<ChatMessageEvent>(Assert.Single(PushParser.Parse(compressedFrame, Shop)));
        Assert.Equal(SenderKind.Buyer, e.Sender);
        Assert.Equal("新钱男装", e.Nickname);
        Assert.Equal("文本样本文字", e.Preview);
    }

    [Fact]
    public void Command301HistoryFrameIsParsedInChronologicalOrder()
    {
        var mAssign = new PbWriter().Varint(3, 102).Varint(5, 7710618346672112946).Varint(6, 1000)
            .Str(8, "客服大掌柜接入").Varint(10, 1795268243000).Varint(17, 6)
            .Kv(9, "s:sender_biz_role", "Buyer").Kv(9, "type", "allocated_service").Kv(9, "p:open_countdown", "true")
            .Str(50, "tk-1");
        var mBuyer = new PbWriter().Varint(3, 101).Varint(5, 7710618346672112946).Varint(6, 1000)
            .Str(8, "两天了还不发货吗").Varint(10, 1795268241000).Varint(17, 5)
            .Kv(9, "s:sender_biz_role", "Buyer").Kv(9, "sender_role", "1").Kv(9, "nickname", "贵财职周周学姐").Kv(9, "type", "text")
            .Str(50, "tk-1");
        var mEnter = new PbWriter().Varint(3, 100).Varint(5, 7710618346672112946).Varint(6, 1000)
            .Str(8, "[用户正在查看订单]").Varint(10, 1795268238000).Varint(17, 4)
            .Kv(9, "s:sender_biz_role", "Buyer").Kv(9, "type", "user_enter_from_order").Kv(9, "nickname", "贵财职周周学姐")
            .Str(50, "tk-1");

        // 故意按逆序塞入 301 包，验证按时间与序号正序产出
        var body301 = new PbWriter().Msg(301, new PbWriter().Msg(1, mAssign).Msg(1, mBuyer).Msg(1, mEnter));
        var inner = new PbWriter().Varint(1, 301).Varint(3, 0).Msg(6, body301);
        var lz4 = BuildLiteralLz4(inner.ToArray());
        var frame = new PbWriter().Varint(1, 9).Varint(3, 10001).Str(6, "__lz4").Str(7, "pb").Bytes(8, lz4).ToArray();

        var events = PushParser.Parse(frame, Shop).Cast<ChatMessageEvent>().ToList();
        Assert.Equal(3, events.Count);
        Assert.Equal(SenderKind.System, events[0].Sender);
        Assert.Equal("贵财职周周学姐", events[0].Nickname);
        Assert.False(events[0].OpensCountdown);
        Assert.Equal(SenderKind.Buyer, events[1].Sender);
        Assert.Equal("两天了还不发货吗", events[1].Preview);
        Assert.Equal(SenderKind.System, events[2].Sender);
        Assert.True(events[2].OpensCountdown);
    }

    [Fact]
    public void TryParse16001AndTransferDetectionWork()
    {
        var item = new PbWriter().Varint(1, 7710618346672112946).Varint(2, 7710618349562004770).Str(10, "tk-190792074");
        var syncBody = new PbWriter().Msg(16001, new PbWriter().Varint(1, 12345).Msg(3, item));
        var inner = new PbWriter().Varint(1, 16001).Varint(3, 0).Msg(6, syncBody).ToArray();
        var frame = new PbWriter().Varint(1, 1).Varint(3, 10001).Str(7, "pb").Bytes(8, inner).ToArray();

        Assert.True(PushParser.TryParse16001(frame, out var status, out var active));
        Assert.Equal(0, status);
        var single = Assert.Single(active);
        Assert.Equal(7710618346672112946UL, single.ConvShortId);
        Assert.Equal("tk-190792074", single.Ticket);

        // system_assign.b64 的 pigeon_cid 为 7440677907888528931；传入不同子账号 ID 时应识别为转出（transfer）
        var transferred = Assert.IsType<ConversationEndedEvent>(Assert.Single(PushParser.Parse(Fixture("system_assign"), Shop, null, "999999999")));
        Assert.Equal("transfer", transferred.Reason);
    }

    private static byte[] BuildLiteralLz4(byte[] plain)
    {
        var outBytes = new List<byte>(plain.Length + 16);
        if (plain.Length < 15)
        {
            outBytes.Add((byte)(plain.Length << 4));
        }
        else
        {
            outBytes.Add(0xF0);
            var rem = plain.Length - 15;
            while (rem >= 255) { outBytes.Add(255); rem -= 255; }
            outBytes.Add((byte)rem);
        }
        outBytes.AddRange(plain);
        return outBytes.ToArray();
    }
}
