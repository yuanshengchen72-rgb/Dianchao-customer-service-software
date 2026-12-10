using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Sessions;

public sealed class LoginExpiredException(string message) : Exception(message);

public sealed record CommonConfig(string UserAgent, string SdkVersion, string SdkBuild, List<string[]> Env);

/// <summary>
/// 一家店的长连接：取凭证 → 连接 → 30 秒同步 + 2 分钟巡检接待状态 → 解析推送（<see cref="PushParser"/>），
/// 75 秒收帧看门狗防半开假死，断线自动重连。只读，不发已读。所有消息与连接状态都通过 onEvent 输出。
/// </summary>
public sealed class ShopListener(string shopId, CookieContainer? initialCookies, Func<Task<CookieContainer?>> reloadCookies,
    CommonConfig common, Action<string> log, Action<FeigeEvent> onEvent,
    Action<string>? onRelogin = null, Func<CookieContainer?>? loadInitialCookies = null) : IShopConnection
{
    /// <summary>超过该时长未收到服务端任何帧（正常每 30 秒同步必有应答）视为半开假死，主动断开重连。</summary>
    public static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(75);

    private CookieContainer? cookies = initialCookies;
    private DateTimeOffset? disconnectedAt;
    private long downSinceUtcTicks;
    private int unknownLogged;
    public bool LoginExpired { get; private set; }
    public string ShopId { get; private set; } = shopId;
    public string ShopName { get; private set; } = "";
    public string Agent { get; private set; } = "";
    public bool Connected { get; private set; }
    public ShopConnState State { get; private set; } = ShopConnState.Connecting;
    public DateTimeOffset? DownSince
    {
        get
        {
            var ticks = Interlocked.Read(ref downSinceUtcTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }
    /// <summary>本店客服接待状态（连接后读取；手动修改后更新）。</summary>
    public AgentStatus? Status { get; private set; }
    private string agentToutiaoId = "";
    private bool onlineApplied;
    public int Reconnects { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>连接后把该客服设为在线（POST /backstage/uponlineservice {status:1}，与飞鸽页面「上线」相同）。</summary>
    public bool SetOnline { get; init; }
    private ulong seq = 10000;
    private volatile Func<ulong, string, CancellationToken, Task<bool>>? activePullHistory;

    private HttpClient CreateHttp()
    {
        cookies ??= loadInitialCookies?.Invoke() ?? new CookieContainer();
        var http = new HttpClient(DirectNet.CreateHandler(cookies));
        http.DefaultRequestHeaders.UserAgent.ParseAdd(common.UserAgent);
        http.DefaultRequestHeaders.Referrer = new Uri(SecretVault.Get("feige_workspace_url"));
        http.DefaultRequestHeaders.Add("Origin", SecretVault.Get("feige_im_origin"));
        http.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
        http.Timeout = TimeSpan.FromSeconds(20);
        return http;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            var connectedAt = DateTime.UtcNow;
            if (LoginExpired)
            {
                CookieContainer? fresh = null;
                try { fresh = await reloadCookies(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log($"[{Label}] 重新登录失败：{ex.Message}"); }
                if (fresh != null)
                {
                    cookies = fresh;
                    onRelogin?.Invoke(ShopId);
                    log($"[{Label}] 已重新登录，重试连接");
                }
                else
                {
                    LastError = "子账号登录失效，等待重新登录";
                    MarkDown(ShopConnState.LoginExpired);
                    try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { break; }
                    continue;
                }
            }
            try
            {
                using var http = CreateHttp();
                await RunOnceAsync(http, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (LoginExpiredException ex)
            {
                var first = !LoginExpired;
                if (first) log($"[{Label}] 登录已失效：{ex.Message}，正在用子账号重新登录");
                LoginExpired = true;
                LastError = "登录失效，等待重新登录";
                MarkDown(ShopConnState.LoginExpired);
                if (!first)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { break; }
                }
                continue;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                log($"[{Label}] 连接中断：{LastError}");
            }
            MarkDown(LoginExpired ? ShopConnState.LoginExpired : ShopConnState.Disconnected);
            if (ct.IsCancellationRequested) break;
            // 稳定连接过一段时间后再断，重置退避
            if (DateTime.UtcNow - connectedAt > TimeSpan.FromMinutes(2)) backoff = TimeSpan.FromSeconds(2);
            Reconnects++;
            var wait = backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromSeconds(Math.Min(120, backoff.TotalSeconds * 2));
        }
    }

    private string Label => ShopName == "" ? ShopId : ShopName;

    /// <summary>修改本店客服接待状态（在线 / 小休 / 离线）。</summary>
    public async Task<StatusResult> SetStatusAsync(AgentStatus status, CancellationToken ct)
    {
        using var http = CreateHttp();
        var r = await AgentStatusClient.SetAsync(http, status, ct);
        if (r.Ok)
        {
            Status = status;
            onlineApplied = true;
            log($"[{Label}] 客服状态改为{AgentStatusText.Of(status)}");
        }
        return r;
    }

    public async Task<T> WithHttpAsync<T>(Func<HttpClient, Task<T>> action)
    {
        using var http = CreateHttp();
        return await action(http);
    }

    public async Task<(string ShopName, string Agent)?> FetchIdentityAsync(CancellationToken ct)
    {
        try
        {
            using var http = CreateHttp();
            var user = await GetJsonAsync(http, SecretVault.Get("feige_currentuser_url"), ct);
            var latestName = user.TryGetProperty("ShopName", out var sn) ? sn.GetString()?.Trim() ?? "" : "";
            var latestAgent = user.TryGetProperty("CustomerServiceInfo", out var ci) && ci.TryGetProperty("screen_name", out var scr)
                ? scr.GetString()?.Trim() ?? "" : "";
            if (latestName != "") ShopName = latestName;
            if (latestAgent != "") Agent = latestAgent;
            if (Connected && (latestName != "" || latestAgent != ""))
                onEvent(new ShopStatusEvent(ShopId, ShopName, Agent, State, LastError, false, DateTimeOffset.Now));
            return latestName == "" && latestAgent == "" ? null : (ShopName, Agent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> PullConversationHistoryAsync(string convId, string ticket, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ticket) || !ulong.TryParse(convId, out var convShortId) || convShortId == 0)
            return false;
        var fn = activePullHistory;
        if (fn == null) return false;
        try { return await fn(convShortId, ticket, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    private void MarkDown(ShopConnState state)
    {
        var now = DateTimeOffset.Now;
        if (Connected || State != state)
        {
            disconnectedAt ??= now;
            Interlocked.CompareExchange(ref downSinceUtcTicks, now.UtcTicks, 0);
            onEvent(new ShopStatusEvent(ShopId, ShopName, Agent, state, LastError, false, now));
        }
        else if (Interlocked.Read(ref downSinceUtcTicks) == 0)
        {
            disconnectedAt ??= now;
            Interlocked.CompareExchange(ref downSinceUtcTicks, now.UtcTicks, 0);
        }
        Connected = false;
        State = state;
    }

    /// <summary>判断飞鸽 HTTP 响应是否代表登录态已失效（识别常见失效码、401/403、登录跳转页与含失效关键词的提示）。</summary>
    public static bool IsAuthExpiredResponse(HttpStatusCode status, string body, string? code = null, string? msg = null)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return true;
        if (code == "0")
            return false;
        if (!string.IsNullOrEmpty(code) && code is "10005" or "10006" or "10008" or "401" or "403")
            return true;
        if (!string.IsNullOrEmpty(msg) &&
            (msg.Contains("登录", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("过期", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("失效", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("unauth", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("login", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("cookie", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (string.IsNullOrEmpty(code) && !string.IsNullOrWhiteSpace(body))
        {
            var trimmed = body.TrimStart();
            if (trimmed.StartsWith("<", StringComparison.Ordinal) &&
                (trimmed.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains("登录", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains("passport", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var res = await http.GetAsync(url, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        JsonElement root;
        try { root = JsonDocument.Parse(body).RootElement; }
        catch (JsonException)
        {
            if (IsAuthExpiredResponse(res.StatusCode, body))
                throw new LoginExpiredException($"{new Uri(url).AbsolutePath} 登录态失效（HTTP {(int)res.StatusCode}）");
            throw new InvalidOperationException($"{new Uri(url).AbsolutePath} 非 JSON（HTTP {(int)res.StatusCode}）");
        }
        var code = root.TryGetProperty("code", out var c) ? c.ToString() : "?";
        var msg = root.TryGetProperty("msg", out var m) ? m.ToString() : "";
        if (code != "0" && IsAuthExpiredResponse(res.StatusCode, body, code, msg))
            throw new LoginExpiredException($"code={code} {msg}".Trim());
        if (code != "0")
            throw new InvalidOperationException($"{new Uri(url).AbsolutePath} code={code} {msg}（可能登录失效）");
        return root.GetProperty("data");
    }

    private async Task RunOnceAsync(HttpClient http, CancellationToken ct)
    {
        var user = await GetJsonAsync(http, SecretVault.Get("feige_currentuser_url"), ct);
        ShopId = user.GetProperty("ShopId").ToString();
        ShopName = user.GetProperty("ShopName").GetString() ?? ShopId;
        var info = user.GetProperty("CustomerServiceInfo");
        var deviceId = info.GetProperty("id").ToString();
        var agent = info.GetProperty("screen_name").GetString() ?? "";
        Agent = agent;
        agentToutiaoId = AgentStatusClient.AgentIdOf(user);

        var link = await GetJsonAsync(http, SecretVault.Get("feige_get_link_url"), ct);
        var token = link.GetProperty("token").GetString()!;
        var sign = link.GetProperty("pigeon_sign").GetString()!;
        var appId = link.GetProperty("appId").ToString();
        var frontier = link.GetProperty("frontierConfig");
        var fpId = frontier.GetProperty("fpId").ToString();
        var appKey = frontier.GetProperty("appKey").GetString()!;
        var wsBase = link.GetProperty("websocketUrl").GetString()!;
        var accessKey = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(fpId + appKey + deviceId + SecretVault.Get("feige_ws_salt"))));
        var url = $"{wsBase}?token={Uri.EscapeDataString(token)}&aid={appId}&fpid={fpId}&device_id={deviceId}" +
                  $"&access_key={accessKey}&device_platform=web&version_code=10000&pigeon_source=web" +
                  $"&PIGEON_BIZ_TYPE=2&pigeon_sign={Uri.EscapeDataString(sign)}";

        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.RemoteCertificateValidationCallback = DirectNet.ValidateGenuineCertificate;
        ws.Options.Cookies = cookies;
        ws.Options.SetRequestHeader("Origin", SecretVault.Get("feige_im_origin"));
        ws.Options.SetRequestHeader("User-Agent", common.UserAgent);
        ws.Options.AddSubProtocol("pbbp2");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(20));
            await ws.ConnectAsync(new Uri(url), connectCts.Token);
        }
        Connected = true;
        State = ShopConnState.Online;
        LoginExpired = false;
        LastError = "";
        var now = DateTimeOffset.Now;
        var maybeMissed = GapPolicy.MaybeMissed(disconnectedAt, now);
        disconnectedAt = null;
        Interlocked.Exchange(ref downSinceUtcTicks, 0);
        onEvent(new ShopStatusEvent(ShopId, ShopName, agent, ShopConnState.Online, "", maybeMissed, now));
        var statusNote = "";
        // 自动上线只在本次运行第一次连上时做一次，断线重连不覆盖客服手动设的小休/离线
        if (SetOnline && !onlineApplied)
        {
            var r = await AgentStatusClient.SetAsync(http, AgentStatus.Online, ct);
            onlineApplied = r.Ok;
            statusNote = r.Ok ? "，已设为在线" : $"，设为在线失败 {r.Message}";
        }
        Status = await AgentStatusClient.GetAsync(http, agentToutiaoId, agent, ct);
        log($"[{ShopName}] 已连接（店铺 {ShopId}，客服 {agent}{statusNote}）");

        byte[] WrapImFrame(int cmd, ulong inbox, PbWriter body)
        {
            var nextSeq = Interlocked.Increment(ref seq);
            var inner = new PbWriter()
                .Varint(1, (ulong)cmd).Varint(2, nextSeq).Str(3, common.SdkVersion).Str(4, token)
                .Varint(5, 3).Varint(6, inbox).Str(7, common.SdkBuild)
                .Msg(8, body)
                .Str(9, deviceId).Str(11, "web");
            foreach (var kv in common.Env)
                inner.Kv(15, kv[0], kv[0] switch { "pigeon_sign" => sign, "session_did" => deviceId, _ => kv[1] });
            inner.Varint(18, 2);
            return new PbWriter()
                .Varint(1, nextSeq).Varint(2, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Varint(3, 10001).Varint(4, 1)
                .Kv(5, "pigeon_source", "web").Kv(5, "PIGEON_BIZ_TYPE", "2").Kv(5, "pigeon_sign", sign)
                .Str(7, "pb").Bytes(8, inner.ToArray()).ToArray();
        }

        byte[] Build16001(ulong inbox) =>
            WrapImFrame(16001, inbox, new PbWriter().Msg(16001, new PbWriter().Varint(1, 0).Varint(3, 200)));

        // 只读拉取会话最新 20 条消息（绝不发送 2002/604 已读回执，保留飞鸽未读红点）
        byte[] Build301(ulong convShortId, string ticket, int limit = 20) =>
            WrapImFrame(301, 3, new PbWriter().Msg(301, new PbWriter()
                .Str(1, ticket).Varint(2, 11).Varint(3, convShortId)
                .Varint(4, 1).Varint(5, 0).Varint(6, (ulong)limit).Str(20, ticket)));

        var sendLock = new SemaphoreSlim(1, 1);
        var lastConvPullTick = new ConcurrentDictionary<ulong, long>();
        var knownTalks = new ConcurrentDictionary<(ulong, ulong), byte>();
        var pendingHistoryPulls = new ConcurrentDictionary<Guid, TaskCompletionSource<bool>>();
        long last504SyncTick = 0;
        var roundRobin = 0;
        var consecutiveSyncErrors = 0;

        async Task SyncAsync(CancellationToken syncCt)
        {
            await sendLock.WaitAsync(syncCt);
            try
            {
                if (ws.State != WebSocketState.Open) return;
                await ws.SendAsync(Build16001(3), WebSocketMessageType.Binary, true, syncCt);
                await ws.SendAsync(Build16001(ulong.Parse(ShopId)), WebSocketMessageType.Binary, true, syncCt);
            }
            finally { sendLock.Release(); }
        }

        async Task PullConversationsAsync(IReadOnlyList<ActiveSubConv> targets, CancellationToken pullCt)
        {
            try
            {
                foreach (var c in targets)
                {
                    if (pullCt.IsCancellationRequested || ws.State != WebSocketState.Open) return;
                    var nowTick = Environment.TickCount64;
                    if (lastConvPullTick.TryGetValue(c.ConvShortId, out var prev) && nowTick - prev < 1500) continue;
                    lastConvPullTick[c.ConvShortId] = nowTick;

                    await sendLock.WaitAsync(pullCt);
                    try
                    {
                        if (ws.State != WebSocketState.Open) return;
                        await ws.SendAsync(Build301(c.ConvShortId, c.Ticket), WebSocketMessageType.Binary, true, pullCt);
                    }
                    finally { sendLock.Release(); }
                }
            }
            catch (Exception) { /* 发送异常由主接收循环统一感知重连 */ }
        }

        await SyncAsync(ct);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        activePullHistory = async (convShortId, ticket, pullCt) =>
        {
            var waiterId = Guid.NewGuid();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingHistoryPulls[waiterId] = tcs;
            try
            {
                await sendLock.WaitAsync(pullCt);
                try
                {
                    if (ws.State != WebSocketState.Open) return false;
                    lastConvPullTick[convShortId] = Environment.TickCount64;
                    await ws.SendAsync(Build301(convShortId, ticket, limit: 25), WebSocketMessageType.Binary, true, pullCt);
                }
                finally { sendLock.Release(); }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(pullCt, linked.Token);
                waitCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
                using var _ = waitCts.Token.Register(() => tcs.TrySetResult(false));
                return await tcs.Task;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception) { return false; }
            finally { pendingHistoryPulls.TryRemove(waiterId, out _); }
        };
        Exception? backgroundError = null;
        // 各店对账错开（15 秒一轮主动拉取活跃子会话对账，防多端同登抢推送或分配前首句漏推；每 8 轮约 2 分钟巡检一次客服接待状态）
        var heartbeat = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 15000)), linked.Token);
                var rounds = 0;
                while (!linked.IsCancellationRequested)
                {
                    await SyncAsync(linked.Token);
                    if (++rounds % 8 == 0)
                    {
                        var latest = await AgentStatusClient.GetAsync(http, agentToutiaoId, agent, linked.Token);
                        if (latest != null && latest != Status)
                        {
                            Status = latest;
                            log($"[{ShopName}] 飞鸽客服状态变为「{AgentStatusText.Of(latest)}」");
                            onEvent(new ShopStatusEvent(ShopId, ShopName, agent, ShopConnState.Online, "", false, DateTimeOffset.Now));
                        }
                    }
                    if (rounds % 60 == 0)
                    {
                        try
                        {
                            var u = await GetJsonAsync(http, SecretVault.Get("feige_currentuser_url"), linked.Token);
                            var latestName = u.TryGetProperty("ShopName", out var sn) ? sn.GetString()?.Trim() ?? "" : "";
                            var latestAgent = u.TryGetProperty("CustomerServiceInfo", out var ci) && ci.TryGetProperty("screen_name", out var scr)
                                ? scr.GetString()?.Trim() ?? "" : "";
                            if ((latestName != "" && latestName != ShopName) || (latestAgent != "" && latestAgent != Agent))
                            {
                                if (latestName != "") ShopName = latestName;
                                if (latestAgent != "") { Agent = latestAgent; agent = latestAgent; }
                                log($"[{ShopName}] 已同步最新店铺/客服名称");
                                onEvent(new ShopStatusEvent(ShopId, ShopName, Agent, ShopConnState.Online, "", false, DateTimeOffset.Now));
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException and not LoginExpiredException) { }
                    }
                    if (lastConvPullTick.Count > 500)
                    {
                        var cutoff = Environment.TickCount64 - 600_000;
                        foreach (var kv in lastConvPullTick)
                            if (kv.Value < cutoff) lastConvPullTick.TryRemove(kv.Key, out _);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(15), linked.Token);
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex)
            {
                backgroundError = ex;
                linked.Cancel();
            }
        });

        var buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                ValueWebSocketReceiveResult r;
                do
                {
                    using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    recvCts.CancelAfter(ReceiveTimeout);
                    try
                    {
                        r = await ws.ReceiveAsync(buffer.AsMemory(), recvCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (backgroundError != null) throw backgroundError;
                        throw new TimeoutException($"超过 {(int)ReceiveTimeout.TotalSeconds} 秒未收到服务端响应（连接假死），正在重连");
                    }
                    if (r.MessageType == WebSocketMessageType.Close)
                        throw new InvalidOperationException($"服务端关闭：{ws.CloseStatus} {ws.CloseStatusDescription}");
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType != WebSocketMessageType.Binary) continue;

                var raw = ms.ToArray();
                if (PushParser.TryParse16001(raw, out var syncStatus, out var activeConvs))
                {
                    if (syncStatus != 0)
                    {
                        if (++consecutiveSyncErrors >= 2)
                            throw new InvalidOperationException($"IM 同步返回错误码 {syncStatus}（连接令牌失效），正在重连刷新");
                    }
                    else
                    {
                        consecutiveSyncErrors = 0;
                        if (activeConvs.Count > 0)
                        {
                            // 新出现的子会话优先立即拉取，其余按轮询最多每轮补拉 8 个活跃会话
                            var fresh = new List<ActiveSubConv>();
                            var existing = new List<ActiveSubConv>();
                            foreach (var ac in activeConvs)
                            {
                                if (knownTalks.TryAdd((ac.ConvShortId, ac.TalkId), 1)) fresh.Add(ac);
                                else existing.Add(ac);
                            }
                            if (knownTalks.Count > 1000) knownTalks.Clear();
                            var selected = new List<ActiveSubConv>(Math.Min(8, activeConvs.Count));
                            selected.AddRange(fresh.Take(8));
                            if (selected.Count < 8 && existing.Count > 0)
                            {
                                var take = Math.Min(8 - selected.Count, existing.Count);
                                var start = Interlocked.Increment(ref roundRobin);
                                for (var k = 0; k < take; k++)
                                    selected.Add(existing[(int)((uint)(start + k) % (uint)existing.Count)]);
                            }
                            _ = PullConversationsAsync(selected, linked.Token);
                        }
                    }
                    continue;
                }

                if (PushParser.IsSessionEvent504(raw))
                {
                    var nowTick = Environment.TickCount64;
                    if (nowTick - Interlocked.Read(ref last504SyncTick) >= 1000)
                    {
                        Interlocked.Exchange(ref last504SyncTick, nowTick);
                        var syncToken = linked.Token;
                        _ = Task.Run(async () => { try { await SyncAsync(syncToken); } catch { } });
                    }
                }

                var immediatePulls = HandleFrame(raw, deviceId);
                if (!pendingHistoryPulls.IsEmpty && PushParser.IsHistoryResponse301(raw))
                {
                    foreach (var kv in pendingHistoryPulls)
                        kv.Value.TrySetResult(true);
                }
                if (immediatePulls.Count > 0)
                    _ = PullConversationsAsync(immediatePulls, linked.Token);
            }
        }
        finally
        {
            activePullHistory = null;
            foreach (var kv in pendingHistoryPulls) kv.Value.TrySetResult(false);
            linked.Cancel();
            try { await heartbeat; } catch { }
        }
    }

    // 开发用：设置 FEIGE_DEV_DUMP_FRAMES=文件路径 时把收到的每个帧追加写入（抓协议样本），安装版不设置
    private static readonly string? DumpPath = Environment.GetEnvironmentVariable("FEIGE_DEV_DUMP_FRAMES");
    private static readonly object DumpLock = new();

    private List<ActiveSubConv> HandleFrame(byte[] raw, string agentCid)
    {
        if (DumpPath is { Length: > 0 })
        {
            lock (DumpLock)
                File.AppendAllText(DumpPath, $"{DateTimeOffset.Now:O}\t{ShopId}\t{Convert.ToBase64String(raw)}\n");
        }
        var pulls = new List<ActiveSubConv>();
        foreach (var e in PushParser.Parse(raw, ShopId, note =>
        {
            if (Interlocked.Increment(ref unknownLogged) <= 20) log($"[{Label}] {note}");
        }, agentCid))
        {
            onEvent(e);
            // 收到客服接入（allocated_service）或无买家昵称的卡片消息（如商品卡片）时，立即补拉前序消息与进店昵称
            if (e is ChatMessageEvent { Ticket.Length: > 0 } cm &&
                ((cm.Sender == SenderKind.System && cm.OpensCountdown) || (cm.Sender == SenderKind.Buyer && cm.Nickname == "")) &&
                ulong.TryParse(cm.Conversation, out var convShortId) && convShortId > 0)
            {
                pulls.Add(new ActiveSubConv(convShortId, 0, cm.Ticket));
            }
        }
        return pulls;
    }
}
