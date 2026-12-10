using System.Text.Json;

namespace FeigeCore.Protocol;

public sealed record ActiveSubConv(ulong ConvShortId, ulong TalkId, string Ticket);

/// <summary>
/// 把飞鸽长连接的 pbbp2 帧解析成事件（支持外层 __lz4 / gzip 自动解压、命令 500 实时推送与命令 301 会话消息补拉）。
/// 判别规则见《飞鸽协议抓包分析》「判别字段」一节：
/// 命令 500/301 下消息类型 &lt; 50000 为业务消息（50001/50002 等 &gt;= 50000 为属性或已读更新，不算新消息）；
/// 买家 = Buyer + sender_role 1（或 Buyer 且开启 p:open_countdown 倒计时）；真人客服 = CurrentServer + sender_role 2；
/// CurrentServer 但无 sender_role（如带 auto_welcome_tag 的欢迎语）= 自动消息；
/// allocated_service（客服接入）= System + OpensCountdown（触发待处理提醒并补拉前文）；其余 Unknown。
/// 任何解析错误都返回空列表，不抛异常。
/// </summary>
public static class PushParser
{
    private const int MaxPreview = 200;

    public static List<PbField>? UnpackInner(ReadOnlyMemory<byte> frame)
    {
        var outer = Pb.Parse(frame);
        if (outer.First(8) is not { WireType: 2 } p) return null;
        var encoding = outer.First(6) is { WireType: 2 } enc ? enc.Text : "";
        var decompressed = Pb.DecompressPayload(p.Data, encoding);
        return Pb.Parse(decompressed);
    }

