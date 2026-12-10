using System.Net.Http.Json;
using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Sessions;

/// <summary>飞鸽客服接待状态（数值与飞鸽前端一致：小休 0、在线 1、离线 2）。</summary>
public enum AgentStatus { Rest = 0, Online = 1, Offline = 2 }

public static class AgentStatusText
{
    public static string Of(AgentStatus? s) => s switch
    {
        AgentStatus.Online => "在线",
        AgentStatus.Rest => "小休",
        AgentStatus.Offline => "离线",
        _ => "未知",
    };
}

public sealed record StatusResult(bool Ok, string Message);

/// <summary>读取和修改本店客服接待状态。http 需带该店 Cookie 和飞鸽页面的 Origin/Referer。</summary>
public static class AgentStatusClient
{
    private static string Base => SecretVault.Get("feige_backstage_base");

    /// <summary>与飞鸽页面切换「在线 / 小休 / 离线」相同：POST /backstage/uponlineservice {status}。</summary>
    public static async Task<StatusResult> SetAsync(HttpClient http, AgentStatus status, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsync($"{Base}/uponlineservice?biz_type=4&PIGEON_BIZ_TYPE=2&_pms=1",
                JsonContent.Create(new { status = (int)status }), ct);
            var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
            var code = root.TryGetProperty("code", out var c) ? c.ToString() : "?";
            return code == "0" ? new(true, "") : new(false, $"code={code} {(root.TryGetProperty("msg", out var m) ? m.ToString() : "")}");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// 从 currentuser 取本客服的 ID（与 onlineservice 的 service_toutiao_id_str 对应）：
    /// 用 SubToutiaoId / CustomerServiceInfo.id。注意 ToutiaoId 是店铺主账号，不是本客服。
    /// </summary>
    public static string AgentIdOf(JsonElement currentUser)
    {
        if (currentUser.TryGetProperty("SubToutiaoId", out var sub) && sub.ToString() is { Length: > 0 } s && s != "0") return s;
        return currentUser.TryGetProperty("CustomerServiceInfo", out var info) && info.TryGetProperty("id", out var id) ? id.ToString() : "";
    }

    /// <summary>读取本店客服当前状态：先按客服 ID 匹配，再按客服名；找不到返回 null。登录态失效时抛出 <see cref="LoginExpiredException"/>。</summary>
    public static async Task<AgentStatus?> GetAsync(HttpClient http, string agentId, string agentName, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync($"{Base}/onlineservice?busy=1&biz_type=4&_pms=1", ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            JsonElement root;
            try { root = JsonDocument.Parse(body).RootElement; }
            catch (JsonException)
            {
                if (ShopListener.IsAuthExpiredResponse(res.StatusCode, body))
                    throw new LoginExpiredException($"onlineservice 登录态失效（HTTP {(int)res.StatusCode}）");
                return null;
            }
            var code = root.TryGetProperty("code", out var c) ? c.ToString() : "";
            var msg = root.TryGetProperty("msg", out var m) ? m.ToString() : "";
            if (code != "0" && ShopListener.IsAuthExpiredResponse(res.StatusCode, body, code, msg))
                throw new LoginExpiredException($"onlineservice code={code} {msg}".Trim());
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            JsonElement? hit = null;
            foreach (var s in data.EnumerateArray())
            {
                var id = s.TryGetProperty("service_toutiao_id_str", out var i) ? i.ToString() : "";
                var name = s.TryGetProperty("service_name", out var n) ? n.ToString() : "";
                if (agentId != "" && id == agentId) { hit = s; break; }
                if (hit == null && name == agentName) hit = s;
            }
            if (hit is not { } h || !h.TryGetProperty("online_status", out var st)) return null;
            var v = st.ValueKind == JsonValueKind.Number ? st.GetInt32() : int.TryParse(st.ToString(), out var p) ? p : -1;
            return Enum.IsDefined(typeof(AgentStatus), v) ? (AgentStatus)v : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }
}
