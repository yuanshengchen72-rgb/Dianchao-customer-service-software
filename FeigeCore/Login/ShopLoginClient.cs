using System.Net;
using System.Text;
using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Login;

public sealed record ShopEntry(string ShopId, string ShopName, string SubjectId, string MemberId, bool CanLogin);

public sealed record AccountProbe(string SecUserId, List<string> SsoHosts, List<ShopEntry> Shops);

public sealed class ShopLoginException(string message, bool accountExpired = false) : Exception(message)
{
    public bool AccountExpired { get; } = accountExpired;
}

/// <summary>
/// 抖店子账号登录链（参照 云商品库 DoudianLoginClient）：
/// 账号级 probe 一次（getallshop、sso_mode、check_login），每家店 subject/login → callback → chooseshop → 身份校验。
/// 不保存、不填写密码；Cookie 和 ticket 不进日志。
/// </summary>
public static class ShopLoginClient
{
    private static string Origin => SecretVault.Get("doudian_origin");
    private static readonly string[] Business = ["PHPSESSID", "PHPSESSID_SS", "ecom_us_lt", "ecom_us_lt_ss", "ucas_c0", "ucas_c0_ss"];
    private static readonly HashSet<string> SsoHosts = ["fxg-sso.jinritemai.com", "doudian-sso.jinritemai.com"];

    private static HttpClient Http(CookieContainer jar, string userAgent)
    {
        var origin = Origin;
        var http = new HttpClient(DirectNet.CreateHandler(jar, allowAutoRedirect: false)) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        http.DefaultRequestHeaders.Add("Origin", origin);
        http.DefaultRequestHeaders.Referrer = new Uri(origin + "/");
        return http;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var text = await res.Content.ReadAsStringAsync(ct);
        try { return JsonDocument.Parse(text).RootElement; }
        catch (JsonException) { throw new ShopLoginException($"{res.RequestMessage?.RequestUri?.AbsolutePath} 返回非 JSON（HTTP {(int)res.StatusCode}）"); }
    }

    private static string Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? v.ToString() : "";

