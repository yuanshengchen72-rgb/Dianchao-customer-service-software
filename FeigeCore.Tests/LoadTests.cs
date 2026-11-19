using System.Diagnostics;
using FeigeCore.Inbox;
using FeigeCore.Store;

namespace FeigeCore.Tests;

[Trait("Category", "Load")]
public sealed class LoadTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-load-" + Guid.NewGuid().ToString("N"));
    private readonly WorkbenchDb db;

    public LoadTests()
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

    [Fact]
    public async Task ThreeHundredShopsBurstIsProcessedWithFastBatches()
    {
        var t0 = DateTimeOffset.Now;
        var ch = EventChannel.Create();
        var inbox = new InboxService([]);
        var pump = new EventPump(ch.Reader, inbox, new ConversationRepository(db), new MessageRepository(db), TimeSpan.FromMilliseconds(200), 100, _ => { });
        var batchTimes = new List<double>();
        var reported = 0;
        var sw = new Stopwatch();
        pump.Changed += (_, msgs) => { reported += msgs.Count; };
        var run = pump.RunAsync(CancellationToken.None);
        // 300 店 × 每店 20 条，分 3 个会话
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
            for (var s = 0; s < 300; s++)
                await ch.Writer.WriteAsync(new ChatMessageEvent($"s{s}", $"c{s}-{i % 3}", $"m{s}-{i}", SenderKind.Buyer, "买家", $"消息{i}", 1000, t0.AddMilliseconds(i * 300 + s), "tk"));
        ch.Writer.Complete();
        await run.WaitAsync(TimeSpan.FromSeconds(60));
        watch.Stop();
        Assert.Equal(6000, reported);

        // 界面读取（列表刷新）耗时：300 店全部等待时的筛选排序
        var rows = Enumerable.Range(0, 300).Select(s => new ShopRow($"s{s}", $"店{s}", "a", "小贰", null, "", 0, false)).ToList();
        var states = rows.ToDictionary(r => r.ShopId, _ => ShopConnState.Online);
        for (var k = 0; k < 20; k++)
        {
            sw.Restart();
            lock (inbox) ShopListQuery.Filter(rows, NavView.Waiting, "", null, states, inbox);
            batchTimes.Add(sw.Elapsed.TotalMilliseconds);
        }
        batchTimes.Sort();
        var p95 = batchTimes[(int)(batchTimes.Count * 0.95) - 1];
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "feige-load-result.txt"),
            $"{DateTime.Now:O} 6000 events in {watch.ElapsedMilliseconds} ms; list refresh P95 {p95:N1} ms\n");
        Assert.True(p95 < 50, $"列表刷新 P95 {p95:N1} ms 超过 50 ms");
    }

    [Fact]
    public void ListReadsStayFastWithFiftyThousandConversations()
    {
        var t0 = DateTimeOffset.Now.AddHours(-40); // 全部历史会话都早于 24 小时
        var inbox = new InboxService([]);
        var n = 0;
        // 5 万个已回复的历史会话 + 300 个等待中的会话
        for (var i = 0; i < 50_000; i++)
        {
            var shop = $"s{i % 300}";
            inbox.Apply(new ChatMessageEvent(shop, $"h{i}", $"b{n++}", SenderKind.Buyer, "买家", "在吗", 1000, t0.AddSeconds(i), "tk"));
            inbox.Apply(new ChatMessageEvent(shop, $"h{i}", $"r{n++}", SenderKind.HumanAgent, "", "好的", 1000, t0.AddSeconds(i + 1), "tk"));
        }
        for (var s = 0; s < 300; s++)
            inbox.Apply(new ChatMessageEvent($"s{s}", $"w{s}", $"w{n++}", SenderKind.Buyer, "买家", "在吗", 1000, DateTimeOffset.Now, "tk"));
        inbox.Dirty();

        var rows = Enumerable.Range(0, 300).Select(s => new ShopRow($"s{s}", $"店{s}", "a", "小贰", null, "", 0, false)).ToList();
        var states = rows.ToDictionary(r => r.ShopId, _ => ShopConnState.Online);
        var times = new List<double>();
        var sw = new Stopwatch();
        for (var k = 0; k < 10; k++)
        {
            sw.Restart();
            ShopListQuery.Filter(rows, NavView.All, "", null, states, inbox);
            foreach (var r in rows) inbox.Get(r.ShopId);
            inbox.Waiting();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Assert.True(times[^2] < 50, $"5 万会话时列表读取 P90 {times[^2]:N1} ms 超过 50 ms");

        // 淘汰 24 小时无活动且不在等待的会话，等待中的保留
        var removed = inbox.Prune(DateTimeOffset.Now, TimeSpan.FromHours(24));
        Assert.True(removed > 40_000, $"只淘汰了 {removed} 个");
        Assert.Equal(300, inbox.Waiting().Count);
    }
}
