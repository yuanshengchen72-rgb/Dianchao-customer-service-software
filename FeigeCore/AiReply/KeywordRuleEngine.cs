using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FeigeCore.Security;

namespace FeigeCore.AiReply;

/// <summary>单条自定义关键词自动回复规则（对齐甜羊自定义规则表：支持 #“或”、+“且”、单店/全店、完全/包含匹配、# 随机多话术）。</summary>
public sealed record KeywordRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public bool Enabled { get; init; } = true;
    /// <summary>空字符串表示全部店铺；否则为指定店铺 ShopId。</summary>
    public string ShopId { get; init; } = "";
    public string ShopName { get; init; } = "全部店铺";
    /// <summary>关键词表达式：+ 表示“且”，# 表示“或”（例：质量#品质 + 好吗#怎么样）。</summary>
    public string Keywords { get; init; } = "";
    /// <summary>true = 完全匹配（忽略标点符号与空格）；false = 包含匹配。</summary>
    public bool ExactMatch { get; init; }
    /// <summary>自动回复话术：多条话术用 # 分隔，命中时随机发送其中一条。</summary>
    public string Replies { get; init; } = "";
}

public enum LocalRuleKind
{
    /// <summary>仅商品卡片或未开启回复的表情，暂不回复也不挂起，等待买家下一句文字。</summary>
    WaitMoreInput,
    /// <summary>命中人工/售后红线（如找真人、改地址、手机号、货损投诉、订单售后卡片），发送当前时段的兜底安抚语并暂停本会话自动回复。</summary>
    Handoff,
    /// <summary>命中本地直接回复规则（防导流、纯表情、图片视频引导打字、自定义关键词规则），直接发送 ReplyText，不调 AI、不挂起会话。</summary>
    DirectReply,
    /// <summary>未命中任何本地规则，交给第 4 步（AI 智能回复兜底，或未开 AI 时的等待话术）。</summary>
    Unmatched,
}

public sealed record LocalRuleDecision(LocalRuleKind Kind, string ReplyText, string MatchedSource, KeywordRule? MatchedRule = null);

