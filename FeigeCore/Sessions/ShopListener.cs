using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FeigeCore.Sessions;

public sealed class LoginExpiredException(string message) : Exception(message);

public sealed record CommonConfig(string UserAgent, string SdkVersion, string SdkBuild, List<string[]> Env);

public sealed record BuyerMessage(
    string Profile, string ShopId, string ShopName, string Conversation, string ServerMessageId,
    string Nickname, string Content, DateTimeOffset SentAt, DateTimeOffset ReceivedAt);

/// <summary>一家店的长连接：取凭证 → 连接 → 30 秒同步 → 解析推送，断线自动重连。只读，不发已读。</summary>
public sealed class ShopListener(string profile, CookieContainer initialCookies, Func<Task<CookieContainer?>> reloadCookies,
    CommonConfig common, Action<string> log, Action<BuyerMessage> onBuyerMessage, Action<string, JsonElement> onRaw)
{
    private CookieContainer cookies = initialCookies;
    public bool LoginExpired { get; private set; }
    public string Profile { get; } = profile;
    public string ShopName { get; private set; } = "";
    public string ShopId { get; private set; } = "";
    public bool Connected { get; private set; }
    public int Reconnects { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>连接后把该客服设为在线（POST /backstage/uponlineservice {status:1}，与飞鸽页面「上线」相同）。</summary>
    public bool SetOnline { get; init; }
    private readonly HashSet<string> seen = [];
    private ulong seq = 10000;

    private HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        });
        http.DefaultRequestHeaders.UserAgent.ParseAdd(common.UserAgent);
        http.DefaultRequestHeaders.Referrer = new Uri("https://im.jinritemai.com/pc_seller_v2/main/workspace");
        http.DefaultRequestHeaders.Add("Origin", "https://im.jinritemai.com");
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
                    log($"[{Label}] 已重新登录，重试连接");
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
                if (!LoginExpired) log($"[{Label}] 登录已失效：{ex.Message}。请在测试版里重新登录该店，然后关闭测试版窗口");
                LoginExpired = true;
                LastError = "登录失效，等待重新登录";
                Connected = false;
                try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                log($"[{Label}] 连接中断：{LastError}");
            }
            Connected = false;
            if (ct.IsCancellationRequested) break;
            // 稳定连接过一段时间后再断，重置退避
            if (DateTime.UtcNow - connectedAt > TimeSpan.FromMinutes(2)) backoff = TimeSpan.FromSeconds(2);
            Reconnects++;
            var wait = backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromSeconds(Math.Min(120, backoff.TotalSeconds * 2));
        }
    }

    private string Label => ShopName == "" ? Profile : ShopName;

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var res = await http.GetAsync(url, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        JsonElement root;
        try { root = JsonDocument.Parse(body).RootElement; }
        catch (JsonException) { throw new InvalidOperationException($"{new Uri(url).AbsolutePath} 非 JSON（HTTP {(int)res.StatusCode}）"); }
        var code = root.TryGetProperty("code", out var c) ? c.ToString() : "?";
        if (code == "10005" || code == "10008")
            throw new LoginExpiredException($"code={code} {(root.TryGetProperty("msg", out var em) ? em : default)}");
        if (code != "0")
            throw new InvalidOperationException($"{new Uri(url).AbsolutePath} code={code} {(root.TryGetProperty("msg", out var m) ? m : default)}（可能登录失效）");
        return root.GetProperty("data");
    }

    private async Task RunOnceAsync(HttpClient http, CancellationToken ct)
    {
        var user = await GetJsonAsync(http, "https://pigeon.jinritemai.com/backstage/currentuser?biz_type=4&_pms=1", ct);
        ShopId = user.GetProperty("ShopId").ToString();
        ShopName = user.GetProperty("ShopName").GetString() ?? Profile;
        var info = user.GetProperty("CustomerServiceInfo");
        var deviceId = info.GetProperty("id").ToString();
        var agent = info.GetProperty("screen_name").GetString();

        var link = await GetJsonAsync(http, "https://pigeon.jinritemai.com/chat/api/backstage/conversation/get_link_info" +
            "?PIGEON_BIZ_TYPE=2&biz_type=4&_pms=1&device_platform=web&FUSION=true", ct);
        var token = link.GetProperty("token").GetString()!;
        var sign = link.GetProperty("pigeon_sign").GetString()!;
        var appId = link.GetProperty("appId").ToString();
        var frontier = link.GetProperty("frontierConfig");
        var fpId = frontier.GetProperty("fpId").ToString();
        var appKey = frontier.GetProperty("appKey").GetString()!;
        var wsBase = link.GetProperty("websocketUrl").GetString()!;
        var accessKey = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(fpId + appKey + deviceId + "f8a69f1719916z")));
        var url = $"{wsBase}?token={Uri.EscapeDataString(token)}&aid={appId}&fpid={fpId}&device_id={deviceId}" +
                  $"&access_key={accessKey}&device_platform=web&version_code=10000&pigeon_source=web" +
                  $"&PIGEON_BIZ_TYPE=2&pigeon_sign={Uri.EscapeDataString(sign)}";

        using var ws = new ClientWebSocket();
        ws.Options.Cookies = cookies;
        ws.Options.SetRequestHeader("Origin", "https://im.jinritemai.com");
        ws.Options.SetRequestHeader("User-Agent", common.UserAgent);
        ws.Options.AddSubProtocol("pbbp2");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(20));
            await ws.ConnectAsync(new Uri(url), connectCts.Token);
        }
        Connected = true;
        LoginExpired = false;
        LastError = "";
        var statusNote = "";
        if (SetOnline)
        {
            using var res = await http.PostAsync("https://pigeon.jinritemai.com/backstage/uponlineservice?biz_type=4&PIGEON_BIZ_TYPE=2&_pms=1",
                JsonContent.Create(new { status = 1 }), ct);
            var code = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement.TryGetProperty("code", out var c) ? c.ToString() : "?";
            statusNote = code == "0" ? "，已设为在线" : $"，设为在线失败 code={code}";
        }
        log($"[{ShopName}] 已连接（店铺 {ShopId}，客服 {agent}{statusNote}）");

        byte[] Build16001(ulong inbox)
        {
            var inner = new PbWriter()
                .Varint(1, 16001).Varint(2, ++seq).Str(3, common.SdkVersion).Str(4, token)
                .Varint(5, 3).Varint(6, inbox).Str(7, common.SdkBuild)
                .Msg(8, new PbWriter().Msg(16001, new PbWriter().Varint(1, 0).Varint(3, 200)))
                .Str(9, deviceId).Str(11, "web");
            foreach (var kv in common.Env)
                inner.Kv(15, kv[0], kv[0] switch { "pigeon_sign" => sign, "session_did" => deviceId, _ => kv[1] });
            inner.Varint(18, 2);
            return new PbWriter()
                .Varint(1, seq).Varint(2, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Varint(3, 10001).Varint(4, 1)
                .Kv(5, "pigeon_source", "web").Kv(5, "PIGEON_BIZ_TYPE", "2").Kv(5, "pigeon_sign", sign)
                .Str(7, "pb").Bytes(8, inner.ToArray()).ToArray();
        }

        var sendLock = new SemaphoreSlim(1, 1);
        async Task SyncAsync(CancellationToken token)
        {
            await sendLock.WaitAsync(token);
            try
            {
                await ws.SendAsync(Build16001(3), WebSocketMessageType.Binary, true, token);
                await ws.SendAsync(Build16001(ulong.Parse(ShopId)), WebSocketMessageType.Binary, true, token);
            }
            finally { sendLock.Release(); }
        }

        await SyncAsync(ct);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 各店心跳错开，避免 300 家店同一秒集中发送
        var heartbeat = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 30000)), linked.Token);
            while (!linked.IsCancellationRequested)
            {
                await SyncAsync(linked.Token);
                await Task.Delay(TimeSpan.FromSeconds(30), linked.Token);
            }
        }, linked.Token);

        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                    if (r.MessageType == WebSocketMessageType.Close)
                        throw new InvalidOperationException($"服务端关闭：{ws.CloseStatus} {ws.CloseStatusDescription}");
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Binary) HandleFrame(ms.ToArray());
                if (heartbeat.IsFaulted) throw heartbeat.Exception!.GetBaseException();
            }
        }
        finally
        {
            linked.Cancel();
            try { await heartbeat; } catch { }
        }
    }

    // 开发用：设置 FEIGE_DEV_DUMP_FRAMES=文件路径 时把收到的每个帧追加写入（抓协议样本），安装版不设置
    private static readonly string? DumpPath = Environment.GetEnvironmentVariable("FEIGE_DEV_DUMP_FRAMES");
    private static readonly object DumpLock = new();

    private void HandleFrame(byte[] raw)
    {
        if (DumpPath is { Length: > 0 })
        {
            lock (DumpLock)
                File.AppendAllText(DumpPath, $"{DateTimeOffset.Now:O}\t{ShopId}\t{Convert.ToBase64String(raw)}\n");
        }
        try
        {
            var payload = Pb.Parse(raw).First(8);
            if (payload is not { } p) return;
            var inner = Pb.Parse(p.Data);
            var cmd = inner.First(1)?.Varint ?? 0;
            if (cmd == 16001)
            {
                var status = inner.First(4)?.Text;
                if (status != "OK") log($"[{Label}] 同步返回异常：{status}");
                return;
            }
            if (cmd != 500) return;
            var notify = Pb.Parse(Pb.Parse(inner.First(6)!.Value.Data).First(500)!.Value.Data);
            var msg = Pb.Parse(notify.First(5)!.Value.Data);
            var ext = msg.Map(9);
            var msgType = msg.First(6)?.Varint ?? 0;
            var role = ext.GetValueOrDefault("s:sender_biz_role", "");
            var nickname = ext.GetValueOrDefault("nickname", "");
            var serverId = ext.GetValueOrDefault("s:server_message_id", msg.First(3)?.Varint.ToString() ?? "");
            var conv = msg.First(5)?.Varint.ToString() ?? "";
            var sentAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(msg.First(10)?.Varint ?? 0)).ToLocalTime();
            var content = msgType == 1000 ? msg.First(8)?.Text ?? "" : "";
            var shopId = ext.GetValueOrDefault("shop_id", ShopId);

            onRaw(Profile, JsonSerializer.SerializeToElement(new
            {
                receivedAt = DateTimeOffset.Now.ToString("O"), sentAt = sentAt.ToString("O"), profile = Profile,
                shopId, conversation = conv, serverMessageId = serverId, msgType, role, nickname, content,
            }));
            // 系统提示（如「客服XX接入」）的 sender_biz_role 也是 Buyer，但不带买家昵称。
            if (msgType == 1000 && role == "Buyer" && nickname != "" && seen.Add(serverId))
                onBuyerMessage(new BuyerMessage(Profile, shopId, ShopName, conv, serverId, nickname, content, sentAt, DateTimeOffset.Now));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NullReferenceException) { }
    }
}
