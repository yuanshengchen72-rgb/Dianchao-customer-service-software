using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FeigeCore.BreakReply;
using FeigeCore.Security;
using FeigeCore.Store;

namespace FeigeCore.AiReply;

/// <summary>单店独立背景知识（留空字段自动继承全店默认）。</summary>
public sealed record ShopAiProfile
{
    public string ShopId { get; init; } = "";
    public string ShopName { get; init; } = "";
    public string MainGoods { get; init; } = "";
    public string ShipFrom { get; init; } = "";
    public string ShipTime { get; init; } = "";
    public string ExtraRules { get; init; } = "";
}

/// <summary>
/// 统一的「自动回复与 AI 智能客服」配置（保存在 settings 表键 <see cref="Key"/>；API Key 单独加密存于 <see cref="AiKeyStore"/>）。
/// 执行顺序：第 1 步红线拦截 → 第 2 步特殊消息规则（防导流/表情/图片引导）→ 第 3 步自定义关键词规则表 → 第 4 步 AI 智能回复兜底（或等待话术）。
/// </summary>
public sealed record AiReplySettings
{
    public const string Key = "aiReply";

    public static string DefaultExactHandoffWords => SecretVault.Get("kw_exact_handoff");
    private static string LegacyV2HandoffKeywords => SecretVault.Get("kw_legacy_v2_handoff");
    public static string DefaultHandoffKeywords => SecretVault.Get("kw_default_handoff");
    public static string DefaultTrafficKeywords => SecretVault.Get("kw_traffic");
    public static string DefaultTrafficReplies => SecretVault.Get("reply_traffic");
    public static string DefaultEmojiReplies => SecretVault.Get("reply_emoji");
    public static string DefaultMediaReplies => SecretVault.Get("reply_media");
    public static string DefaultGoodsCardReplies => SecretVault.Get("reply_goods_card");
    public static string DefaultOnDutyComfort => SecretVault.Get("comfort_onduty");
    public static string DefaultRestComfort => SecretVault.Get("comfort_rest");

    public const string StandardRestPeriods = "12:00-14:00\n18:00-19:00\n22:00-08:00";

    private static readonly IReadOnlyList<KeywordRule> BuiltInKeywordRules = DefaultKeywordRules.Create();

    public int SchemaVersion { get; init; } = 3;
    public bool Enabled { get; init; }

    /// <summary>
    /// true = 全天 24 小时启用（在岗时段用 HandoffText，进入休息时段 Periods 时自动切换为 RestComfortText）；
    /// false = 仅在客服休息时段（Periods）启用，平时在岗纯人工接待。
    /// </summary>
    public bool AllDay { get; init; }

    /// <summary>一键临时休息值守：开启后立即按「客服休息时段」逻辑接待，关闭后恢复按时间表自动切换。</summary>
    public bool ManualRestMode { get; init; }

    /// <summary>
    /// false（默认）= 休息时段串联接待（问候/找人发休息话术，具体售前咨询仍由关键词+AI解答，超纲或售后无缝发休息话术）；
    /// true = 休息时段仅发休息留言话术，不启用关键词与 AI 问答。
    /// </summary>
    public bool RestPureComfortMode { get; init; }

    /// <summary>
    /// true = 纯 AI 全程回复模式（跳过关键词匹配与转人工挂起，解除连续轮数限制，强制找人工/售后/情绪激动也由 AI 全程温和礼貌安抚，仅保留防导流风控）。
    /// </summary>
    public bool PureAiMode { get; init; }

    /// <summary>
    /// 纯 AI 全程模式下，处于客服休息时段时是否结合休息时间回复（true = 自动带入休息与恢复上班时间；false = 全天按正常在岗客服口径回复，不提休息）。
    /// </summary>
    public bool PureAiUseRestSchedule { get; init; } = true;

    /// <summary>客服休息时间段（每行一段 HH:mm-HH:mm，可跨零点）。</summary>
    public string Periods { get; init; } = StandardRestPeriods;

    // ── 第 1 步：人工/售后红线拦截配置 ──
    public bool InterceptPhoneNumber { get; init; } = true;
    public string ExactHandoffWordsText { get; init; } = DefaultExactHandoffWords;
    public string HandoffKeywordsText { get; init; } = DefaultHandoffKeywords;

