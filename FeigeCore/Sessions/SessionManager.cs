using System.Collections.Concurrent;
using System.Threading.Channels;

namespace FeigeCore.Sessions;

/// <summary>一家店的连接（ShopListener 实现；测试可替换）。</summary>
public interface IShopConnection
{
    string ShopId { get; }
    ShopConnState State { get; }
    AgentStatus? Status { get; }
    Task RunAsync(CancellationToken ct);
    Task<StatusResult> SetStatusAsync(AgentStatus status, CancellationToken ct);

    /// <summary>用带本店 Cookie 和飞鸽页面请求头的 HttpClient 调用后台接口。</summary>
    Task<T> WithHttpAsync<T>(Func<HttpClient, Task<T>> action) => throw new NotSupportedException();
}

public static class GapPolicy
{
    public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(30);

    /// <summary>断开超过 30 秒后重连：期间的消息可能没收到。</summary>
    public static bool MaybeMissed(DateTimeOffset? disconnectedAt, DateTimeOffset reconnectedAt) =>
        disconnectedAt is { } d && reconnectedAt - d > Threshold;
}

/// <summary>每店一条长连接的生命周期管理：启动（错开）、重启、停止。连接异常只影响该店。</summary>
public sealed class SessionManager(Func<ShopRecord, IShopConnection> factory, Action<string> log) : IAsyncDisposable, FeigeCore.Robot.IRobotApi
{
    private sealed record Running(IShopConnection Connection, CancellationTokenSource Cts, Task Task);

    private readonly ConcurrentDictionary<string, Running> running = new();
    private readonly object gate = new();
    private readonly CancellationTokenSource disposed = new();

    /// <summary>用账号库和公共配置创建真实监听（事件写入 <paramref name="events"/>）。</summary>
    public static SessionManager Create(ShopVault vault, CommonConfig common, ChannelWriter<FeigeEvent> events, Action<string> log, bool setOnline)
    {
        var relogin = new AccountRelogin(vault, common.UserAgent, log);
        return new SessionManager(shop =>
        {
            var jar = vault.LoadShop(shop.ShopId) ?? new System.Net.CookieContainer();
            return new ShopListener(shop.ShopId, jar, () => relogin.ReloginAsync(shop, CancellationToken.None), common, log,
                e => { if (!events.TryWrite(e)) events.WriteAsync(e).AsTask().Wait(); }) { SetOnline = setOnline };
        }, log);
    }

    public IReadOnlyDictionary<string, ShopConnState> States =>
        running.ToDictionary(kv => kv.Key, kv => kv.Value.Connection.State);

    public IReadOnlyDictionary<string, AgentStatus?> AgentStatuses =>
        running.ToDictionary(kv => kv.Key, kv => kv.Value.Connection.Status);

    /// <summary>修改一家店的客服接待状态；该店未连接时返回失败。</summary>
    public Task<StatusResult> SetStatusAsync(string shopId, AgentStatus status, CancellationToken ct) =>
        running.TryGetValue(shopId, out var r)
            ? r.Connection.SetStatusAsync(status, ct)
            : Task.FromResult(new StatusResult(false, "该店铺没有连接"));

    // ───── 智能客服开关（IRobotApi）；该店未连接时读取返回 null、修改返回失败 ─────

    public Task<bool?> IsOpenAsync(string shopId, CancellationToken ct) =>
        running.TryGetValue(shopId, out var r) ? r.Connection.WithHttpAsync(h => FeigeCore.Robot.RobotClient.IsOpenAsync(h, ct)) : Task.FromResult<bool?>(null);

    public Task<string[]?> OpenScenesAsync(string shopId, CancellationToken ct) =>
        running.TryGetValue(shopId, out var r) ? r.Connection.WithHttpAsync(h => FeigeCore.Robot.RobotClient.OpenScenesAsync(h, ct)) : Task.FromResult<string[]?>(null);

    public Task<StatusResult> CloseAsync(string shopId, CancellationToken ct) =>
        running.TryGetValue(shopId, out var r) ? r.Connection.WithHttpAsync(h => FeigeCore.Robot.RobotClient.CloseAsync(h, ct)) : Task.FromResult(new StatusResult(false, "该店铺没有连接"));

    public Task<StatusResult> OpenAsync(string shopId, string[] scenes, CancellationToken ct) =>
        running.TryGetValue(shopId, out var r) ? r.Connection.WithHttpAsync(h => FeigeCore.Robot.RobotClient.OpenAsync(h, scenes, ct)) : Task.FromResult(new StatusResult(false, "该店铺没有连接"));

    public void Start(ShopRecord shop) => Start(shop, TimeSpan.Zero);

    /// <summary>批量启动，每家间隔 50 毫秒错开握手（300 家约 15 秒）。</summary>
    public void StartAll(IEnumerable<ShopRecord> shops)
    {
        var i = 0;
        foreach (var s in shops) Start(s, TimeSpan.FromMilliseconds(50 * i++));
    }

    private void Start(ShopRecord shop, TimeSpan delay)
    {
        lock (gate)
        {
            if (disposed.IsCancellationRequested || running.ContainsKey(shop.ShopId)) return;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token);
            var connection = factory(shop);
            var task = Task.Run(async () =>
            {
                try
                {
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token);
                    await connection.RunAsync(cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { log($"[{shop.ShopName}] 连接任务异常退出：{ex.Message}"); }
            });
            running[shop.ShopId] = new Running(connection, cts, task);
        }
    }

    /// <summary>停掉并移除一家店的连接（退出店铺时）。</summary>
    public async Task StopAsync(string shopId)
    {
        if (!running.TryRemove(shopId, out var old)) return;
        old.Cts.Cancel();
        try { await old.Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
    }

    /// <summary>停掉该店连接并用最新登录资料重新启动（重新登录后调用）。</summary>
    public async Task RestartAsync(ShopRecord shop)
    {
        if (running.TryRemove(shop.ShopId, out var old))
        {
            old.Cts.Cancel();
            try { await old.Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        }
        Start(shop);
    }

    public async ValueTask DisposeAsync()
    {
        disposed.Cancel();
        var tasks = running.Values.Select(r => r.Task).ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
    }
}
