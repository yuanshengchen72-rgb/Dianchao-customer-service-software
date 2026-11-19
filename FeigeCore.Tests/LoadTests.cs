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
}
