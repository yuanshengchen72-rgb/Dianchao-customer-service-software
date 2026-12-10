using System.Threading.Channels;
using FeigeCore.Store;

namespace FeigeCore.Inbox;

public static class EventChannel
{
    /// <summary>所有店铺共用的事件通道：有界 10 000，满了让写入方等待（不丢事件），单个读取方。</summary>
    public static Channel<FeigeEvent> Create() => Channel.CreateBounded<FeigeEvent>(new BoundedChannelOptions(10_000)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
}

/// <summary>
/// 单消费者事件泵：按批（时间窗口或条数先到为准）更新收件箱和数据库，再通知界面一次。
/// 处理期间对 <see cref="InboxService"/> 实例加锁；界面读取收件箱时也要 lock 同一个实例。
/// </summary>
public sealed class EventPump(ChannelReader<FeigeEvent> reader, InboxService inbox, ConversationRepository convs,
    MessageRepository msgs, TimeSpan batchWindow, int batchSize, Action<string> log)
{
    /// <summary>受影响的店铺、本批新收到的买家消息。在后台线程触发。</summary>
    public event Action<IReadOnlyCollection<string>, IReadOnlyList<ChatMessageEvent>>? Changed;

    /// <summary>收到连接状态事件携带的最新（店铺ID、店铺名、客服昵称）列表时在后台线程触发，用于自动同步改名后的店铺。</summary>
    public event Action<IReadOnlyList<(string ShopId, string ShopName, string Agent)>>? ShopIdentities;

    /// <summary>入库前改写消息的判别结果（如把本软件自动回复的消息改为 Automatic）。在后台线程调用。</summary>
    public Func<ChatMessageEvent, ChatMessageEvent>? Classify { get; set; }

    /// <summary>每 10 分钟淘汰一次 24 小时无活动的会话。</summary>
    private DateTimeOffset lastPrune = DateTimeOffset.Now;

    public async Task RunAsync(CancellationToken ct)
    {
        var batch = new List<FeigeEvent>(batchSize);
        while (await reader.WaitToReadAsync(ct))
        {
            batch.Clear();
            var deadline = DateTime.UtcNow + batchWindow;
            while (batch.Count < batchSize)
            {
                if (reader.TryRead(out var e)) { batch.Add(e); continue; }
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(remaining);
                try { if (!await reader.WaitToReadAsync(wait.Token)) break; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            }
            Process(batch);
        }
    }

    private void Process(List<FeigeEvent> batch)
    {
        var affected = new HashSet<string>();
        var buyers = new List<ChatMessageEvent>();
        var msgsToSave = new List<ChatMessageEvent>();
        List<(string ShopId, string ShopName, string Agent)>? identities = null;
        IReadOnlyList<ConversationRow> dirtyRows;
        lock (inbox)
        {
            foreach (var raw in batch)
            {
                var e = raw;
                try
                {
                    Validate(e);
                    if (e is ChatMessageEvent seenCheck && inbox.HasSeen(seenCheck.ShopId, seenCheck.Conversation, seenCheck.ServerMessageId))
                        continue;
                    if (e is ChatMessageEvent cm && Classify is { } classify) e = classify(cm);
                    var shops = inbox.Apply(e);
                    if (e is ChatMessageEvent m)
                    {
                        if (m.Sender is SenderKind.Buyer or SenderKind.HumanAgent or SenderKind.Automatic)
                            msgsToSave.Add(m);
                        if (shops.Count > 0 && (m.Sender == SenderKind.Buyer || (m.Sender == SenderKind.System && m.OpensCountdown)))
                            buyers.Add(m);
                    }
                    if (e is ShopStatusEvent se)
                    {
                        affected.Add(se.ShopId);
                        if (!string.IsNullOrWhiteSpace(se.ShopName) || !string.IsNullOrWhiteSpace(se.Agent))
                        {
                            identities ??= [];
                            identities.Add((se.ShopId, se.ShopName, se.Agent));
                        }
                    }
                    affected.UnionWith(shops);
                }
                catch (Exception ex)
                {
                    log($"事件处理失败（{e.GetType().Name} 店铺 {e.ShopId}）：{ex.Message}");
                }
            }
            if (buyers.Count > 0)
            {
                // 过滤同批（如 301 历史补拉）中已被后续真人回复覆盖的旧消息，并去重同会话的接入占位与真买家消息
                buyers.RemoveAll(m => !inbox.IsMessageStillUnreplied(m.ShopId, m.Conversation, m.At));
                if (buyers.Count > 1)
                {
                    var realBuyerConvs = buyers.Where(m => m.Sender == SenderKind.Buyer).Select(m => (m.ShopId, m.Conversation)).ToHashSet();
                    if (realBuyerConvs.Count > 0)
                        buyers.RemoveAll(m => m.Sender != SenderKind.Buyer && realBuyerConvs.Contains((m.ShopId, m.Conversation)));
                }
            }
            if (DateTimeOffset.Now - lastPrune > TimeSpan.FromMinutes(10))
            {
                lastPrune = DateTimeOffset.Now;
                inbox.Prune(lastPrune, TimeSpan.FromHours(24));
            }
            dirtyRows = inbox.Dirty();
        }

        // 在收件箱锁外按整批单事务落库（减少磁盘同步次数，也不阻塞界面刷新读取收件箱）；若批事务异常则逐行兜底
        if (msgsToSave.Count > 0 || dirtyRows.Count > 0)
        {
            try
            {
                convs.Db.RunInTransaction(tx =>
                {
                    foreach (var m in msgsToSave)
                        msgs.Add(m.ShopId, m.Conversation, m.ServerMessageId, m.Sender.ToString(), StoredText(m), m.At, tx: tx);
                    foreach (var row in dirtyRows)
                        convs.Upsert(row, tx: tx);
                });
            }
            catch (Exception batchEx)
            {
                log($"批量保存状态出错，回退逐条保存：{batchEx.Message}");
                foreach (var m in msgsToSave)
                {
                    try { msgs.Add(m.ShopId, m.Conversation, m.ServerMessageId, m.Sender.ToString(), StoredText(m), m.At); }
                    catch (Exception ex) { log($"保存消息失败（店铺 {m.ShopId}）：{ex.Message}"); }
                }
                foreach (var row in dirtyRows)
                {
                    try { convs.Upsert(row); }
                    catch (Exception ex) { log($"保存会话状态失败（店铺 {row.ShopId}）：{ex.Message}"); }
                }
            }
        }

        if (identities is { Count: > 0 })
        {
            try { ShopIdentities?.Invoke(identities); }
            catch (Exception ex) { log($"同步店铺名称失败：{ex.Message}"); }
        }

        if (affected.Count > 0 || buyers.Count > 0) Changed?.Invoke(affected, buyers);
    }

    private static string StoredText(ChatMessageEvent m) =>
        m.GoodsTitle != "" && m.Preview == "[商品卡片]" ? $"[商品卡片：{m.GoodsTitle}]" : m.Preview;

    /// <summary>格式不完整的事件整条丢弃（不进入收件箱），避免污染状态。</summary>
    private static void Validate(FeigeEvent e)
    {
        if (string.IsNullOrEmpty(e.ShopId)) throw new InvalidDataException("缺少店铺 ID");
        if (e is ChatMessageEvent m && (m.Conversation is null or "" || m.ServerMessageId is null or "" || m.Nickname is null || m.Preview is null || m.Ticket is null))
            throw new InvalidDataException("消息字段不完整");
        if (e is ConversationEndedEvent c && c.Conversation is null or "")
            throw new InvalidDataException("缺少会话 ID");
    }
}
