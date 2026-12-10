namespace FeigeCore.Protocol;

/// <summary>消息发送方的判别结果。判别不确定时为 Unknown（按“不算回复”处理）。</summary>
public enum SenderKind { Buyer, HumanAgent, Automatic, System, Unknown }

public enum ShopConnState { Connecting, Online, Disconnected, LoginExpired }

/// <summary>长连接产出的事件。所有时间为消息发生时间（服务端时间）。</summary>
public abstract record FeigeEvent(string ShopId, DateTimeOffset At);

/// <param name="Preview">文字取正文（最多 200 字）；其他类型为「[图片]」等。</param>
/// <param name="Ticket">会话 ticket（拉历史等以后功能用）。</param>
/// <param name="GoodsTitle">商品卡片里提取出的商品标题（非商品卡片或未提取到时为空）。</param>
/// <param name="OpensCountdown">该帧是否开启了人工接待响应倒计时（如新会话分配接入、转人工接入或买家待回复消息）。</param>
public sealed record ChatMessageEvent(string ShopId, string Conversation, string ServerMessageId, SenderKind Sender,
    string Nickname, string Preview, int MsgType, DateTimeOffset At, string Ticket,
    string GoodsTitle = "", bool OpensCountdown = false) : FeigeEvent(ShopId, At);

/// <param name="Reason">如 "timeout"（超时关闭）、"transfer"（转接）、"closed"。</param>
/// <param name="EventId">关闭消息的服务端 ID，用于去重；未知时为空。</param>
public sealed record ConversationEndedEvent(string ShopId, string Conversation, string Reason, DateTimeOffset At, string EventId = "") : FeigeEvent(ShopId, At);

/// <param name="MaybeMissed">断开超过 30 秒后重连：期间的消息可能没收到。</param>
public sealed record ShopStatusEvent(string ShopId, string ShopName, string Agent, ShopConnState State,
    string Error, bool MaybeMissed, DateTimeOffset At) : FeigeEvent(ShopId, At);
