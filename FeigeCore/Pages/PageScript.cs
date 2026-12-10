using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Pages;

public sealed record PageResult(bool Ok, string Message);

/// <summary>在官方飞鸽页面里执行的脚本（统一返回 JSON 字符串 {ok,msg}，脚本正文存于加密保险箱）及调用串、结果解析。</summary>
public static class PageScript
{
    /// <summary>在会话列表里点开昵称一致的买家（支持向下滚动虚拟列表），并用输入框提示「发送给 昵称，…」核对。</summary>
    public static string OpenConversation => SecretVault.Get("js_open_conv");

    /// <summary>在当前会话输入框的光标处插入文字（不发送）。</summary>
    public static string InsertText => SecretVault.Get("js_insert_text");

    /// <summary>自动回复：在当前会话输入框填入文字并点「发送」，输入框清空才算发出。</summary>
    public static string FillAndSend => SecretVault.Get("js_fill_and_send");

    /// <summary>生成“(脚本)(参数…)”调用串；参数一律按 JSON 字面量传入，避免引号、换行等破坏脚本。</summary>
    public static string BuildCall(string script, params string[] args) =>
        $"({script})({string.Join(", ", args.Select(a => JsonSerializer.Serialize(a)))})";

    public static string BuildCallArgs(string script, params object?[] args) =>
        $"({script})({string.Join(", ", args.Select(a => JsonSerializer.Serialize(a)))})";

    /// <summary>解析 DevTools Runtime.evaluate 的返回。</summary>
    public static PageResult ParseResult(string reply)
    {
        using var outer = JsonDocument.Parse(reply);
        if (outer.RootElement.TryGetProperty("exceptionDetails", out var ex))
            return new(false, "页面脚本出错：" + (ex.TryGetProperty("text", out var t) ? t.GetString() : "未知"));
        if (!outer.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.String)
            return new(false, "页面脚本没有返回结果");
        using var doc = JsonDocument.Parse(value.GetString()!);
        return new(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.GetProperty("msg").GetString() ?? "");
    }
}
