using System.Text.Json;
using FeigeCore.Pages;
using Microsoft.Web.WebView2.Core;

namespace FeigeWorkbench.Pages;

/// <summary>在官方飞鸽页面里执行动作。回复仍由客服在页面里完成，这里只做“点开会话”“填入文字”。</summary>
internal static class PageActions
{
    public static Task<PageResult> OpenConversationAsync(CoreWebView2 core, string nickname, bool skipIfDraft = false) =>
        RunAsync(core, PageScript.BuildCallArgs(PageScript.OpenConversation, nickname, skipIfDraft));

    public static Task<PageResult> InsertTextAsync(CoreWebView2 core, string text) =>
        RunAsync(core, PageScript.BuildCall(PageScript.InsertText, text));

    public static Task<PageResult> FillAndSendAsync(CoreWebView2 core, string text) =>
        RunAsync(core, PageScript.BuildCall(PageScript.FillAndSend, text));

    private static async Task<PageResult> RunAsync(CoreWebView2 core, string call)
    {
        // ExecuteScriptAsync 不等待 Promise，改用 DevTools 的 Runtime.evaluate(awaitPromise)
        var args = JsonSerializer.Serialize(new { expression = call, awaitPromise = true, returnByValue = true, userGesture = true });
        try
        {
            return PageScript.ParseResult(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or JsonException)
        {
            return new(false, "页面暂时无法操作：" + ex.Message);
        }
    }
}
