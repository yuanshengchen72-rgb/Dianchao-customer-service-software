using System.Text.Json;

namespace FeigeCore.Pages;

public sealed record PageResult(bool Ok, string Message);

/// <summary>在官方飞鸽页面里执行的脚本（统一返回 JSON 字符串 {ok,msg}）及调用串、结果解析。</summary>
public static class PageScript
{
    /// <summary>在会话列表里点开昵称一致的买家，并用输入框提示「发送给 昵称，…」核对。</summary>
    public const string OpenConversation = """
        (async (nickname) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const opened = () => [...document.querySelectorAll('textarea')]
            .some(t => visible(t) && (t.getAttribute('placeholder') || '').startsWith('发送给 ' + nickname + '，'));
          const items = () => [...document.querySelectorAll('[data-qa-id="qa-conversation-chat-item"]')]
            .filter(el => visible(el) && [...el.querySelectorAll('span, div')]
              .some(s => s.childElementCount === 0 && s.textContent.trim() === nickname));
          if (opened()) return JSON.stringify({ ok: true, msg: '' });
          for (let round = 0; round < 16; round++) {
            const found = items();
            if (found.length) {
              found[0].click();
              for (let i = 0; i < 25; i++) { if (opened()) return JSON.stringify({ ok: true, msg: '' }); await sleep(200); }
              return JSON.stringify({ ok: false, msg: '点开了会话但没核对到买家昵称（可能有同名买家）' });
            }
            const name = round % 2 === 0 ? '当前会话' : '最近联系';
            const tab = [...document.querySelectorAll('div, span')]
              .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim().startsWith(name));
            if (tab) tab.click();
            await sleep(400);
          }
          return JSON.stringify({ ok: false, msg: '飞鸽会话列表里没找到这个买家' });
        })
        """;

    /// <summary>在当前会话输入框的光标处插入文字（不发送）。</summary>
    public const string InsertText = """
        (async (text) => {
          const box = [...document.querySelectorAll('textarea')]
            .find(t => t.getClientRects().length > 0 && (t.getAttribute('placeholder') || '').startsWith('发送给 '));
          if (!box) return JSON.stringify({ ok: false, msg: '没找到输入框，请先在页面里点开一个买家会话' });
          const start = box.selectionStart ?? box.value.length, end = box.selectionEnd ?? box.value.length;
          const value = box.value.slice(0, start) + text + box.value.slice(end);
          Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(box, value);
          box.dispatchEvent(new Event('input', { bubbles: true }));
          box.focus();
          box.selectionStart = box.selectionEnd = start + text.length;
          return JSON.stringify({ ok: true, msg: '' });
        })
        """;

    /// <summary>
    /// 自动回复：在当前会话输入框填入文字并点「发送」，输入框清空才算发出。
    /// 输入框里已有内容（客服的草稿）时不动，返回失败。
    /// </summary>
    public const string FillAndSend = """
        (async (text) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const box = [...document.querySelectorAll('textarea')]
            .find(t => visible(t) && (t.getAttribute('placeholder') || '').startsWith('发送给 '));
          if (!box) return JSON.stringify({ ok: false, msg: '没找到输入框' });
          if (box.value.trim() !== '') return JSON.stringify({ ok: false, msg: '输入框里已有内容，没有自动发送' });
          Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(box, text);
          box.dispatchEvent(new Event('input', { bubbles: true }));
          await sleep(300);
          const btn = [...document.querySelectorAll('[data-qa-id="qa-send-message-button"]')].find(visible);
          if (!btn) return JSON.stringify({ ok: false, msg: '没找到发送按钮' });
          btn.click();
          for (let i = 0; i < 25; i++) { await sleep(200); if (box.value.trim() === '') return JSON.stringify({ ok: true, msg: '' }); }
          return JSON.stringify({ ok: false, msg: '点了发送但输入框没有清空，可能没发出去' });
        })
        """;

    /// <summary>生成“(脚本)(参数…)”调用串；参数一律按 JSON 字面量传入，避免引号、换行等破坏脚本。</summary>
    public static string BuildCall(string script, params string[] args) =>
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
