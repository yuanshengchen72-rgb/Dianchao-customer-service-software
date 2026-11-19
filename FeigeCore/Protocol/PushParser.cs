namespace FeigeCore.Protocol;

/// <summary>
/// 把飞鸽长连接的 pbbp2 帧解析成事件。判别规则见《飞鸽协议抓包分析》「判别字段」一节：
/// 命令 500 且消息类型 1000 才是新消息；买家 = Buyer + sender_role 1；真人客服 = CurrentServer + sender_role 2；
/// CurrentServer 但无 sender_role（如带 auto_welcome_tag 的欢迎语）= 自动消息；allocated_service = 系统提示；其余 Unknown。
/// 任何解析错误都返回空列表，不抛异常。
/// </summary>
public static class PushParser
{
    private const int MaxPreview = 200;

    public static IReadOnlyList<FeigeEvent> Parse(ReadOnlyMemory<byte> frame, string shopId)
    {
        try
        {
            var payload = Pb.Parse(frame).First(8);
            if (payload is not { WireType: 2 } p) return [];
            var inner = Pb.Parse(p.Data);
            if (inner.First(1)?.Varint != 500 || inner.First(6) is not { WireType: 2 } bodyField) return [];
            var notify = Pb.Parse(bodyField.Data).First(500);
            if (notify is not { WireType: 2 } n) return [];
            var msgField = Pb.Parse(n.Data).First(5);
            if (msgField is not { WireType: 2 } mf) return [];
            var msg = Pb.Parse(mf.Data);
            var msgType = (int)(msg.First(6)?.Varint ?? 0);
            if (msgType is not (1000 or 1005)) return [];

            var ext = msg.Map(9);
            var conv = msg.First(5)?.Varint.ToString() ?? "";
            if (msgType == 1005)
            {
                // 会话关闭：如「用户超时未回复，系统关闭会话」（close_type、end_scene_type，子会话状态变为 1）
                if (conv is "" or "0" || !ext.ContainsKey("close_type")) return [];
                var reason = ext.GetValueOrDefault("end_scene_type") == "6" ? "timeout" : "closed";
                var closedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(msg.First(10)?.Varint ?? 0));
                var closeId = ext.GetValueOrDefault("s:server_message_id") is { Length: > 0 } cid ? cid : msg.First(3)?.Varint.ToString() ?? "";
                return [new ConversationEndedEvent(shopId, conv, reason, closedAt, closeId)];
            }
            var id = ext.GetValueOrDefault("s:server_message_id") is { Length: > 0 } sid ? sid : msg.First(3)?.Varint.ToString() ?? "";
            if (conv is "" or "0" || id == "") return [];
            var at = DateTimeOffset.FromUnixTimeMilliseconds((long)(msg.First(10)?.Varint ?? 0));
            var content = msg.First(8) is { WireType: 2 } c ? c.Text : "";
            var ticket = msg.First(50) is { WireType: 2 } tk ? tk.Text : "";
            var sender = Classify(ext);
            var nickname = sender == SenderKind.Buyer ? ext.GetValueOrDefault("nickname", "") : "";
            return [new ChatMessageEvent(ext.GetValueOrDefault("shop_id") is { Length: > 0 } s ? s : shopId,
                conv, id, sender, nickname, Preview(ext, content), msgType, at, ticket)];
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return [];
        }
    }

    public static SenderKind Classify(IReadOnlyDictionary<string, string> ext)
    {
        var role = ext.GetValueOrDefault("s:sender_biz_role", "");
        var senderRole = ext.GetValueOrDefault("sender_role", "");
        var type = ext.GetValueOrDefault("type", "");
        if (type == "allocated_service") return SenderKind.System;
        return (role, senderRole) switch
        {
            ("Buyer", "1") => SenderKind.Buyer,
            ("CurrentServer", "2") => SenderKind.HumanAgent,
            ("CurrentServer", "") => SenderKind.Automatic,
            ("Buyer", "") => SenderKind.System,
            _ => SenderKind.Unknown,
        };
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
            var t when t.Contains("order", StringComparison.OrdinalIgnoreCase) => "[订单卡片]",
            _ => text == "" ? "[消息]" : text,
        };
        return preview.Length > MaxPreview ? preview[..MaxPreview] : preview;
    }
}
