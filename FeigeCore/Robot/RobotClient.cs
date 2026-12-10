using System.Text;
using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Robot;

/// <summary>
/// 平台智能客服开关（与飞鸽「智能客服」页相同的接口，只需 Cookie）。http 需带该店 Cookie 和飞鸽页面的 Origin/Referer。
/// </summary>
public static class RobotClient
{
    private static string Base => SecretVault.Get("feige_robot_base");
    private const string Query = "?biz_type=4&PIGEON_BIZ_TYPE=2&_pms=1";
    public static readonly string[] DefaultScenes = ["PreSale", "AfterSale"];

    /// <summary>智能客服是否开启；读取失败返回 null。</summary>
    public static async Task<bool?> IsOpenAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            var root = JsonDocument.Parse(await http.GetStringAsync($"{Base}/status{Query}", ct)).RootElement;
            if (Code(root) != "0" || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("open_status", out var st)) return null;
            return st.ToString() == "1";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return null; }
    }

    /// <summary>当前开启的场景（PreSale / AfterSale）；读不到返回 null。</summary>
    public static async Task<string[]?> OpenScenesAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            var root = JsonDocument.Parse(await http.GetStringAsync($"{Base}/scene_config{Query}", ct)).RootElement;
            if (Code(root) != "0" || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("config_groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
            var scenes = new List<string>();
            var found = false;
            foreach (var g in groups.EnumerateArray())
            {
                var key = g.TryGetProperty("group_key", out var k) ? k.ToString() : "";
                var scene = key switch { "presale_scene_group" => "PreSale", "aftersale_scene_group" => "AfterSale", _ => null };
                if (scene == null) continue;
                found = true;
                if (g.TryGetProperty("open_status", out var st) && st.ToString() == "1") scenes.Add(scene);
            }
            return found && scenes.Count > 0 ? scenes.ToArray() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return null; }
    }

    /// <summary>与页面「关闭智能客服 → 仍要停用」相同；原因固定填「其他」。</summary>
    public static Task<StatusResult> CloseAsync(HttpClient http, CancellationToken ct) =>
        PostAsync(http, "close", JsonSerializer.Serialize(new { reasons = new[] { new { reason = "其他" } }, close_type = 1 }), ct);

    public static Task<StatusResult> OpenAsync(HttpClient http, string[] scenes, CancellationToken ct) =>
        PostAsync(http, "open", JsonSerializer.Serialize(new { open_scenes = scenes }), ct);

    private static async Task<StatusResult> PostAsync(HttpClient http, string action, string json, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsync($"{Base}/{action}{Query}", new StringContent(json, Encoding.UTF8, "application/json"), ct);
            var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
            var code = Code(root);
            return code == "0" ? new(true, "") : new(false, $"code={code} {(root.TryGetProperty("msg", out var m) ? m.ToString() : "")}");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return new(false, ex.Message); }
    }

    private static string Code(JsonElement root) => root.TryGetProperty("code", out var c) ? c.ToString() : "?";
}

/// <summary>按店铺调用智能客服接口（真实实现由 <see cref="SessionManager"/> 提供，测试可替换）。</summary>
public interface IRobotApi
{
    Task<bool?> IsOpenAsync(string shopId, CancellationToken ct);
    Task<string[]?> OpenScenesAsync(string shopId, CancellationToken ct);
    Task<StatusResult> CloseAsync(string shopId, CancellationToken ct);
    Task<StatusResult> OpenAsync(string shopId, string[] scenes, CancellationToken ct);
}
