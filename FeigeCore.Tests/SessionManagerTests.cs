using FeigeCore.Sessions;

namespace FeigeCore.Tests;

public class SessionManagerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");

    [Fact]
    public void GapPolicyFlagsOnlyGapsOver15Minutes()
    {
        Assert.False(GapPolicy.MaybeMissed(T0, T0.AddSeconds(31)));
        Assert.False(GapPolicy.MaybeMissed(T0, T0.AddMinutes(15)));
        Assert.True(GapPolicy.MaybeMissed(T0, T0.AddMinutes(15).AddSeconds(1)));
        Assert.False(GapPolicy.MaybeMissed(null, T0));
    }

    private sealed class FakeConnection(string shopId) : IShopConnection
    {
        public string ShopId { get; } = shopId;
        public ShopConnState State { get; set; } = ShopConnState.Connecting;
        public AgentStatus? Status { get; set; }
        public Task<StatusResult> SetStatusAsync(AgentStatus status, CancellationToken ct)
        {
            Status = status;
            return Task.FromResult(new StatusResult(true, ""));
        }
        public int Runs;
        public async Task RunAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        }
    }

    private static ShopRecord Shop(string id) => new() { ShopId = id, ShopName = "店" + id, Status = "已登录" };

    [Fact]
    public async Task StartingSameShopTwiceCreatesOneConnection()
    {
        var created = new List<FakeConnection>();
        await using var mgr = new SessionManager(s => { var c = new FakeConnection(s.ShopId); lock (created) created.Add(c); return c; }, _ => { });
        mgr.Start(Shop("1"));
        mgr.Start(Shop("1"));
        mgr.StartAll([Shop("1"), Shop("2")]);
        await Task.Delay(300);
        Assert.Equal(2, created.Count);
        Assert.Equal(2, mgr.States.Count);
    }

    [Fact]
    public async Task SetStatusGoesToThatShopOnly()
    {
        var created = new List<FakeConnection>();
        await using var mgr = new SessionManager(s => { var c = new FakeConnection(s.ShopId); lock (created) created.Add(c); return c; }, _ => { });
        mgr.StartAll([Shop("1"), Shop("2")]);
        await Task.Delay(200);
        Assert.True((await mgr.SetStatusAsync("2", AgentStatus.Rest, CancellationToken.None)).Ok);
        Assert.Equal(AgentStatus.Rest, mgr.AgentStatuses["2"]);
        Assert.Null(mgr.AgentStatuses["1"]);
        Assert.False((await mgr.SetStatusAsync("9", AgentStatus.Online, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task RestartReplacesTheConnection()
    {
        var created = new List<FakeConnection>();
        await using var mgr = new SessionManager(s => { var c = new FakeConnection(s.ShopId); lock (created) created.Add(c); return c; }, _ => { });
        mgr.Start(Shop("1"));
        await Task.Delay(100);
        await mgr.RestartAsync(Shop("1"));
        await Task.Delay(100);
        Assert.Equal(2, created.Count);
        Assert.Single(mgr.States);
    }
}
