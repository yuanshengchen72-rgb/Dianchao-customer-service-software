using System.Text.Json;
using FeigeCore.Pages;

namespace FeigeCore.Tests;

public class PageScriptTests
{
    [Theory]
    [InlineData("a\"b\\c😀</script>")]
    [InlineData("新钱男装")]
    [InlineData("line1\nline2'x")]
    public void BuildCallPassesArgumentsAsJsonLiterals(string nickname)
    {
        var call = PageScript.BuildCall("(async (n) => n)", nickname);
        Assert.StartsWith("((async (n) => n))(", call);
        var argJson = call[("((async (n) => n))(".Length)..^1];
        Assert.Equal(nickname, JsonSerializer.Deserialize<string>(argJson));
    }

    [Fact]
    public void BuildCallArgsSerializesMixedPrimitives()
    {
        var call = PageScript.BuildCallArgs("(async (n, skip) => n)", "新钱男装", true);
        var argsJson = "[" + call[("((async (n, skip) => n))(".Length)..^1] + "]";
        using var doc = JsonDocument.Parse(argsJson);
        Assert.Equal("新钱男装", doc.RootElement[0].GetString());
        Assert.True(doc.RootElement[1].GetBoolean());
    }

    [Fact]
    public void ParseResultReadsOkAndMessage()
    {
        var reply = """{"result":{"type":"string","value":"{\"ok\":false,\"msg\":\"没找到输入框\"}"}}""";
        var r = PageScript.ParseResult(reply);
        Assert.False(r.Ok);
        Assert.Equal("没找到输入框", r.Message);
    }

    [Fact]
    public void ParseResultReportsScriptException()
    {
        var reply = """{"result":{"type":"object"},"exceptionDetails":{"text":"Uncaught TypeError"}}""";
        var r = PageScript.ParseResult(reply);
        Assert.False(r.Ok);
        Assert.Contains("Uncaught TypeError", r.Message);
    }
}
