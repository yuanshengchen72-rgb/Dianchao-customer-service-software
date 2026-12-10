using System.Net;
using System.Text;
using FeigeCore.AiReply;
using FeigeCore.BreakReply;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public sealed class AiReplyTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-ai-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 13, 0, 0, TimeSpan.FromHours(8));

    public AiReplyTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void KeyStoreEncryptsAndLoadsAndClears()
    {
        var store = new AiKeyStore(dir);
        Assert.Equal("", store.Load());
        store.Save("  test-secret-token-value  ");
        Assert.Equal("test-secret-token-value", store.Load());
        var rawFile = File.ReadAllText(Path.Combine(dir, "ai-key.dat"), Encoding.Latin1);
        Assert.DoesNotContain("test-secret-token-value", rawFile);
        store.Save("   ");
        Assert.Equal("", store.Load());
    }

    [Fact]
    public void ActiveScheduleChecksAllDayAndPeriods()
    {
        var baseCfg = new AiReplySettings { Enabled = true, AllDay = false, Periods = "12:00-14:00\n22:00-08:00" };
        Assert.True(AiReplyEngine.IsActiveNow(baseCfg, T0));
        Assert.False(AiReplyEngine.IsActiveNow(baseCfg, T0.AddHours(3)));
        Assert.True(AiReplyEngine.IsActiveNow(baseCfg, new DateTimeOffset(2026, 11, 21, 1, 30, 0, TimeSpan.FromHours(8))));
        Assert.True(AiReplyEngine.IsActiveNow(baseCfg with { AllDay = true }, T0.AddHours(3)));
        Assert.False(AiReplyEngine.IsActiveNow(baseCfg with { Enabled = false, AllDay = true }, T0));
    }

    [Theory]
    [InlineData("发什么快递", AiGuardAction.AskModel)]
    [InlineData("不喜欢可以退货吗", AiGuardAction.AskModel)]
    [InlineData("支持7天无理由退换货吗", AiGuardAction.AskModel)]
    [InlineData("这款是人工缝制的吗", AiGuardAction.AskModel)]
    [InlineData("客服在吗", AiGuardAction.AskModel)]
    [InlineData("[商品卡片：新款帆布包]", AiGuardAction.WaitMoreInput)]
    [InlineData("[表情]", AiGuardAction.WaitMoreInput)]
    [InlineData("[图片]", AiGuardAction.Handoff)]
    [InlineData("[视频]", AiGuardAction.Handoff)]
    [InlineData("人工", AiGuardAction.Handoff)]
    [InlineData("人工！", AiGuardAction.Handoff)]
    [InlineData("真人？", AiGuardAction.Handoff)]
    [InlineData("你是ai还是人工", AiGuardAction.Handoff)]
    [InlineData("你是机器人吗", AiGuardAction.Handoff)]
    [InlineData("帮我改地址到北京市朝阳区", AiGuardAction.Handoff)]
    [InlineData("我的电话是13812345678联系我", AiGuardAction.Handoff)]
    [InlineData("质量有问题我要退货退款", AiGuardAction.Handoff)]
    [InlineData("收到货破损了怎么赔", AiGuardAction.Handoff)]
    [InlineData("转人工客服", AiGuardAction.Handoff)]
    public void GuardClassifiesSingleMessagesCorrectly(string input, AiGuardAction expected)
    {
        Assert.Equal(expected, AiReplyEngine.EvaluateGuard([input]));
    }

    [Fact]
    public void GoodsCardFollowedByQuestionAsksModel()
    {
        var decision = AiReplyEngine.EvaluateGuard(["[商品卡片：新款刺绣手提包]", "这款什么时候能发货？"]);
        Assert.Equal(AiGuardAction.AskModel, decision);
    }

    [Fact]
    public void ResolveProfileMergesShopOverrideWithGlobalDefaults()
    {
        var cfg = new AiReplySettings
        {
            MainGoods = "男女箱包",
            ShipFrom = "广东广州",
            ShipTime = "48小时内发货",
            ExtraRules = "默认圆通",
            ShopOverrides =
            [
                new ShopAiProfile { ShopId = "s2", ShopName = "童装专卖", MainGoods = "儿童卫衣", ShipFrom = "浙江湖州" }
            ],
        };
        var s1 = AiReplyEngine.ResolveProfile(cfg, "s1", "普通箱包店");
        Assert.Equal(("男女箱包", "广东广州", "48小时内发货", "默认圆通"), s1);

        var s2 = AiReplyEngine.ResolveProfile(cfg, "s2", "童装专卖");
        Assert.Equal(("儿童卫衣", "浙江湖州", "48小时内发货", "默认圆通"), s2);
    }

    [Fact]
    public void BuildMessagesIncludesHistoryGoodsCardAndSkipsComfortEcho()
    {
        var cfg = new AiReplySettings
        {
            MainGoods = "帆布手提包",
            ShipFrom = "河北保定",
            ShipTime = "24小时内",
            Faq = "问：能水洗吗？答：建议手洗阴干",
            HandoffText = "亲，这个问题我帮您转给人工客服核实一下，请您稍等哈~",
        };
        var history = new List<MessageRow>
        {
            new("m1", "Buyer", "[商品卡片：刺绣帆布包]", T0),
            new("m2", "Buyer", "从哪里发货？", T0.AddSeconds(1)),
            new("m3", "Automatic", cfg.HandoffText, T0.AddSeconds(2)),
            new("m4", "HumanAgent", "河北保定发货的亲", T0.AddSeconds(10)),
            new("m5", "Buyer", "能水洗吗？", T0.AddSeconds(20)),
        };

        var msgs = AiReplyEngine.BuildMessages(cfg, "s1", "LEMO手袋箱包店", history, ["能水洗吗？"]);
        Assert.Equal("system", msgs[0].Role);
        Assert.Contains("河北保定", msgs[0].Content);
        Assert.Contains("建议手洗阴干", msgs[0].Content);
        Assert.Contains(AiReplyEngine.HandoffToken, msgs[0].Content);

        // m1+m2 合并为一条 user，m3 安抚语被跳过，m4 为 assistant，m5 为最后一条 user
        Assert.Equal(["system", "user", "assistant", "user"], msgs.Select(m => m.Role).ToArray());
        Assert.Contains("[商品卡片：刺绣帆布包]", msgs[1].Content);
        Assert.Equal("能水洗吗？", msgs[^1].Content);
    }

    [Fact]
    public void ParseReplyStripsThinkAndMarkdownAndDetectsHandoff()
    {
        Assert.True(AiReplyEngine.ParseReply("[HANDOFF]").IsHandoff);
        Assert.True(AiReplyEngine.ParseReply("<think>资料里没写内胆尺寸</think>\n[HANDOFF]").IsHandoff);
        Assert.True(AiReplyEngine.ParseReply("稍等[TRANS_TO_HUMAN]").IsHandoff);

        var ok = AiReplyEngine.ParseReply("<think>发货地是广州</think>\n**亲，咱们是广东广州发货的哈~**\x07");
        Assert.False(ok.IsHandoff);
        Assert.Equal("亲，咱们是广东广州发货的哈~", ok.Text);
    }

    [Fact]
    public void GoodsCardFixtureExtractsProductTitle()
    {
        var raw = Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "buyer_goods_card.b64")).Trim());
        var e = Assert.IsType<ChatMessageEvent>(Assert.Single(PushParser.Parse(raw, "198981200")));
        Assert.Equal("[商品卡片]", e.Preview);
        Assert.Contains("手提包", e.GoodsTitle);
    }

    [Fact]
    public void BuildMessagesUsesMultiWarehouseDefaultWhenShipFromBlank()
    {
        var cfg = new AiReplySettings { ShipFrom = "" };
        var msgs = AiReplyEngine.BuildMessages(cfg, "s1", "百货小店", [], ["哪里发货"]);
        Assert.Contains("多个合作仓库根据收货地址就近安排发货", msgs[0].Content);
        Assert.Contains("第 1 次被问到时", msgs[0].Content);
        Assert.Contains("第 2 次追问", msgs[0].Content);
    }

    [Fact]
    public async Task ChatClientSendsOpenAiCompatibleRequestAndReadsReply()
    {
        Uri? seenUri = null;
        string? seenAuth = null;
        string? seenBody = null;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            seenUri = req.RequestUri;
            seenAuth = req.Headers.Authorization?.ToString();
            seenBody = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
            const string json = """{"choices":[{"message":{"role":"assistant","content":"亲，现货48小时内发出哈~"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));

        var r = await AiChatClient.CompleteAsync(http, "https://api.deepseek.com/v1/", "my-test-token", "deepseek-chat",
            [new AiChatMessage("user", "什么时候发货")], CancellationToken.None);

        Assert.True(r.Ok);
        Assert.Equal("亲，现货48小时内发出哈~", r.Reply);
        Assert.Equal("https://api.deepseek.com/v1/chat/completions", seenUri?.ToString());
        Assert.Equal("Bearer my-test-token", seenAuth);
        Assert.DoesNotContain("enable_thinking", seenBody);

        var qwenPreset = AiChatClient.Preset("qianwen");
        Assert.Equal("https://dashscope.aliyuncs.com/compatible-mode/v1", qwenPreset.BaseUrl);
        Assert.Equal("qwen3.7-flash", qwenPreset.DefaultModel);

        var rQwen = await AiChatClient.CompleteAsync(http, qwenPreset.BaseUrl, "my-test-token", qwenPreset.DefaultModel,
            [new AiChatMessage("user", "在吗")], CancellationToken.None);
        Assert.True(rQwen.Ok);
        Assert.Contains("\"enable_thinking\":false", seenBody);
    }

    [Fact]
    public void KeywordExpressionSupportsAndPlusOrSyntax()
    {
        const string expr = "质量 # 品质 # 做工 + 好吗 # 怎么样 # 好不好";
        Assert.True(KeywordRuleEngine.MatchesExpression("亲，这款包包的做工怎么样？", expr, exactMatch: false));
        Assert.True(KeywordRuleEngine.MatchesExpression("质量好不好呀", expr, exactMatch: false));
        Assert.False(KeywordRuleEngine.MatchesExpression("质量有问题我要退", expr, exactMatch: false));
        Assert.False(KeywordRuleEngine.MatchesExpression("今天天气怎么样", expr, exactMatch: false));

        Assert.True(KeywordRuleEngine.MatchesExpression("好的！", "嗯嗯 # 好的 # ok", exactMatch: true));
        Assert.False(KeywordRuleEngine.MatchesExpression("好的我知道了但是发什么快递", "嗯嗯 # 好的 # ok", exactMatch: true));
    }

    [Fact]
    public void CustomRulePriorityPrefersShopSpecificAndExactMatch()
    {
        var rules = new List<KeywordRule>
        {
            new() { ShopId = "", ShopName = "全部店铺", ExactMatch = false, Keywords = "包邮", Replies = "全店包含回复" },
            new() { ShopId = "", ShopName = "全部店铺", ExactMatch = true, Keywords = "包邮吗", Replies = "全店完全回复" },
            new() { ShopId = "s2", ShopName = "二店", ExactMatch = false, Keywords = "包邮", Replies = "二店包含回复" },
            new() { ShopId = "s2", ShopName = "二店", ExactMatch = true, Keywords = "包邮吗", Replies = "二店完全回复" },
        };

        Assert.Equal("二店完全回复", KeywordRuleEngine.MatchCustomRule(rules, "s2", "二店", "包邮吗？")?.Replies);
        Assert.Equal("二店包含回复", KeywordRuleEngine.MatchCustomRule(rules, "s2", "二店", "请问新疆包邮不")?.Replies);
        Assert.Equal("全店完全回复", KeywordRuleEngine.MatchCustomRule(rules, "s1", "一店", "包邮吗")?.Replies);
        Assert.Equal("全店包含回复", KeywordRuleEngine.MatchCustomRule(rules, "s1", "一店", "这个包邮不")?.Replies);
    }

    [Fact]
    public void UnifiedPipelineExecutesAllFourStagesInPriorityOrder()
    {
        var cfg = new AiReplySettings { Enabled = true };
        var rng = new Random(42);

        // 第 1 步：红线词优先于一切规则
        var d1 = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["质量有问题，坏了"], rng);
        Assert.Equal(LocalRuleKind.Handoff, d1.Kind);

        // 第 2 步：防站外导流保护 + 纯图片引导打字 + 纯表情自动回
        var dTraffic = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["老板加个微信聊吧"], rng);
        Assert.Equal(LocalRuleKind.DirectReply, dTraffic.Kind);
        Assert.Contains("防导流", dTraffic.MatchedSource);

        var dPic = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["[图片]"], rng);
        Assert.Equal(LocalRuleKind.DirectReply, dPic.Kind);
        Assert.Contains("打字", dPic.ReplyText);

        var dEmoji = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["[表情]"], rng);
        Assert.Equal(LocalRuleKind.DirectReply, dEmoji.Kind);

        // 第 3 步：内置 34 条高频关键词表（如“质量怎么样”“可以合作寄样吗”）
        var dQuality = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["这款质量怎么样"], rng);
        Assert.Equal(LocalRuleKind.DirectReply, dQuality.Kind);

        var dCoop = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["你好，想合作带货寄样可以吗"], rng);
        Assert.Equal(LocalRuleKind.DirectReply, dCoop.Kind);

        // 第 4 步：未匹配本地规则的口语提问流转至 AI 兜底
        var dFree = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["这款化妆包能装下13寸平板吗"], rng);
        Assert.Equal(LocalRuleKind.Unmatched, dFree.Kind);
    }

    [Fact]
    public void ComfortTextAutomaticallySwitchesBetweenOnDutyAndRestPeriods()
    {
        var cfg = new AiReplySettings
        {
            Enabled = true,
            AllDay = true,
            Periods = "12:00-14:00\n23:00-09:00",
            HandoffText = "在岗转人工话术",
            RestComfortText = "当前客服休息中，上班后回复",
        };

        var daytime = new DateTimeOffset(2026, 11, 21, 15, 30, 0, TimeSpan.FromHours(8));
        var lunchBreak = new DateTimeOffset(2026, 11, 21, 12, 30, 0, TimeSpan.FromHours(8));
        var nightBreak = new DateTimeOffset(2026, 11, 21, 2, 15, 0, TimeSpan.FromHours(8));

        Assert.Equal("在岗转人工话术", AiReplyEngine.PickComfortText(cfg, daytime));
        Assert.Equal("当前客服休息中，上班后回复", AiReplyEngine.PickComfortText(cfg, lunchBreak));
        Assert.Equal("当前客服休息中，上班后回复", AiReplyEngine.PickComfortText(cfg, nightBreak));
    }

    [Fact]
    public void MigrateFromLegacyBreakSettingsPreservesRestTextAndSchedule()
    {
        var oldAi = new AiReplySettings { SchemaVersion = 1, Enabled = false, KeywordRules = null };
        var oldBreak = new BreakReplySettings { Enabled = true, Periods = "12:30-13:30\n23:30-08:30", Text = "小二吃饭去了稍后回" };

        var migrated = AiReplySettings.MigrateIfNeeded(oldAi, oldBreak, hasApiKey: false);
        Assert.True(migrated.Enabled);
        Assert.False(migrated.AllDay);
        Assert.Equal("12:30-13:30\n23:30-08:30", migrated.Periods);
        Assert.Equal("小二吃饭去了稍后回", migrated.RestComfortText);
        Assert.False(migrated.UseAiFallback);
        Assert.NotEmpty(migrated.EffectiveKeywordRules());

        // 规则导入导出往返一致
        var exported = KeywordRuleEngine.ExportRulesJson(migrated.EffectiveKeywordRules());
        var reimported = KeywordRuleEngine.ImportRules(exported);
        Assert.Equal(migrated.EffectiveKeywordRules().Count, reimported.Count);
    }

    [Theory]
    [InlineData("不好的话可以仅退款吗", AiGuardAction.AskModel)]
    [InlineData("万一坏了包赔吗", AiGuardAction.AskModel)]
    [InlineData("如果质量有问题可以退吗", AiGuardAction.AskModel)]
    [InlineData("假一赔三吗", AiGuardAction.AskModel)]
    [InlineData("我要仅退款", AiGuardAction.Handoff)]
    [InlineData("给我退钱", AiGuardAction.Handoff)]
    [InlineData("人呢", AiGuardAction.Handoff)]
    public void PreSaleHypotheticalRefundQuestionsAreNotFalselyBlocked(string input, AiGuardAction expected)
    {
        Assert.Equal(expected, AiReplyEngine.EvaluateGuard([input]));
    }

    [Fact]
    public void RestPeriodPipelineChainsGreetingRulesAndAiSeamlessly()
    {
        var cfg = new AiReplySettings
        {
            Enabled = true,
            AllDay = true,
            RestComfortText = "您好亲，客服上班时间为10:00-22:00，请直接说明您的问题",
            HandoffText = "亲稍等片刻，马上帮您核实处理哦~",
        };

        // 1. 休息时段买家发“在吗”：绝不谎称“在的亲”，直接回休息话术且为 DirectReply（不锁死后续提问）
        var dGreet = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["在吗"], inRestPeriod: true);
        Assert.Equal(LocalRuleKind.DirectReply, dGreet.Kind);
        Assert.Equal(cfg.RestComfortText, dGreet.ReplyText);

        // 2. 买家紧接着问具体售前库存问题：关键词规则无缝接棒回答
        var dStock = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["这款有货吗？"], inRestPeriod: true);
        Assert.Equal(LocalRuleKind.DirectReply, dStock.Kind);
        Assert.Contains("现货", dStock.ReplyText);

        // 3. 买家问“不好的话可以仅退款吗”：不误拦，交由 AI 智能客服解答
        var dRefundPolicy = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["不好的话可以仅退款吗"], inRestPeriod: true);
        Assert.Equal(LocalRuleKind.Unmatched, dRefundPolicy.Kind);

        // 4. 买家连发“在吗” + 具体问题：不被“在吗”截胡，放行至 AI 完整回答具体问题
        var dBatch = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["在吗", "孔雀鱼鱼缸能用吗，会不会把小鱼吸进去"], inRestPeriod: false);
        Assert.Equal(LocalRuleKind.Unmatched, dBatch.Kind);

        // 5. 休息时段开启“纯休息留言模式”时：含商品卡片在内均主动发休息留言保住 3 分钟回复率（关闭商品卡片回复开关时才静默等待）
        var pureCfg = cfg with { RestPureComfortMode = true };
        Assert.Equal(LocalRuleKind.Handoff, KeywordRuleEngine.EvaluatePipeline(pureCfg, "s1", "测试店", ["[商品卡片]"], inRestPeriod: true).Kind);
        Assert.Equal(LocalRuleKind.WaitMoreInput, KeywordRuleEngine.EvaluatePipeline(pureCfg with { EnableGoodsCardReply = false }, "s1", "测试店", ["[商品卡片]"], inRestPeriod: true).Kind);
        Assert.Equal(LocalRuleKind.Handoff, KeywordRuleEngine.EvaluatePipeline(pureCfg, "s1", "测试店", ["有货吗"], inRestPeriod: true).Kind);
    }

    [Fact]
    public void ManualRestModeAndV3MigrationWorkSeamlessly()
    {
        var daytime = new DateTimeOffset(2026, 11, 21, 15, 20, 0, TimeSpan.FromHours(8));
        var cfg = new AiReplySettings { Enabled = false, ManualRestMode = true, RestComfortText = "小休留言" };
        Assert.True(AiReplyEngine.IsActiveNow(cfg, daytime));
        Assert.True(AiReplyEngine.IsInRestPeriod(cfg, daytime));
        Assert.Equal("小休留言", AiReplyEngine.PickComfortText(cfg, daytime));

        // 模拟已开启 v2 AI 时仍能平滑合并旧版自定义休息时间段（如 15:00-16:00），并自动升级误杀红线词
        var v2Ai = new AiReplySettings
        {
            SchemaVersion = 2,
            Enabled = true,
            AllDay = true,
            Periods = "12:00-14:00\n22:00-08:00",
            KeywordRules = DefaultKeywordRules.Create(),
        };
        var legacyBreak = new BreakReplySettings { Enabled = false, Periods = "15:00-16:00", Text = "下午三点休息话术" };
        var v3 = AiReplySettings.MigrateIfNeeded(v2Ai, legacyBreak, hasApiKey: true);
        Assert.Equal(3, v3.SchemaVersion);
        Assert.Equal("15:00-16:00", v3.Periods);
        Assert.True(AiReplyEngine.IsInRestPeriod(v3, daytime));

        // 催促识别与防复读挑选
        Assert.True(KeywordRuleEngine.IsUrgingMessage("人呢"));
        Assert.True(KeywordRuleEngine.IsUrgingMessage("人工"));
        Assert.True(KeywordRuleEngine.IsUrgingMessage("？？？"));
        Assert.False(KeywordRuleEngine.IsUrgingMessage("这款有黑色吗"));
        Assert.Equal("话术B", KeywordRuleEngine.PickRandomReply("话术A # 话术B", new Random(1), avoidPrevious: "话术A"));
    }

    [Fact]
    public void PureAiModeBypassesKeywordsAndHandoffFreezeWhileKeepingTrafficSafety()
    {
        var cfg = new AiReplySettings
        {
            Enabled = true,
            AllDay = true,
            PureAiMode = true,
            UseAiFallback = true,
            RestComfortText = "客服上班时间为10:00-12:00、14:00-18:00及19:00-22:00",
        };

        // 1. 强制找人工、情绪责骂、售后诉求、普通问候在「纯 AI 全程模式」下全部走 Unmatched 交给大模型礼貌接话，绝不触发 Handoff 挂起装死
        foreach (var text in new[] { "人工", "转人工客服", "垃圾店怎么还不发货", "我要退货退款", "在吗", "这款有货吗" })
        {
            var d = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", [text], inRestPeriod: true);
            Assert.Equal(LocalRuleKind.Unmatched, d.Kind);
        }

        // 2. 站外导流敏感词仍受本地风控保护，防止微信号外泄违规
        var traffic = KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["加个微信聊吧"], inRestPeriod: true);
        Assert.Equal(LocalRuleKind.DirectReply, traffic.Kind);

        // 3. 仅发商品卡片默认走 Unmatched 交给 AI 结合商品标题热情迎客（消除 3 分钟回复超时判责）；关闭开关时才静默等待
        Assert.Equal(LocalRuleKind.Unmatched, KeywordRuleEngine.EvaluatePipeline(cfg, "s1", "测试店", ["[商品卡片：新款智能水杯]"], inRestPeriod: false).Kind);
        Assert.Equal(LocalRuleKind.WaitMoreInput, KeywordRuleEngine.EvaluatePipeline(cfg with { EnableGoodsCardReply = false }, "s1", "测试店", ["[商品卡片]"], inRestPeriod: true).Kind);

        // 4. 开启「结合休息时间回复」（默认）时，自动从排班表推算几点恢复上班注入提示词；取消勾选时全天按在岗口径不提休息
        var noonBreak = new DateTimeOffset(2026, 11, 24, 12, 32, 0, TimeSpan.FromHours(8));
        var msgsWithRest = AiReplyEngine.BuildMessages(cfg, "s1", "测试店", [], ["你们几点上班"], inRestPeriod: true, nowOverride: noonBreak);
        Assert.Contains("严禁输出 [HANDOFF]", msgsWithRest[0].Content);
        Assert.Contains("14:00 恢复上班", msgsWithRest[0].Content);

        var msgsNoRest = AiReplyEngine.BuildMessages(cfg with { PureAiUseRestSchedule = false }, "s1", "测试店", [], ["在吗"], inRestPeriod: true, nowOverride: noonBreak);
        Assert.Contains("不要提及“客服休息/下班/不在岗”", msgsNoRest[0].Content);
        Assert.DoesNotContain("14:00 恢复上班", msgsNoRest[0].Content);

        // 5. 多轮对话动态注入防重复要求，防止抖店质检判定重复话术或消极接待
        var history = new[]
        {
            new MessageRow("m1", nameof(SenderKind.Buyer), "怎么还没发货", noonBreak.AddMinutes(-2)),
            new MessageRow("m2", nameof(SenderKind.Automatic), "亲别着急，仓库正按顺序打包处理呢", noonBreak.AddMinutes(-1)),
        };
        var multiTurnMsgs = AiReplyEngine.BuildMessages(cfg, "s1", "测试店", history, ["快点发"], inRestPeriod: false, nowOverride: noonBreak);
        Assert.Contains("严防抖店重复话术质检", multiTurnMsgs[0].Content);
        Assert.Contains("仓库正按顺序打包处理呢", multiTurnMsgs[0].Content);

        // 6. 即使模型偶发带出 [HANDOFF] 标记，纯 AI 模式下自动剥离照常回复，不触发挂起
        var parsed = AiReplyEngine.ParseReply("[HANDOFF] 亲实在抱歉让您久等啦，客服上班后第一时间给您处理哈~", allowHandoff: false);
        Assert.False(parsed.IsHandoff);
        Assert.Contains("实在抱歉", parsed.Text);
    }

    [Fact]
    public void BuildMessagesPrioritizesHumanAgentHistoryAndExcludesHumanFromAntiRepeatBlacklist()
    {
        var cfg = new AiReplySettings { Enabled = true, AllDay = true, PureAiMode = true };
        var history = new[]
        {
            new MessageRow("m1", nameof(SenderKind.Buyer), "能帮我换黑色明天发顺丰吗", T0),
            new MessageRow("m2", nameof(SenderKind.HumanAgent), "好的亲，已经帮您备注换发黑色L码，明天下午发顺丰哦", T0.AddSeconds(10)),
            new MessageRow("m3", nameof(SenderKind.Buyer), "那发出去大概几天能到", T0.AddMinutes(3)),
        };

        var msgs = AiReplyEngine.BuildMessages(cfg, "s1", "服饰店", history, ["那发出去大概几天能到"]);
        var sys = msgs[0].Content;

        // 1. 真人客服历史答复被显式置底标为最高优先级，防止 AI 套用默认模板打脸人工
        Assert.Contains("【人工客服已回复内容（最高优先级，严禁前后说法不一！）】", sys);
        Assert.Contains("已经帮您备注换发黑色L码，明天下午发顺丰哦", sys);
        // 2. 只有人工回复、没有 AI 自动回复时，绝不触发“避开前几句核心用词”的反重复黑名单误伤人工口径
        Assert.DoesNotContain("严防抖店重复话术质检", sys);

        // 3. 同时存在 AI 自动回复与真人回复时：仅 AI 自动回复进避重清单，真人回复仍在最末尾最高优先级块
        var mixed = history.Concat([
            new MessageRow("m4", nameof(SenderKind.Automatic), "亲明天顺丰发出后一般2-3天左右送达哦", T0.AddMinutes(4)),
            new MessageRow("m5", nameof(SenderKind.Buyer), "好的确认是黑色L码对吧", T0.AddMinutes(5)),
        ]).ToList();
        var mixedSys = AiReplyEngine.BuildMessages(cfg, "s1", "服饰店", mixed, ["好的确认是黑色L码对吧"])[0].Content;
        Assert.Contains("你前几轮自动发过：「亲明天顺丰发出后一般2-3天左右送达哦」", mixedSys);
        Assert.DoesNotContain("你前几轮自动发过：「好的亲，已经帮您备注换发黑色L码", mixedSys);
        Assert.True(mixedSys.IndexOf("【人工客服已回复内容", StringComparison.Ordinal) >
                    mixedSys.IndexOf("【本轮多样化表达要求", StringComparison.Ordinal));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
