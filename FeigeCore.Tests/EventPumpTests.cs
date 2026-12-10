using System.Threading.Channels;
using FeigeCore.Inbox;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public sealed class EventPumpTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-pump-" + Guid.NewGuid().ToString("N"));
    private readonly WorkbenchDb db;

    public EventPumpTests()
    {
        Directory.CreateDirectory(dir);
        db = WorkbenchDb.Open(Path.Combine(dir, "w.db"), _ => { });
    }

    public void Dispose()
    {
        db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static ChatMessageEvent Buyer(int shop, int i) =>
        new($"s{shop}", $"c{shop}-{i % 3}", $"m{shop}-{i}", SenderKind.Buyer, "买家", $"消息{i}", 1000, T0.AddMilliseconds(i), "tk");

    private (EventPump pump, InboxService inbox, List<string> logs) Create(Channel<FeigeEvent> ch, TimeSpan window)
    {
        var inbox = new InboxService([]);
        var logs = new List<string>();
        var pump = new EventPump(ch.Reader, inbox, new ConversationRepository(db), new MessageRepository(db), window, 100, l => { lock (logs) logs.Add(l); });
        return (pump, inbox, logs);
    }

    [Fact]
    public async Task TenThousandEventsAreAllProcessed()
    {
        var ch = EventChannel.Create();
        var (pump, inbox, _) = Create(ch, TimeSpan.FromMilliseconds(200));
        var reported = 0;
        pump.Changed += (_, msgs) => Interlocked.Add(ref reported, msgs.Count);
        using var cts = new CancellationTokenSource();
        var run = pump.RunAsync(cts.Token);
        for (var i = 0; i < 10_000; i++) await ch.Writer.WriteAsync(Buyer(i % 300, i));
        ch.Writer.Complete();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(10_000, reported);
        lock (inbox) Assert.Equal(300, inbox.Waiting().Count);
    }

    [Fact]
    public async Task EventsWithinOneWindowRaiseOneChange()
    {
        var ch = EventChannel.Create();
        var (pump, _, _) = Create(ch, TimeSpan.FromMilliseconds(500));
        var changes = 0;
        pump.Changed += (_, _) => Interlocked.Increment(ref changes);
        for (var i = 0; i < 50; i++) await ch.Writer.WriteAsync(Buyer(1, i));
        ch.Writer.Complete();
        await pump.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task DatabaseMatchesInboxAfterProcessing()
    {
        var ch = EventChannel.Create();
        var (pump, inbox, _) = Create(ch, TimeSpan.FromMilliseconds(50));
        await ch.Writer.WriteAsync(Buyer(1, 0));
        await ch.Writer.WriteAsync(Buyer(2, 0));
        await ch.Writer.WriteAsync(new ChatMessageEvent("s1", "c1-0", "r1", SenderKind.HumanAgent, "", "好的", 1000, T0.AddSeconds(5), "tk"));
        ch.Writer.Complete();
        await pump.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var waitingInDb = new ConversationRepository(db).Waiting().Select(r => r.ShopId).ToArray();
        string[] waitingInInbox;
        lock (inbox) waitingInInbox = inbox.Waiting().Select(s => s.ShopId).ToArray();
        Assert.Equal(["s2"], waitingInDb);
        Assert.Equal(waitingInInbox, waitingInDb);
        Assert.Equal(2, new MessageRepository(db).Recent("s1", "c1-0").Count);
    }

    [Fact]
    public async Task BadEventIsSkippedAndLaterEventsStillProcessed()
    {
        var ch = EventChannel.Create();
        var (pump, inbox, logs) = Create(ch, TimeSpan.FromMilliseconds(50));
        await ch.Writer.WriteAsync(new ChatMessageEvent("s1", "c1", "bad", SenderKind.Buyer, "买家", null!, 1000, T0, "tk"));
        await ch.Writer.WriteAsync(Buyer(2, 0));
        ch.Writer.Complete();
        await pump.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        lock (inbox) Assert.Contains(inbox.Waiting(), s => s.ShopId == "s2");
        Assert.Contains(logs, l => l.Contains("事件处理失败"));
    }

    [Fact]
    public async Task ClassifyKeepsBuyerWaitingAfterAutoReply()
    {
        var ch = EventChannel.Create();
        var (pump, inbox, _) = Create(ch, TimeSpan.FromMilliseconds(50));
        pump.Classify = m => m.Preview == "自动话术" ? m with { Sender = SenderKind.Automatic } : m;
        using var cts = new CancellationTokenSource();
        var run = pump.RunAsync(cts.Token);
        await ch.Writer.WriteAsync(Buyer(1, 0));
        await ch.Writer.WriteAsync(new ChatMessageEvent("s1", "c1-0", "r1", SenderKind.HumanAgent, "", "自动话术", 1000, T0.AddSeconds(1), "tk"));
        ch.Writer.Complete();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        lock (inbox) Assert.Equal(1, inbox.Get("s1")!.WaitingBuyers);
    }

    [Fact]
    public async Task PureAllocationAlertsUiWhileAlreadyAnswered301BatchDoesNotRing()
    {
        var ch = EventChannel.Create();
        var (pump, inbox, _) = Create(ch, TimeSpan.FromMilliseconds(80));
        var alerted = new List<ChatMessageEvent>();
        pump.Changed += (_, msgs) => { lock (alerted) alerted.AddRange(msgs); };

        using var cts = new CancellationTokenSource();
        var run = pump.RunAsync(cts.Token);

        // 场景 A：301 补拉回一对已由人工回复的历史问答 -> 不应触发新消息响铃
        await ch.Writer.WriteAsync(new ChatMessageEvent("s1", "c-old", "m1", SenderKind.Buyer, "老客", "在吗", 1000, T0, "tk"));
        await ch.Writer.WriteAsync(new ChatMessageEvent("s1", "c-old", "m2", SenderKind.HumanAgent, "", "在的亲", 1000, T0.AddSeconds(5), "tk"));

        // 场景 B：智能客服转人工接入但买家未再打第二句话 -> 必须立即提醒界面响铃与亮红标
        await ch.Writer.WriteAsync(new ChatMessageEvent("s2", "c-new", "assign-9", SenderKind.System, "", "客服小贰接入", 1000,
            T0.AddSeconds(10), "tk", OpensCountdown: true));

        ch.Writer.Complete();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        lock (alerted)
        {
            var only = Assert.Single(alerted);
            Assert.Equal("s2", only.ShopId);
            Assert.Equal("assign-9", only.ServerMessageId);
        }
        lock (inbox)
        {
            Assert.Null(inbox.Get("s1"));
            Assert.Equal(1, inbox.Get("s2")!.WaitingBuyers);
        }
    }
}
