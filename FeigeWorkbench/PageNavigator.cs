using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace FeigeWorkbench;

internal sealed record PageResult(bool Ok, string Message);

/// <summary>
/// 在该店官方飞鸽页面里打开指定买家的会话：
/// 在会话列表（data-qa-id="qa-conversation-chat-item"）里找昵称一致的条目并点击，
/// 再以输入框提示「发送给 昵称，…」核对确实打开的是这个买家。回复仍由客服在官方页面里完成。
/// </summary>
internal static class PageNavigator
{
    private const string Script = """
        (async (nickname) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const opened = () => [...document.querySelectorAll('textarea')]
            .some(t => visible(t) && (t.getAttribute('placeholder') || '').startsWith('发送给 ' + nickname + '，'));
          const tabByText = text => [...document.querySelectorAll('div, span')]
            .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim() === text);
          const items = () => [...document.querySelectorAll('[data-qa-id="qa-conversation-chat-item"]')]
            .filter(el => visible(el) && [...el.querySelectorAll('span, div')]
              .some(s => s.childElementCount === 0 && s.textContent.trim() === nickname));
          if (opened()) return JSON.stringify({ ok: true, msg: '' });
          // 页面刚加载时列表可能还没出来，最多等 6 秒
          for (let round = 0; round < 16; round++) {
            const found = items();
            if (found.length) {
              found[0].click();
              for (let i = 0; i < 25; i++) { if (opened()) return JSON.stringify({ ok: true, msg: '' }); await sleep(200); }
              return JSON.stringify({ ok: false, msg: '点开了会话但没核对到买家昵称' });
            }
            // 当前列表里没有：轮流切到「当前会话」「最近联系」再找
            const name = round % 2 === 0 ? '当前会话' : '最近联系';
            const tab = [...document.querySelectorAll('div, span')]
              .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim().startsWith(name));
            if (tab) tab.click();
            await sleep(400);
          }
          return JSON.stringify({ ok: false, msg: '飞鸽会话列表里没找到这个买家' });
        })
        """;

    public static async Task<PageResult> OpenConversationAsync(CoreWebView2 core, string nickname)
    {
        var call = $"({Script})({JsonSerializer.Serialize(nickname)})";
        // ExecuteScriptAsync 不等待 Promise，改用 DevTools 的 Runtime.evaluate(awaitPromise)
        var args = JsonSerializer.Serialize(new { expression = call, awaitPromise = true, returnByValue = true, userGesture = true });
        var reply = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
        using var outer = JsonDocument.Parse(reply);
        if (outer.RootElement.TryGetProperty("exceptionDetails", out var ex))
            return new(false, "页面脚本出错：" + (ex.TryGetProperty("text", out var t) ? t.GetString() : "未知"));
        var json = outer.RootElement.GetProperty("result").GetProperty("value").GetString() ?? "{}";
        using var doc = JsonDocument.Parse(json);
        return new(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.GetProperty("msg").GetString() ?? "");
    }
}