    // ── 第 2 步：特殊消息规则（防导流 / 纯表情 / 纯图片视频） ──
    public bool EnableTrafficGuard { get; init; } = true;
    public string TrafficKeywords { get; init; } = DefaultTrafficKeywords;
    public string TrafficReplies { get; init; } = DefaultTrafficReplies;

    public bool EnableEmojiReply { get; init; } = true;
    public string EmojiReplies { get; init; } = DefaultEmojiReplies;

    public bool EnableMediaReply { get; init; } = true;
    public string MediaReplies { get; init; } = DefaultMediaReplies;

    public bool EnableGoodsCardReply { get; init; } = true;
    public string GoodsCardReplies { get; init; } = DefaultGoodsCardReplies;

    // ── 第 3 步：自定义关键词规则表（null 时自动使用出厂内置 34 条高频规则） ──
    public bool EnableKeywordRules { get; init; } = true;
    public List<KeywordRule>? KeywordRules { get; init; }

    // ── 第 4 步：未匹配规则兜底（AI 智能回复 / 等待话术） ──
    public bool UseAiFallback { get; init; } = true;
    public bool SendUnmatchedFallback { get; init; } = true;

    /// <summary>qianwen / deepseek / doubao / custom。</summary>
    public string Provider { get; init; } = "qianwen";
    public string BaseUrl { get; init; } = "https://dashscope.aliyuncs.com/compatible-mode/v1";
    public string Model { get; init; } = "qwen3.7-flash";

    // 全店通用背景 4 要素 + 常见问答 + 单店覆盖
    public string MainGoods { get; init; } = "";
    public string ShipFrom { get; init; } = "";
    public string ShipTime { get; init; } = "现货一般48小时内发出";
    public string ExtraRules { get; init; } = "";
    public string Faq { get; init; } = "";
    public List<ShopAiProfile> ShopOverrides { get; init; } = [];
    public string SystemPromptExtra { get; init; } = "";

    // 在岗与休息两套兜底安抚话术（均支持 # 分隔随机发送）
    public bool SendHandoffComfort { get; init; } = true;
    public string HandoffText { get; init; } = DefaultOnDutyComfort;
    public string RestComfortText { get; init; } = DefaultRestComfort;
    public int MaxConsecutiveReplies { get; init; } = 6;

    public IReadOnlyList<KeywordRule> EffectiveKeywordRules() => KeywordRules ?? BuiltInKeywordRules;

    /// <summary>兼容旧版独立「休息固定自动回复」及 v2 默认词库升级：平滑合并休息时段、休息话术与无误杀红线词。</summary>
    public static AiReplySettings MigrateIfNeeded(AiReplySettings ai, BreakReplySettings legacyBreak, bool hasApiKey)
    {
        if (ai.SchemaVersion >= 3 && ai.KeywordRules != null) return ai;

        var rules = ai.KeywordRules?.ToList() ?? DefaultKeywordRules.Create();
        var restText = string.IsNullOrWhiteSpace(ai.RestComfortText) ? DefaultRestComfort : ai.RestComfortText;
        var periods = ai.Periods;
        var enabled = ai.Enabled;
        var useAi = ai.UseAiFallback;
        var enableKw = ai.EnableKeywordRules;
        var handoffKw = ai.HandoffKeywordsText;

        var oldDefaultRest = SecretVault.Get("comfort_rest_old");
        if (!string.IsNullOrWhiteSpace(legacyBreak.Text) && (restText == DefaultRestComfort || restText == oldDefaultRest))
            restText = legacyBreak.Text.Trim();

        // 若用户在旧版 breakReply 里自定义过休息时段，而 ai.Periods 仍停留在出厂默认值，则无条件保留用户的休息时段
        var isUntouchedPeriods = string.IsNullOrWhiteSpace(periods) ||
                                 periods.Trim() is "12:00-14:00\n22:00-08:00" or StandardRestPeriods;
        if (!string.IsNullOrWhiteSpace(legacyBreak.Periods) && isUntouchedPeriods && legacyBreak.Periods.Trim() != "12:00-14:00")
            periods = legacyBreak.Periods.Trim();

        // 若之前未开 AI、但开着旧版休息固定话术自动回复，则无缝继承为休息时段开启
        if (!ai.Enabled && legacyBreak.Enabled)
        {
            enabled = true;
            if (!string.IsNullOrWhiteSpace(legacyBreak.Periods)) periods = legacyBreak.Periods.Trim();
            useAi = hasApiKey;
            enableKw = hasApiKey;
        }

        // 升级 v2 含误杀裸词（如“仅退款”）的默认红线库至 v3 精准词库
        if (string.IsNullOrWhiteSpace(handoffKw) || handoffKw.Trim() == LegacyV2HandoffKeywords)
            handoffKw = DefaultHandoffKeywords;

        return ai with
        {
            SchemaVersion = 3,
            Enabled = enabled,
            Periods = periods,
            RestComfortText = restText,
            HandoffKeywordsText = handoffKw,
            UseAiFallback = useAi,
            EnableKeywordRules = enableKw,
            KeywordRules = rules,
        };
    }
}