    private static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>GET 业务接口，code 非 0 时重试两次（抖店偶发 code=10000）。</summary>
    private static async Task<JsonElement> BusinessGetAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var res = await http.GetAsync(url, ct);
            var root = await JsonAsync(res, ct);
            var code = Str(root, "code");
            if (code == "0") return root;
            if (attempt >= 2)
                throw new ShopLoginException($"{new Uri(url).AbsolutePath} code={code} {Str(root, "msg")}", accountExpired: true);
            await Task.Delay(800 << attempt, ct);
        }
    }

    public static async Task<AccountProbe> ProbeAsync(CookieContainer account, string userAgent, CancellationToken ct)
    {
        var origin = Origin;
        using var http = Http(account, userAgent);
        var dir = await BusinessGetAsync(http, origin + SecretVault.Get("doudian_getallshop"), ct);
        var shops = new List<ShopEntry>();
        foreach (var row in dir.GetProperty("data").EnumerateArray())
            shops.Add(new(Str(row, "id"), Str(row, "shop_name"), Str(row, "subject_id"), Str(row, "member_id"), Flag(row, "can_login")));

        var mode = (await BusinessGetAsync(http, origin + SecretVault.Get("doudian_sso_mode"), ct))
            .GetProperty("data");
        var hosts = mode.GetProperty("sso_host").EnumerateArray().Select(h => h.GetString() ?? "").ToList();
        if (hosts.Count == 0 || hosts.Any(h => !SsoHosts.Contains(h))) throw new ShopLoginException("sso_mode 返回未知主机");

        var authed = new List<string>();
        var sec = "";
        var checkPath = SecretVault.Get("doudian_check_login");
        foreach (var host in hosts)
        {
            using var res = await http.GetAsync($"https://{host}{checkPath}", ct);
            var c = await JsonAsync(res, ct);
            if (Str(c, "error_code") != "0") continue;
            var s = Str(c, "sec_user_id");
            if (s != "" && (Flag(c, "subject_has_login") || Flag(c, "deputy_has_login")))
            {
                authed.Add(host);
                if (sec == "") sec = s;
            }
        }
        if (authed.Count == 0) throw new ShopLoginException("子账号登录已失效，请重新登录", accountExpired: true);
        return new AccountProbe(sec, authed, shops);
    }

    /// <summary>只读拉取子账号名下全部店铺在抖店后台的最新店铺名（单次轻量 GET，失败或过期静默返回空字典）。</summary>
    public static async Task<Dictionary<string, string>> FetchShopNamesAsync(CookieContainer account, string userAgent, CancellationToken ct)
    {
        try
        {
            var origin = Origin;
            using var http = Http(account, userAgent);
            using var res = await http.GetAsync(origin + SecretVault.Get("doudian_getallshop"), ct);
            var root = await JsonAsync(res, ct);
            if (Str(root, "code") != "0" || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in data.EnumerateArray())
            {
                var id = Str(row, "id");
                var name = Str(row, "shop_name").Trim();
                if (id != "" && name != "" && name != id) map[id] = name;
            }
            return map;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static string XorHex(string v)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(v)) sb.Append(((byte)(b ^ 5)).ToString("X2"));
        return sb.ToString();
    }

    private static CookieContainer Clone(CookieContainer src)
    {
        var copy = new CookieContainer();
        foreach (Cookie c in src.GetAllCookies())
            copy.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain) { Secure = c.Secure, HttpOnly = c.HttpOnly, Expires = c.Expires });
        return copy;
    }

    private static void Drop(CookieContainer jar, IEnumerable<string> names)
    {
        var set = names.ToHashSet();
        foreach (Cookie c in jar.GetAllCookies())
            if (set.Contains(c.Name)) c.Expired = true;
    }

    /// <summary>在账号 Cookie 的副本上登录一家店，返回该店的 Cookie（含飞鸽可用的会话）。</summary>
    public static async Task<CookieContainer> LoginShopAsync(CookieContainer account, AccountProbe probe, ShopEntry shop,
        string userAgent, CancellationToken ct)
    {
        if (!shop.CanLogin) throw new ShopLoginException("该账号没有这家店的登录权限");
        ShopLoginException? last = null;
        foreach (var host in probe.SsoHosts)
        {
            var jar = Clone(account);
            using var http = Http(jar, userAgent);
            var origin = Origin;
            var form = new Dictionary<string, string>
            {
                ["aid"] = "4272", ["mix_mode"] = "1", ["service"] = origin,
                ["login_subject_uid"] = XorHex(shop.SubjectId), ["user_identity_id"] = XorHex(shop.MemberId),
            };
            var url = new Uri($"https://{host}{SecretVault.Get("doudian_subject_login")}");
            var res = await http.PostAsync(url, new FormUrlEncodedContent(form), ct);
            if ((int)res.StatusCode is 307 or 308 && res.Headers.Location is { } loc)
            {
                var to = new Uri(url, loc);
                if (to.Host != host) throw new ShopLoginException("登录跳转到了意外的主机");
                res.Dispose();
                res = await http.PostAsync(to, new FormUrlEncodedContent(form), ct);
            }
            JsonElement body;
            using (res) body = await JsonAsync(res, ct);
            var redirect = Str(body, "redirect_url");
            string? ticket = null;
            if (Uri.TryCreate(redirect, UriKind.Absolute, out var cb) && cb.Host == "fxg.jinritemai.com")
                ticket = System.Web.HttpUtility.ParseQueryString(cb.Query)["ticket"];
            if (string.IsNullOrEmpty(ticket))
            {
                last = new ShopLoginException($"subject/login 未返回 ticket（{host}，error_code={Str(body, "error_code")}）");
                continue;
            }

            Drop(jar, Business);
            using (var callback = await http.GetAsync(origin + SecretVault.Get("doudian_callback") + Uri.EscapeDataString(origin) +
                       "&ticket=" + Uri.EscapeDataString(ticket) + "&aid=4272&subject_aid=4966&appid=1", ct))
            {
                if ((int)callback.StatusCode >= 400) throw new ShopLoginException($"login/callback HTTP {(int)callback.StatusCode}");
            }
            await BusinessGetAsync(http, origin + SecretVault.Get("doudian_chooseshop") + Uri.EscapeDataString(shop.SubjectId) +
                $"&member_id={Uri.EscapeDataString(shop.MemberId)}&loginSourceV2=doudian_pc&appid=1", ct);
            var identity = (await BusinessGetAsync(http, origin + SecretVault.Get("doudian_index_check"), ct)).GetProperty("data");
            if (Str(identity, "id") != shop.ShopId) throw new ShopLoginException($"登录后店铺不符（得到 {Str(identity, "id")}）");
            // 旧店的飞鸽标识不能带过去
            Drop(jar, ["PIGEON_CID", "SHOP_ID"]);
            return jar;
        }
        throw last ?? new ShopLoginException("所有 sso 主机都登录失败");
    }
}