public static partial class KeywordRuleEngine
{
    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)")]
    private static partial Regex MainlandPhone();

    /// <summary>去掉标点、空白与特殊符号，用于完全匹配比对（如“在吗？”→“在吗”）。</summary>
    public static string StripPunctuation(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    private const string PureGreetingExactExpr =
        "你好 # 您好 # 在吗 # 在么 # 在不在 # 在吗亲 # 亲在吗 # 有人吗 # 有人么 # 有人在吗 # 有人没 # 客服在吗 # 客服在不在 # 哈喽 # 嗨 # hello # hi # 早上好 # 上午好 # 中午好 # 下午好 # 晚上好";

    private const string PureFillerExactExpr =
        "嗯 # 嗯嗯 # 哦 # 哦哦 # 好的 # 好的呢 # 好滴 # 那行 # 喔喔 # ok # 知道了 # 收到";

    private const string UrgingExactExpr =
        "人工 # 真人 # 客服 # 人呢 # 人工呢 # 客服呢 # 在吗 # 还在吗 # 有人吗 # 有人管吗 # 在不在 # 说话 # 回话 # 呢";

    /// <summary>从用 # 分隔的多条候选话术中随机挑选一条非空话术（可指定尽量避开上一条刚发过的话术）。</summary>
    public static string PickRandomReply(string replies, Random? rng = null, string? avoidPrevious = null)
    {
        if (string.IsNullOrWhiteSpace(replies)) return "";
        var options = replies.Split('#')
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();
        if (options.Length == 0) return "";
        if (options.Length == 1) return options[0];

        if (!string.IsNullOrWhiteSpace(avoidPrevious))
        {
            var prev = avoidPrevious.Trim();
            var diff = options.Where(o => !string.Equals(o, prev, StringComparison.Ordinal)).ToArray();
            if (diff.Length > 0) options = diff;
        }
        return options[(rng ?? Random.Shared).Next(options.Length)];
    }

    /// <summary>识别纯打招呼/在吗探询（不含具体业务问题）。</summary>
    public static bool IsPureGreeting(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (MatchesExpression(text, PureGreetingExactExpr, exactMatch: true)) return true;
        var clean = StripPunctuation(text.Trim());
        return clean.Length <= 5 && MatchesExpression(text, "早上 # 上午 # 中午 # 下午 # 晚上 + 好", exactMatch: false);
    }

    /// <summary>识别纯语气应答词（如“嗯嗯”“好的”）。</summary>
    public static bool IsPureFiller(string text) =>
        !string.IsNullOrWhiteSpace(text) && MatchesExpression(text, PureFillerExactExpr, exactMatch: true);

    /// <summary>识别买家在等待人工期间发出的催促短句（如“人呢”“人工”“？”）。</summary>
    public static bool IsUrgingMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.All(ch => ch is '?' or '？' or '!' or '！' or '.' or '。' or ' ')) return true;
        if (MatchesExpression(t, UrgingExactExpr, exactMatch: true)) return true;
        return t.Length <= 10 && MatchesExpression(t, "人呢 # 人工 # 客服呢 # 没人 # 还在吗 # 回一下 # 理我", exactMatch: false);
    }

    /// <summary>
    /// 识别售前假设性政策咨询（如“不好的话可以仅退款吗”“万一坏了包赔吗”“如果有质量问题能退吗”）：
    /// 此类句子不应被售后纠纷词一刀切拦截，而应放行给规则或 AI 正常解答政策。
    /// </summary>
    public static bool IsPreSaleHypotheticalInquiry(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();

        // 含明确找人工、质疑机器人、改地址、行政投诉词时绝不放行
        string[] hardBlocks =
        [
            "人工", "真人", "店长", "经理", "老板", "机器人", "人机", "自动回复", "电脑回", "ai",
            "改地址", "换地址", "修改地址", "地址填错", "地址写错", "投诉", "举报", "12315", "消协", "介入", "差评", "骗子", "垃圾"
        ];
        foreach (var hb in hardBlocks)
        {
            if (t.Contains(hb, StringComparison.OrdinalIgnoreCase)) return false;
        }

        // 含已购既成事实或强索赔要求词时不视为售前假设提问
        string[] postSaleFacts =
        [
            "我买的", "刚收到", "收到了", "收到货", "发来的", "寄来的", "我要", "给我", "帮我", "马上", "立刻", "怎么赔"
        ];
        foreach (var pf in postSaleFacts)
        {
            if (t.Contains(pf, StringComparison.OrdinalIgnoreCase)) return false;
        }

        var isQuestion = t.Contains('吗') || t.Contains('么') || t.Contains('?') || t.Contains('？') || t.EndsWith('不');
        if (!isQuestion) return false;

        if (t.Contains("包赔", StringComparison.Ordinal) || t.Contains("包退", StringComparison.Ordinal) ||
            t.Contains("假一赔", StringComparison.Ordinal))
        {
            return true;
        }

        var hasHypothetical = t.Contains("如果") || t.Contains("假如") || t.Contains("万一") || t.Contains("要是") ||
                              t.Contains("不好的话") || t.Contains("不喜欢") || t.Contains("不合适") || t.Contains("不满意");
        var hasCanAsk = t.Contains("可以") || t.Contains("能") || t.Contains("支持") || t.Contains("怎么");
        return hasHypothetical && hasCanAsk;
    }

    /// <summary>
    /// 判断单条买家文本是否命中关键词表达式：
    /// - 外层按 '+' 拆分为“且（AND）”条件组，所有条件组都满足才算命中；
    /// - 每个条件组内按 '#' 拆分为“或（OR）”候选词，任一候选词满足即该组满足；
    /// - exactMatch 为 true 时忽略标点符号后做完全相等比较（此时通常只用 # 分隔多个同义整句）。
    /// </summary>
    public static bool MatchesExpression(string message, string expression, bool exactMatch)
    {
        if (string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(expression))
            return false;

        var msgTrim = message.Trim();
        if (exactMatch)
        {
            var msgClean = StripPunctuation(msgTrim);
            foreach (var rawOr in expression.Split('#'))
            {
                var term = rawOr.Trim();
                if (term == "") continue;
                var termClean = StripPunctuation(term);
                if (termClean != "" && string.Equals(msgClean, termClean, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (termClean == "" && string.Equals(msgTrim, term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        var andGroups = expression.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (andGroups.Length == 0) return false;

        foreach (var group in andGroups)
        {
            var orTerms = group.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (orTerms.Length == 0) return false;

            var groupMatched = false;
            foreach (var term in orTerms)
            {
                if (msgTrim.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    groupMatched = true;
                    break;
                }
            }
            if (!groupMatched) return false;
        }

        return true;
    }

    /// <summary>
    /// 按优先级匹配自定义关键词表：
    /// 指定店铺完全匹配 &gt; 指定店铺包含匹配 &gt; 全部店铺完全匹配 &gt; 全部店铺包含匹配。
    /// </summary>
    public static KeywordRule? MatchCustomRule(IReadOnlyList<KeywordRule> rules, string shopId, string shopName, string buyerText)
    {
        if (rules.Count == 0 || string.IsNullOrWhiteSpace(buyerText)) return null;

        bool IsSameShop(KeywordRule r) =>
            (!string.IsNullOrEmpty(r.ShopId) && r.ShopId == shopId) ||
            (string.IsNullOrEmpty(r.ShopId) && !string.IsNullOrWhiteSpace(r.ShopName) &&
             r.ShopName != "全部店铺" && string.Equals(r.ShopName.Trim(), shopName.Trim(), StringComparison.OrdinalIgnoreCase));

        static bool IsGlobal(KeywordRule r) =>
            string.IsNullOrEmpty(r.ShopId) && (string.IsNullOrWhiteSpace(r.ShopName) || r.ShopName.Trim() == "全部店铺");

        // 4 级优先级桶依次查找
        ReadOnlySpan<(bool SpecificShop, bool Exact)> tiers =
        [
            (true, true),
            (true, false),
            (false, true),
            (false, false),
        ];

        foreach (var (wantSpecific, wantExact) in tiers)
        {
            foreach (var rule in rules)
            {
                if (!rule.Enabled || rule.ExactMatch != wantExact) continue;
                if (wantSpecific ? !IsSameShop(rule) : !IsGlobal(rule)) continue;
                if (string.IsNullOrWhiteSpace(rule.Replies)) continue;
                if (MatchesExpression(buyerText, rule.Keywords, rule.ExactMatch))
                    return rule;
            }
        }

        return null;
    }

    /// <summary>
    /// 执行前 3 步本地流水线：
    /// 第 1 步：人工/售后死红线拦截 → 第 2 步：防导流/纯表情/纯图片视频特殊规则 → 第 3 步：休息时段问候衔接 &amp; 自定义关键词规则表。
    /// </summary>
    public static LocalRuleDecision EvaluatePipeline(
        AiReplySettings settings, string shopId, string shopName, IReadOnlyList<string> buyerTexts,
        Random? rng = null, bool inRestPeriod = false)
    {
        if (buyerTexts.Count == 0)
            return new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "空消息");

        var realTexts = new List<string>();
        var hasGoodsCard = false;
        var hasEmoji = false;
        var hasPicOrVideo = false;
        var hasOrderOrAfterSaleCard = false;

        foreach (var raw in buyerTexts)
        {
            var t = raw.Trim();
            if (t == "") continue;

            if (t == "[商品卡片]" || t.StartsWith("[商品卡片：", StringComparison.Ordinal))
            {
                hasGoodsCard = true;
                continue;
            }

            if (t == "[表情]")
            {
                hasEmoji = true;
                continue;
            }

            if (t is "[订单卡片]" or "[售后卡片]")
            {
                hasOrderOrAfterSaleCard = true;
                continue;
            }

            if (t is "[图片]" or "[视频]" or "[语音]" or "[消息]")
            {
                hasPicOrVideo = true;
                continue;
            }

            realTexts.Add(t);
        }

        // ── 纯 AI 全程回复模式：跳过红线挂起、休息模板拦截与关键词表，仅保留防站外导流风控与非文本卡片引导，其余全部交由 AI 礼貌接话 ──
        if (settings.PureAiMode)
        {
            if (settings.EnableTrafficGuard && !string.IsNullOrWhiteSpace(settings.TrafficKeywords))
            {
                foreach (var t in realTexts)
                {
                    foreach (var kw in settings.TrafficKeywords.Split('#', ',', '，'))
                    {
                        var term = kw.Trim();
                        if (term != "" && t.Contains(term, StringComparison.OrdinalIgnoreCase))
                        {
                            var reply = PickRandomReply(settings.TrafficReplies, rng);
                            if (reply != "")
                                return new LocalRuleDecision(LocalRuleKind.DirectReply, reply, $"防导流保护（命中「{term}」）");
                        }
                    }
                }
            }

            if (realTexts.Count == 0)
            {
                if (hasOrderOrAfterSaleCard)
                    return new LocalRuleDecision(LocalRuleKind.Unmatched, "", "纯AI模式订单/售后卡片交由AI安抚");
                if (hasPicOrVideo)
                {
                    var mediaReply = settings.EnableMediaReply ? PickRandomReply(settings.MediaReplies, rng) : "";
                    return mediaReply != ""
                        ? new LocalRuleDecision(LocalRuleKind.DirectReply, mediaReply, "收到图片/视频引导打字")
                        : new LocalRuleDecision(LocalRuleKind.Unmatched, "", "纯AI模式媒体引导");
                }
                if (hasEmoji)
                {
                    var emojiReply = settings.EnableEmojiReply ? PickRandomReply(settings.EmojiReplies, rng) : "";
                    return emojiReply != ""
                        ? new LocalRuleDecision(LocalRuleKind.DirectReply, emojiReply, "仅发表情自动回表情")
                        : new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "仅发表情暂不回复");
                }
                if (hasGoodsCard && settings.EnableGoodsCardReply)
                    return new LocalRuleDecision(LocalRuleKind.Unmatched, "", "纯AI模式商品卡片主动迎客");
                return new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "仅商品卡片等待买家提问");
            }

            return new LocalRuleDecision(LocalRuleKind.Unmatched, "", "纯AI全程接管");
        }

        // ── 休息时段纯留言模式（勾选“休息时段仅发休息话术”时：不走关键词与 AI 聊天，统一回复休息话术） ──
        if (inRestPeriod && settings.RestPureComfortMode)
        {
            if (realTexts.Count == 0 && !hasPicOrVideo && !hasOrderOrAfterSaleCard && !(hasGoodsCard && settings.EnableGoodsCardReply))
                return new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "仅商品卡片/表情暂不回复");
            return new LocalRuleDecision(LocalRuleKind.Handoff, "", "客服休息时段统一留言");
        }

        // ── 第 1 步：死红线拦截（优先于一切规则，防止误答售后/找人工/改地址；自动豁免售前假设性询问） ──
        if (hasOrderOrAfterSaleCard && realTexts.Count == 0)
            return new LocalRuleDecision(LocalRuleKind.Handoff, "", "买家发送了订单/售后卡片");

        foreach (var t in realTexts)
        {
            if (settings.InterceptPhoneNumber && MainlandPhone().IsMatch(t))
                return new LocalRuleDecision(LocalRuleKind.Handoff, "", "包含手机号");

            if (!string.IsNullOrWhiteSpace(settings.ExactHandoffWordsText) &&
                MatchesExpression(t, settings.ExactHandoffWordsText, exactMatch: true))
            {
                return new LocalRuleDecision(LocalRuleKind.Handoff, "", $"命中转人工短词「{t}」");
            }

            if (!string.IsNullOrWhiteSpace(settings.HandoffKeywordsText) && !IsPreSaleHypotheticalInquiry(t))
            {
                foreach (var clause in settings.HandoffKeywordsText.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (MatchesExpression(t, clause, exactMatch: false))
                        return new LocalRuleDecision(LocalRuleKind.Handoff, "", $"命中需人工关键词「{clause}」");
                }
            }
        }

        // ── 第 2 步：特殊消息规则（防站外导流 / 仅图片视频 / 仅表情） ──
        if (settings.EnableTrafficGuard && !string.IsNullOrWhiteSpace(settings.TrafficKeywords))
        {
            foreach (var t in realTexts)
            {
                foreach (var kw in settings.TrafficKeywords.Split('#', ',', '，'))
                {
                    var term = kw.Trim();
                    if (term != "" && t.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        var reply = PickRandomReply(settings.TrafficReplies, rng);
                        if (reply != "")
                            return new LocalRuleDecision(LocalRuleKind.DirectReply, reply, $"防导流保护（命中「{term}」）");
                    }
                }
            }
        }

        if (realTexts.Count == 0)
        {
            if (hasPicOrVideo)
            {
                if (settings.EnableMediaReply)
                {
                    var mediaReply = PickRandomReply(settings.MediaReplies, rng);
                    if (mediaReply != "")
                        return new LocalRuleDecision(LocalRuleKind.DirectReply, mediaReply, "收到图片/视频引导打字");
                }
                return new LocalRuleDecision(LocalRuleKind.Handoff, "", "收到图片/视频需人工查看");
            }

            if (hasEmoji)
            {
                if (settings.EnableEmojiReply)
                {
                    var emojiReply = PickRandomReply(settings.EmojiReplies, rng);
                    if (emojiReply != "")
                        return new LocalRuleDecision(LocalRuleKind.DirectReply, emojiReply, "仅发表情自动回表情");
                }
                return new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "仅发表情暂不回复");
            }

            if (hasGoodsCard && settings.EnableGoodsCardReply)
            {
                if (inRestPeriod)
                {
                    var restCard = PickRandomReply(
                        string.IsNullOrWhiteSpace(settings.RestComfortText) ? AiReplySettings.DefaultRestComfort : settings.RestComfortText, rng);
                    if (restCard != "")
                        return new LocalRuleDecision(LocalRuleKind.DirectReply, restCard, "客服休息时段商品卡片问候");
                }
                else
                {
                    var cardReply = PickRandomReply(settings.GoodsCardReplies, rng);
                    if (cardReply != "")
                        return new LocalRuleDecision(LocalRuleKind.DirectReply, cardReply, "仅发商品卡片自动迎客");
                }
            }

            return new LocalRuleDecision(LocalRuleKind.WaitMoreInput, "", "仅商品卡片等待买家提问");
        }

        // 拆分「实质提问句」与「纯寒暄/应答词」：防止买家连发“在吗 + 具体问题”时被“在吗”截胡而漏答具体问题
        var substantiveTexts = realTexts.Where(t => !IsPureGreeting(t) && !IsPureFiller(t)).ToList();

        // ── 休息时段串联衔接：纯问候（如“在吗/你好/有人吗”）不谎称人工在线，直接回休息话术且不冻结后续问答 ──
        if (inRestPeriod)
        {
            if (substantiveTexts.Count == 0 && realTexts.Any(IsPureGreeting))
            {
                var restGreeting = PickRandomReply(
                    string.IsNullOrWhiteSpace(settings.RestComfortText) ? AiReplySettings.DefaultRestComfort : settings.RestComfortText, rng);
                if (restGreeting != "")
                    return new LocalRuleDecision(LocalRuleKind.DirectReply, restGreeting, "客服休息时段问候告知");
            }

            if (substantiveTexts.Any(t => MatchesExpression(t, "好了吗 # 可以了吗 # 好了没 # 查到了吗", exactMatch: false)))
                return new LocalRuleDecision(LocalRuleKind.Handoff, "", "休息时段催办转留言");
        }

        // ── 第 3 步：自定义关键词规则表（指定店完全 > 指定店包含 > 全店完全 > 全店包含） ──
        if (settings.EnableKeywordRules && settings.EffectiveKeywordRules() is { Count: > 0 } rules)
        {
            var targets = substantiveTexts.Count > 0 ? substantiveTexts : realTexts;
            for (var i = targets.Count - 1; i >= 0; i--)
            {
                var matched = MatchCustomRule(rules, shopId, shopName, targets[i]);
                if (matched != null)
                {
                    var reply = PickRandomReply(matched.Replies, rng);
                    if (reply != "")
                    {
                        // 休息时段兜底防穿帮：若用户自定义问候规则回了“在的/我在呢/在线的”，自动替换为休息话术
                        if (inRestPeriod && IsPureGreeting(targets[i]) &&
                            (reply.Contains("在的") || reply.Contains("我在呢") || reply.Contains("在线的")))
                        {
                            var restAlt = PickRandomReply(settings.RestComfortText, rng);
                            if (restAlt != "")
                                return new LocalRuleDecision(LocalRuleKind.DirectReply, restAlt, "客服休息时段问候告知");
                        }

                        var mode = matched.ExactMatch ? "完全匹配" : "包含匹配";
                        var scope = string.IsNullOrEmpty(matched.ShopId) && matched.ShopName == "全部店铺" ? "全部店铺" : matched.ShopName;
                        return new LocalRuleDecision(LocalRuleKind.DirectReply, reply,
                            $"自定义规则（{scope}·{mode}：{matched.Keywords}）", matched);
                    }
                }
            }
        }

        // 若整批消息只有实质提问且未命中关键词，进入第 4 步交给 AI；若只有未命中的纯寒暄词也交给第 4 步
        // ── 第 4 步：未命中任何本地规则，交给 AI 兜底或等待话术 ──
        return new LocalRuleDecision(LocalRuleKind.Unmatched, "", "未命中本地规则");
    }

    /// <summary>导出规则为 JSON 文本（便于备份或发给同事导入）。</summary>
    public static string ExportRulesJson(IReadOnlyList<KeywordRule> rules) =>
        JsonSerializer.Serialize(rules, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>从 JSON 或 TSV（关键词\t匹配类型\t回复内容）导入规则。</summary>
    public static List<KeywordRule> ImportRules(string content)
    {
        var trimmed = content.Trim('\uFEFF', ' ', '\r', '\n', '\t');
        if (trimmed == "") return [];
        if (trimmed.StartsWith('['))
        {
            var list = JsonSerializer.Deserialize<List<KeywordRule>>(trimmed, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return list?.Where(r => !string.IsNullOrWhiteSpace(r.Keywords) && !string.IsNullOrWhiteSpace(r.Replies)).ToList() ?? [];
        }

        var result = new List<KeywordRule>();
        foreach (var rawLine in trimmed.Split('\n'))
        {
            var line = rawLine.Trim('\r', ' ');
            if (line == "") continue;
            var parts = line.Split('\t');
            if (parts.Length >= 3)
            {
                result.Add(new KeywordRule
                {
                    Keywords = parts[0].Trim(),
                    ExactMatch = parts[1].Contains("完全"),
                    Replies = parts[2].Trim(),
                });
            }
            else if (parts.Length == 2)
            {
                result.Add(new KeywordRule { Keywords = parts[0].Trim(), Replies = parts[1].Trim() });
            }
        }
        return result.Where(r => r.Keywords != "" && r.Replies != "").ToList();
    }
}

/// <summary>出厂预置的 34 条电商高频自动回复规则（密文存储于加密保险箱，运行时按需解密加载）。</summary>
public static class DefaultKeywordRules
{
    public static List<KeywordRule> Create() =>
        JsonSerializer.Deserialize<List<KeywordRule>>(SecretVault.Get("rules_default_json")) ?? [];
}