    public static IReadOnlyList<FeigeEvent> Parse(ReadOnlyMemory<byte> frame, string shopId, Action<string>? onUnknown = null, string? agentCid = null)
    {
        try
        {
            if (UnpackInner(frame) is not { } inner) return [];
            var cmd = inner.First(1)?.Varint ?? 0;
            if (inner.First(6) is not { WireType: 2 } bodyField) return [];

            var events = new List<FeigeEvent>(4);
            if (cmd == 500)
            {
                foreach (var n in Pb.Parse(bodyField.Data))
                {
                    if (n.Number != 500 || n.WireType != 2) continue;
                    foreach (var mf in Pb.Parse(n.Data))
                    {
                        if (mf.Number != 5 || mf.WireType != 2) continue;
                        ParseMessage(mf.Data, shopId, events, onUnknown, agentCid);
                    }
                }
            }
            else if (cmd == 301 && (inner.First(3)?.Varint ?? 0) == 0)
            {
                var rawMsgs = new List<(ulong Index, ulong RawMs, ReadOnlyMemory<byte> Data)>();
                foreach (var n in Pb.Parse(bodyField.Data))
                {
                    if (n.Number != 301 || n.WireType != 2) continue;
                    foreach (var mf in Pb.Parse(n.Data))
                    {
                        if (mf.Number != 1 || mf.WireType != 2) continue;
                        var mFields = Pb.Parse(mf.Data);
                        var idx = mFields.First(17)?.Varint ?? 0;
                        var ms = mFields.First(10)?.Varint ?? 0;
                        rawMsgs.Add((idx, ms, mf.Data));
                    }
                }
                foreach (var item in rawMsgs.OrderBy(x => x.RawMs).ThenBy(x => x.Index))
                    ParseMessage(item.Data, shopId, events, onUnknown, agentCid);
            }
            return events;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>解析命令 16001 同步响应：提取服务端返回的状态码以及当前挂在本客服名下的全部活跃子会话。</summary>
    public static bool TryParse16001(ReadOnlyMemory<byte> frame, out int statusCode, out IReadOnlyList<ActiveSubConv> activeConvs)
    {
        statusCode = 0;
        activeConvs = [];
        try
        {
            if (UnpackInner(frame) is not { } inner || inner.First(1)?.Varint != 16001) return false;
            statusCode = (int)(inner.First(3)?.Varint ?? 0);
            if (statusCode != 0 || inner.First(6) is not { WireType: 2 } bodyField) return true;
            if (Pb.Parse(bodyField.Data).First(16001) is not { WireType: 2 } syncBody) return true;

            var list = new List<ActiveSubConv>();
            foreach (var f in Pb.Parse(syncBody.Data))
            {
                if (f.Number != 3 || f.WireType != 2) continue;
                var it = Pb.Parse(f.Data);
                var convShort = it.First(1)?.Varint ?? 0;
                var talkId = it.First(2)?.Varint ?? 0;
                var ticket = it.First(10) is { WireType: 2 } tk ? tk.Text : "";
                if (convShort > 0 && ticket.Length > 0)
                    list.Add(new ActiveSubConv(convShort, talkId, ticket));
            }
            activeConvs = list;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>是否为命令 504（子会话创建 58001 / 分配消息 58002 / 会话事件）。</summary>
    public static bool IsSessionEvent504(ReadOnlyMemory<byte> frame)
    {
        try { return UnpackInner(frame)?.First(1)?.Varint == 504; }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException) { return false; }
    }

    private static void ParseMessage(ReadOnlyMemory<byte> data, string shopId, List<FeigeEvent> events, Action<string>? onUnknown, string? agentCid)
    {
        var msg = Pb.Parse(data);
        var msgType = (int)(msg.First(6)?.Varint ?? 0);
        // <=0 或 >=50000（50001 会话属性、50002 已读/状态更新等）不算新消息
        if (msgType <= 0 || msgType >= 50000) return;

        var ext = msg.Map(9);
        var conv = msg.First(5)?.Varint.ToString() ?? "";
        var rawMs = (long)(msg.First(10)?.Varint ?? 0);
        var at = rawMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(rawMs) : DateTimeOffset.UtcNow;
        var id = ext.GetValueOrDefault("s:server_message_id") is { Length: > 0 } sid ? sid : msg.First(3)?.Varint.ToString() ?? "";
        var effectiveShop = ext.GetValueOrDefault("shop_id") is { Length: > 0 } s ? s : shopId;

        if (msgType == 1005)
        {
            // 会话关闭：如「用户超时未回复，系统关闭会话」（close_type、end_scene_type，子会话状态变为 1）
            if (conv is "" or "0" || !ext.ContainsKey("close_type")) return;
            var reason = ext.GetValueOrDefault("end_scene_type") == "6" ? "timeout" : "closed";
            events.Add(new ConversationEndedEvent(effectiveShop, conv, reason, at, id));
            return;
        }

        if (conv is "" or "0" || id == "") return;
        var type = ext.GetValueOrDefault("type", "");

        // 若该会话被转接分配给了其他客服子账号（pigeon_cid 明确不等于当前连接子账号），发出 transfer 结束本子账号的等待
        if (type == "allocated_service" &&
            agentCid is { Length: > 0 } myCid &&
            ext.GetValueOrDefault("pigeon_cid") is { Length: > 0 } targetCid &&
            targetCid != myCid)
        {
            events.Add(new ConversationEndedEvent(effectiveShop, conv, "transfer", at, id));
            return;
        }

        var sender = Classify(ext);
        var opensCountdown = sender is not (SenderKind.HumanAgent or SenderKind.Automatic) &&
                             (ext.GetValueOrDefault("p:open_countdown") == "true" ||
                              (sender == SenderKind.System && type == "allocated_service"));

        if (msgType != 1000 && sender is not (SenderKind.Buyer or SenderKind.HumanAgent) && !opensCountdown)
        {
            onUnknown?.Invoke($"未识别消息类型 msgType={msgType} role={ext.GetValueOrDefault("s:sender_biz_role", "")} sender_role={ext.GetValueOrDefault("sender_role", "")} type={type}");
            return;
        }
        if (msgType == 1000 && sender == SenderKind.Unknown)
        {
            onUnknown?.Invoke($"未识别发送方 msgType=1000 role={ext.GetValueOrDefault("s:sender_biz_role", "")} sender_role={ext.GetValueOrDefault("sender_role", "")} type={type}");
        }

        var content = msg.First(8) is { WireType: 2 } c ? c.Text : "";
        var ticket = msg.First(50) is { WireType: 2 } tk ? tk.Text : "";
        var nickname = sender is SenderKind.Buyer or SenderKind.System or SenderKind.Unknown
            ? (ext.GetValueOrDefault("nickname") is { Length: > 0 } nk ? nk : ext.GetValueOrDefault("uname", ""))
            : "";
        var goodsTitle = ExtractGoodsTitle(ext);
        events.Add(new ChatMessageEvent(effectiveShop,
            conv, id, sender, nickname, Preview(ext, content), msgType, at, ticket, goodsTitle, opensCountdown));
    }

    private static string ExtractGoodsTitle(IReadOnlyDictionary<string, string> ext)
    {
        if (!ext.TryGetValue("generic_search_keywords", out var raw) || string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
            {
                var title = c.GetString()?.Trim() ?? "";
                return title.Length > 120 ? title[..120] : title;
            }
        }
        catch (JsonException) { }
        return "";
    }

    public static SenderKind Classify(IReadOnlyDictionary<string, string> ext)
    {
        var role = ext.GetValueOrDefault("s:sender_biz_role", "");
        var senderRole = ext.GetValueOrDefault("sender_role", "");
        var type = ext.GetValueOrDefault("type", "");
        if (type is "allocated_service" or "customer_enter_from_close") return SenderKind.System;
        return (role, senderRole) switch
        {
            ("Buyer", "1") => SenderKind.Buyer,
            ("Buyer", _) when ext.GetValueOrDefault("p:open_countdown") == "true" => SenderKind.Buyer,
            ("CurrentServer", "2") => SenderKind.HumanAgent,
            (not "Buyer", "2") => SenderKind.HumanAgent,
            ("CurrentServer" or "OtherServer" or "Server" or "Robot", "" or "3") => SenderKind.Automatic,
            ("Shop", _) => SenderKind.Automatic,
            ("Buyer", "") => SenderKind.System,
            _ => SenderKind.Unknown,
        };
    }

    /// <summary>识别是否为命令 301 历史消息补拉应答帧。</summary>
    public static bool IsHistoryResponse301(ReadOnlyMemory<byte> frame)
    {
        try { return UnpackInner(frame)?.First(1)?.Varint == 301; }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException) { return false; }
    }

    public static string Preview(IReadOnlyDictionary<string, string> ext, string content)
    {
        var text = content.Trim();
        var preview = ext.GetValueOrDefault("type", "") switch
        {
            "text" when ext.GetValueOrDefault("text_msg_sub_type") == "audio_to_word" => "[语音] " + text,
            "text" => text,
            "file_image" or "image" => "[图片]",
            "video" => "[视频]",
            "emotion_img" => "[表情]",
            "template_card" or "goods_card" => "[商品卡片]",
            "audio" or "voice" => "[语音]",
            var t when t.Contains("after", StringComparison.OrdinalIgnoreCase) => "[售后卡片]",
            var t when t.Contains("logistic", StringComparison.OrdinalIgnoreCase) => "[物流卡片]",
            var t when t.Contains("order", StringComparison.OrdinalIgnoreCase) => "[订单卡片]",
            _ => text == "" ? "[消息]" : text,
        };
        return preview.Length > MaxPreview ? preview[..MaxPreview] : preview;
    }
}