/// <summary>大模型 API Key 本机 DPAPI（当前 Windows 用户）加密存储，不存明文、不进日志或数据库。</summary>
public sealed class AiKeyStore(string dataRoot)
{
    private static readonly byte[] Entropy = "DouDianFeigePilot.aikey.v1"u8.ToArray();
    private string FilePath => Path.Combine(dataRoot, "ai-key.dat");

    public string Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return "";
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain).Trim();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            return "";
        }
    }

    public void Save(string apiKey)
    {
        var trimmed = apiKey.Trim();
        if (trimmed == "")
        {
            Clear();
            return;
        }
        Directory.CreateDirectory(dataRoot);
        var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(trimmed), Entropy, DataProtectionScope.CurrentUser);
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, cipher);
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Clear()
    {
        try { File.Delete(FilePath); } catch (IOException) { }
    }
}

public enum AiGuardAction
{
    AskModel,
    Handoff,
    WaitMoreInput,
}

public sealed record AiChatMessage(string Role, string Content);

public sealed record AiParsedReply(bool IsHandoff, string Text);

public static partial class AiReplyEngine
{
    public const string HandoffToken = "[HANDOFF]";
    public static readonly TimeSpan MaxMessageAge = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();

    /// <summary>当前时刻是否处于「客服休息时段」内（含手动一键临时休息）。</summary>
    public static bool IsInRestPeriod(AiReplySettings s, DateTimeOffset now)
    {
        if (s.ManualRestMode) return true;
        var (periods, error) = BreakSchedule.Parse(s.Periods);
        return error == null && BreakSchedule.CurrentStart(periods, now) != null;
    }

    /// <summary>当前时刻自动回复/AI 流水线是否处于开启生效状态。</summary>
    public static bool IsActiveNow(AiReplySettings s, DateTimeOffset now)
    {
        if (s.ManualRestMode) return true;
        if (!s.Enabled) return false;
        if (s.AllDay) return true;
        return IsInRestPeriod(s, now);
    }

