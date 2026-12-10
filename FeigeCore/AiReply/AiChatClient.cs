using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FeigeCore.AiReply;

public sealed record AiCallResult(bool Ok, string Reply, string Error, TimeSpan Elapsed);

/// <summary>
/// 调用兼容 OpenAI `/chat/completions` 的大模型接口（支持阿里云百炼 Qwen、DeepSeek 官方、火山方舟豆包、硅基流动等）。
/// 绝不在异常或返回值中回显 API Key。
/// </summary>
public static class AiChatClient
{
    public static (string BaseUrl, string DefaultModel, string Hint) Preset(string provider) => provider switch
    {
        "qianwen" => ("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.7-flash",
            "阿里云百炼：推荐填 qwen3.7-flash（已自动关闭深度思考秒回，约 0.2 厘/条，1 块钱可回约 5000 条）"),
        "doubao" => ("https://ark.cn-beijing.volces.com/api/v3", "doubao-1-5-pro-32k-250115",
            "火山方舟：模型栏填推理接入点 ID（ep-…）或模型名（如 doubao-1-5-pro-32k-250115）"),
        "custom" => ("https://api.openai.com/v1", "gpt-4o-mini",
            "自定义兼容接口：填到 /v1 或 /api/v3 即可（程序会自动补 /chat/completions）"),
        _ => ("https://api.deepseek.com/v1", "deepseek-chat",
            "DeepSeek 官方：推荐模型填 deepseek-chat（快且稳定，约 0.5～1 厘/条）"),
    };

    public static bool ShouldDisableThinking(string baseUrl, string model) =>
        baseUrl.Contains("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase) ||
        model.Trim().StartsWith("qwen3", StringComparison.OrdinalIgnoreCase);

    public static Uri EndpointOf(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed += "/chat/completions";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("接口地址格式不对，应以 https:// 开头");
        return uri;
    }

    public static async Task<AiCallResult> CompleteAsync(
        HttpClient http, string baseUrl, string apiKey, string model, IReadOnlyList<AiChatMessage> messages, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiCallResult(false, "", "还没有填写 API Key", sw.Elapsed);
        if (string.IsNullOrWhiteSpace(model))
            return new AiCallResult(false, "", "还没有填写模型名称", sw.Elapsed);

        Uri endpoint;
        try { endpoint = EndpointOf(baseUrl); }
        catch (ArgumentException ex) { return new AiCallResult(false, "", ex.Message, sw.Elapsed); }

        var msgArray = new JsonArray();
        foreach (var m in messages)
            msgArray.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });

        var bodyObj = new JsonObject
        {
            ["model"] = model.Trim(),
            ["temperature"] = 0.68,
            ["max_tokens"] = 220,
            ["stream"] = false,
            ["messages"] = msgArray,
        };
        if (ShouldDisableThinking(baseUrl, model))
            bodyObj["enable_thinking"] = false;

        var payload = bodyObj.ToJsonString();

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            using var res = await http.SendAsync(req, cts.Token);
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            if (!res.IsSuccessStatusCode)
            {
                var errMsg = TryReadApiError(body) ?? $"HTTP {(int)res.StatusCode}";
                return new AiCallResult(false, "", $"模型接口返回错误：{errMsg}", sw.Elapsed);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return new AiCallResult(false, "", "模型接口未返回 choices", sw.Elapsed);
            }
            var content = choices[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return new AiCallResult(true, content, "", sw.Elapsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return new AiCallResult(false, "", "模型接口响应超时（>25 秒）", sw.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException)
        {
            return new AiCallResult(false, "", $"请求模型失败：{ex.Message}", sw.Elapsed);
        }
    }

    public static Task<AiCallResult> TestConnectionAsync(
        HttpClient http, string baseUrl, string apiKey, string model, CancellationToken ct) =>
        CompleteAsync(http, baseUrl, apiKey, model,
        [
            new AiChatMessage("system", "你是电商客服助手，请用不超过15个字简短回复。"),
            new AiChatMessage("user", "你好，在吗？"),
        ], ct);

    private static string? TryReadApiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString();
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString();
            }
            if (doc.RootElement.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String)
                return topMsg.GetString();
        }
        catch (JsonException) { }
        return null;
    }
}