    /// <summary>计算下一个休息时段开始的时刻文字（如 "18:00"），无则返回空字符串。</summary>
    public static string NextRestStartLabel(AiReplySettings s, DateTimeOffset now)
    {
        var (periods, error) = BreakSchedule.Parse(s.Periods);
        if (error != null || periods.Count == 0) return "";
        var cur = TimeOnly.FromTimeSpan(now.TimeOfDay);
        TimeOnly? best = null;
        var bestMinutes = int.MaxValue;
        foreach (var p in periods)
        {
            var diff = (int)(p.Start.ToTimeSpan() - cur.ToTimeSpan()).TotalMinutes;
            if (diff <= 0) diff += 24 * 60;
            if (diff < bestMinutes)
            {
                bestMinutes = diff;
                best = p.Start;
            }
        }
        return best?.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>生成设置页与状态栏用的简明实时状态说明。</summary>
    public static string DescribeCurrentState(AiReplySettings s, DateTimeOffset now)
    {
        if (s.ManualRestMode) return s.PureAiMode ? "临时休息值守中（纯 AI 全程接管）" : "临时休息值守中";
        if (!s.Enabled) return "未开启";
        if (IsInRestPeriod(s, now))
        {
            if (s.PureAiMode) return "休息值守中（纯 AI 全程接管）";
            return s.RestPureComfortMode ? "休息值守中（仅发休息话术）" : "休息值守中（休息话术 + 售前答疑）";
        }
        var next = NextRestStartLabel(s, now);
        var suffix = next != "" ? $"（{next} 进入休息）" : "";
        var modeNote = s.PureAiMode ? " · 纯 AI 全程" : "";
        return s.AllDay ? $"在岗辅助中{modeNote}{suffix}" : $"待休息启用{suffix}";
    }

    /// <summary>根据当前是在岗时段还是休息时段，挑选对应的兜底安抚话术（支持 # 随机抽选，并尽量避免与上一条完全重复）。</summary>
    public static string PickComfortText(AiReplySettings s, DateTimeOffset now, Random? rng = null, string? avoidPrevious = null)
    {
        if (!s.SendHandoffComfort) return "";
        var inRest = IsInRestPeriod(s, now);
        var raw = inRest && !string.IsNullOrWhiteSpace(s.RestComfortText)
            ? s.RestComfortText
            : s.HandoffText;
        return KeywordRuleEngine.PickRandomReply(raw, rng, avoidPrevious);
    }

    /// <summary>仅评估第 1 层红线守卫（供纯模型守卫场景与单元测试调用）。</summary>
    public static AiGuardAction EvaluateGuard(IReadOnlyList<string> buyerTexts)
    {
        var cfg = new AiReplySettings
        {
            EnableKeywordRules = false,
            EnableEmojiReply = false,
            EnableMediaReply = false,
            EnableGoodsCardReply = false,
            EnableTrafficGuard = false,
        };
        var d = KeywordRuleEngine.EvaluatePipeline(cfg, "", "", buyerTexts);
        return d.Kind switch
        {
            LocalRuleKind.WaitMoreInput => AiGuardAction.WaitMoreInput,
            LocalRuleKind.Handoff => AiGuardAction.Handoff,
            _ => AiGuardAction.AskModel,
        };
    }

    /// <summary>合并单店覆盖与全店默认背景知识。</summary>
    public static (string MainGoods, string ShipFrom, string ShipTime, string ExtraRules) ResolveProfile(
        AiReplySettings s, string shopId, string shopName)
    {
        var ov = s.ShopOverrides.FirstOrDefault(x =>
            (!string.IsNullOrEmpty(x.ShopId) && x.ShopId == shopId) ||
            (!string.IsNullOrEmpty(x.ShopName) && string.Equals(x.ShopName.Trim(), shopName.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (ov == null)
            return (s.MainGoods.Trim(), s.ShipFrom.Trim(), s.ShipTime.Trim(), s.ExtraRules.Trim());

        static string Pick(string specific, string fallback) =>
            string.IsNullOrWhiteSpace(specific) ? fallback.Trim() : specific.Trim();

        return (Pick(ov.MainGoods, s.MainGoods), Pick(ov.ShipFrom, s.ShipFrom),
            Pick(ov.ShipTime, s.ShipTime), Pick(ov.ExtraRules, s.ExtraRules));
    }

    private static readonly string[] MultiTurnAngles =
    [
        "本轮切入角度：先对买家的具体顾虑表达真诚理解，再主动询问一个有助解决问题的细节（如订单状态、希望的处理方式或具体哪处不顺手）。",
        "本轮切入角度：换用温暖口语安抚买家情绪，重点说明咱们店铺售后靠谱不推诿，专人核对完订单就会给出妥善方案。",
        "本轮切入角度：顺着买家刚刚说的那句话直接接话回应，用简短贴心的大白话让买家宽心，不要再用官方套话。",
        "本轮切入角度：站在买家角度共情体谅等待的心情，温和说明这边已经在帮盯着进度，一有准确结果马上同步。",
    ];

    /// <summary>构建发往大模型的消息列表（三级漏斗 System Prompt + 多轮防重复多样化引导 + 最近上下文）。</summary>
    public static IReadOnlyList<AiChatMessage> BuildMessages(
        AiReplySettings s, string shopId, string shopName, IReadOnlyList<MessageRow> history,
        IReadOnlyList<string> fallbackBuyerTexts, bool inRestPeriod = false, DateTimeOffset? nowOverride = null)
    {
        var (goods, from, time, extra) = ResolveProfile(s, shopId, shopName);
        var useRestPrompt = inRestPeriod && (!s.PureAiMode || s.PureAiUseRestSchedule);
        var sb = new StringBuilder();
        sb.AppendLine($"你是抖店店铺「{shopName}」的在线客服，热情、自然、简短地接待买家咨询。");
        if (useRestPrompt)
        {
            sb.AppendLine(SecretVault.Get(s.PureAiMode ? "ai_prompt_pure_rest" : "ai_prompt_rest"));
            var (periods, pErr) = BreakSchedule.Parse(s.Periods);
            if (pErr == null && periods.Count > 0)
            {
                var nowVal = nowOverride ?? DateTimeOffset.Now;
                var curP = BreakSchedule.CurrentPeriod(periods, nowVal);
                var allStr = string.Join("、", periods.Select(p => $"{p.Start:HH\\:mm}-{p.End:HH\\:mm}"));
                if (curP != null)
                    sb.AppendLine($"- 当前所处休息时段：{curP.Start:HH\\:mm}-{curP.End:HH\\:mm}（人工客服将于 {curP.End:HH\\:mm} 恢复上班在岗）；全天休息时段表：{allStr}。若买家问几点上班，请据此准确告知。");
                else
                    sb.AppendLine($"- 全天客服休息时段表：{allStr}。");
            }
            if (s.PureAiMode && !string.IsNullOrWhiteSpace(s.RestComfortText))
            {
                var sampleRest = s.RestComfortText.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(sampleRest))
                    sb.AppendLine($"- 商家自定义休息说明参考：{sampleRest}");
            }
        }
        else if (s.PureAiMode && inRestPeriod && !s.PureAiUseRestSchedule)
        {
            sb.AppendLine("【当前接待口径】请全程按正常在岗客服口径热情积极接待与安抚，不要提及“客服休息/下班/不在岗”。");
        }
        sb.AppendLine();
        sb.AppendLine("【店铺资料】");
        sb.AppendLine($"- 主营商品：{(goods == "" ? "综合百货（以对话中的商品卡片标题为准）" : goods)}");
        sb.AppendLine($"- 发货地：{(from == "" ? "多个合作仓库根据收货地址就近安排发货" : from)}");
        sb.AppendLine($"- 发货时效：{(time == "" ? "现货一般48小时内按订单顺序发出" : time)}");
        sb.AppendLine($"- 快递与售后规则：{(extra == "" ? "普通地区包邮，仓库按地址择优匹配合作快递（暂不支持指定快递）；支持7天无理由退换货" : extra)}");
        if (!string.IsNullOrWhiteSpace(s.Faq))
        {
            sb.AppendLine("- 常见问答补充：");
            sb.AppendLine(s.Faq.Trim());
        }
        sb.AppendLine();
        sb.AppendLine(SecretVault.Get(s.PureAiMode ? "ai_prompt_pure_strategy" : "ai_prompt_strategy"));
        if (!string.IsNullOrWhiteSpace(s.SystemPromptExtra))
        {
            sb.AppendLine();
            sb.AppendLine("【商家补充要求】");
            sb.AppendLine(s.SystemPromptExtra.Trim());
        }

        // 收集所有在岗/休息兜底安抚句的标准化形式，防止模型在上下文中模仿安抚句而不输出 [HANDOFF]
        var comfortSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var src in new[] { s.HandoffText, s.RestComfortText })
        {
            foreach (var part in src.Split('#'))
            {
                var norm = BreakReplyPolicy.NormalizeText(part);
                if (norm != "") comfortSet.Add(norm);
            }
        }

        var slice = history.Count > 20 ? history.Skip(history.Count - 20).ToList() : history.ToList();
        var humanReplies = new List<string>();
        var priorAiReplies = new List<string>();
        var convMsgs = new List<AiChatMessage>();
        foreach (var row in slice)
        {
            var text = row.Text.Trim();
            if (text == "") continue;
            var isBuyer = row.Who == nameof(SenderKind.Buyer);
            var isHuman = row.Who == nameof(SenderKind.HumanAgent);
            var role = isBuyer ? "user" : "assistant";
            if (!s.PureAiMode && !isBuyer && !isHuman && comfortSet.Contains(BreakReplyPolicy.NormalizeText(text)))
                continue;
            if (isHuman) humanReplies.Add(text);
            else if (!isBuyer) priorAiReplies.Add(text);
            AppendMerged(convMsgs, role, text);
        }

        if (convMsgs.Count == 0 || convMsgs[^1].Role != "user")
        {
            var joined = string.Join("；", fallbackBuyerTexts.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (joined != "") AppendMerged(convMsgs, "user", joined);
        }

        // 多轮对话动态防重复引导：仅针对 AI 自己发过的消息轮换切入角度，绝不误伤人工客服核心口径
        if (priorAiReplies.Count > 0)
        {
            var angle = MultiTurnAngles[(priorAiReplies.Count - 1) % MultiTurnAngles.Length];
            var recentSaid = string.Join(" / ", priorAiReplies.TakeLast(3));
            sb.AppendLine();
            sb.AppendLine("【本轮多样化表达要求（严防抖店重复话术质检）】");
            sb.AppendLine($"- {angle}");
            sb.AppendLine($"- 你前几轮自动发过：「{recentSaid}」。本轮回复请换用不同的句式、开头词与表达方式，避免与自己前几句雷同（涉及人工已承诺的事实必须照实承接一致）！");
        }

        // 真人客服历史口径最高优先级置底提醒：防止 AI 无视前文人工答复、套用通用模板造成前后说法不一
        if (humanReplies.Count > 0)
        {
            var recentHuman = string.Join("\n", humanReplies.TakeLast(6).Select((t, i) => $"  {i + 1}. {t}"));
            sb.AppendLine();
            sb.AppendLine("【人工客服已回复内容（最高优先级，严禁前后说法不一！）】");
            sb.AppendLine("本会话上方真人客服此前已经对买家说过以下内容：");
            sb.AppendLine(recentHuman);
            sb.AppendLine("- 铁律：凡真人客服已经告知或答应买家的具体事实（如具体发货时间、指定快递、换色换码、缺货说明、补差/退换处理方案等），优先级一律高于通用【店铺资料】模板！");
            sb.AppendLine("- 本轮必须顺着人工客服已给出的口径自然承接回复，严禁推翻、否认或套用通用模板与人工自相矛盾；若买家追问人工承诺的细节而记录未写明，温和顺着人工的话承接安抚，不要自编冲突口径。");
        }

        var messages = new List<AiChatMessage>(convMsgs.Count + 1) { new("system", sb.ToString().Trim()) };
        messages.AddRange(convMsgs);
        return messages;
    }

    private static void AppendMerged(List<AiChatMessage> list, string role, string content)
    {
        if (list.Count > 0 && list[^1].Role == role && role != "system")
            list[^1] = new AiChatMessage(role, list[^1].Content + "\n" + content);
        else
            list.Add(new AiChatMessage(role, content));
    }

    /// <summary>清洗模型输出并识别是否触发 [HANDOFF] 转人工暗号（纯 AI 全程模式下禁用挂起暗号，清洗后照常回复）。</summary>
    public static AiParsedReply ParseReply(string? raw, bool allowHandoff = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new AiParsedReply(true, "");
        var text = ThinkBlock().Replace(raw, "");
        if (allowHandoff)
        {
            if (text.Contains(HandoffToken, StringComparison.OrdinalIgnoreCase) ||
                text.Contains("[TRANS_TO_HUMAN]", StringComparison.OrdinalIgnoreCase))
            {
                return new AiParsedReply(true, "");
            }
        }
        else
        {
            text = text.Replace(HandoffToken, "", StringComparison.OrdinalIgnoreCase)
                       .Replace("[TRANS_TO_HUMAN]", "", StringComparison.OrdinalIgnoreCase);
        }

        // 去掉控制字符与常见 Markdown 强调符
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '*' or '#' or '`') continue;
            if (char.IsControl(ch) && ch is not ('\n' or '\t')) continue;
            sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim();
        if (cleaned == "") return new AiParsedReply(true, "");
        if (cleaned.Length > 260) cleaned = cleaned[..260];
        return new AiParsedReply(false, cleaned);
    }
}
