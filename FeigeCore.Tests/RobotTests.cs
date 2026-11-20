using System.Net;
using FeigeCore.BreakReply;
using FeigeCore.Robot;
using FeigeCore.Sessions;

namespace FeigeCore.Tests;

public class RobotClientTests
{
    private sealed class Stub(Func<HttpRequestMessage, string, string> handle) : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(handle(request, body)) };
        }
    }

    [Theory]
    [InlineData("{\"code\":0,\"data\":{\"open_status\":1}}", true)]
    [InlineData("{\"code\":0,\"data\":{\"open_status\":0}}", false)]
    public async Task StatusReadsOpenStatus(string reply, bool expected)
    {
        var http = new HttpClient(new Stub((_, _) => reply));
        Assert.Equal(expected, await RobotClient.IsOpenAsync(http, CancellationToken.None));
    }

    [Fact]
    public async Task StatusUnknownOnError()
    {
        var http = new HttpClient(new Stub((_, _) => "{\"code\":10005,\"msg\":\"登录过期\"}"));
        Assert.Null(await RobotClient.IsOpenAsync(http, CancellationToken.None));
    }

    [Fact]
    public async Task ScenesFromSceneConfig()
    {
        var http = new HttpClient(new Stub((_, _) => """
            {"code":0,"data":{"config_groups":[
              {"group_key":"intercept_group","editable":false},
              {"group_key":"presale_scene_group","editable":true,"open_status":1},
              {"group_key":"presale_canal_group","editable":true},
              {"group_key":"aftersale_scene_group","editable":true,"open_status":0}]}}
            """));
        Assert.Equal(["PreSale"], await RobotClient.OpenScenesAsync(http, CancellationToken.None));
    }

    [Fact]
    public async Task ScenesNullWhenNoneFound()
    {
        var http = new HttpClient(new Stub((_, _) => "{\"code\":0,\"data\":{\"config_groups\":[]}}"));
        Assert.Null(await RobotClient.OpenScenesAsync(http, CancellationToken.None));
    }

    [Fact]
    public async Task CloseAndOpenPostSameBodiesAsPage()
    {
        var stub = new Stub((_, _) => "{\"code\":0,\"data\":null}");
        var http = new HttpClient(stub);
        Assert.True((await RobotClient.CloseAsync(http, CancellationToken.None)).Ok);
        Assert.True((await RobotClient.OpenAsync(http, ["PreSale", "AfterSale"], CancellationToken.None)).Ok);
        Assert.Equal(("POST", "/backstage/intelligence_robot/close"), (stub.Calls[0].Method, stub.Calls[0].Path));
        Assert.Contains("\"close_type\":1", stub.Calls[0].Body);
        Assert.Equal("/backstage/intelligence_robot/open", stub.Calls[1].Path);
        Assert.Equal("{\"open_scenes\":[\"PreSale\",\"AfterSale\"]}", stub.Calls[1].Body);
    }

    [Fact]
    public async Task CloseReportsPlatformError()
    {
        var http = new HttpClient(new Stub((_, _) => "{\"code\":7,\"msg\":\"无权限\"}"));
        var r = await RobotClient.CloseAsync(http, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("无权限", r.Message);
    }
}

public class BreakRobotSwitcherTests
{
    private sealed class FakeApi : IRobotApi
    {
        public readonly Dictionary<string, bool?> Open = [];
        public readonly Dictionary<string, string[]?> Scenes = [];
        public readonly HashSet<string> FailClose = [];
        public readonly HashSet<string> FailOpen = [];
        public readonly List<string> Calls = [];

        public Task<bool?> IsOpenAsync(string shop, CancellationToken ct) => Task.FromResult(Open.GetValueOrDefault(shop));
        public Task<string[]?> OpenScenesAsync(string shop, CancellationToken ct) => Task.FromResult(Scenes.GetValueOrDefault(shop));
        public Task<StatusResult> CloseAsync(string shop, CancellationToken ct)
        {
            Calls.Add("close " + shop);
            if (FailClose.Contains(shop)) return Task.FromResult(new StatusResult(false, "x"));
            Open[shop] = false;
            return Task.FromResult(new StatusResult(true, ""));
        }
        public Task<StatusResult> OpenAsync(string shop, string[] scenes, CancellationToken ct)
        {
            Calls.Add($"open {shop} {string.Join(",", scenes)}");
            if (FailOpen.Contains(shop)) return Task.FromResult(new StatusResult(false, "x"));
            Open[shop] = true;
            return Task.FromResult(new StatusResult(true, ""));
        }
    }

    private static (BreakRobotSwitcher, FakeApi, Dictionary<string, string[]>) Make()
    {
        var api = new FakeApi();
        var store = new Dictionary<string, string[]>();
        var sw = new BreakRobotSwitcher(api, () => new(store), d => { store.Clear(); foreach (var kv in d) store[kv.Key] = kv.Value; }, _ => { });
        return (sw, api, store);
    }

    [Fact]
    public async Task ClosesOpenShopsRemembersScenesAndRestores()
    {
        var (sw, api, store) = Make();
        api.Open["a"] = true; api.Scenes["a"] = ["PreSale"];
        api.Open["b"] = false;
        api.Open["c"] = true; api.Scenes["c"] = null; // 读不到场景按默认两个
        await sw.CloseAsync(["a", "b", "c"], CancellationToken.None);
        Assert.Equal(["close a", "close c"], api.Calls);
        Assert.Equal(["PreSale"], store["a"]);
        Assert.Equal(["PreSale", "AfterSale"], store["c"]);
        Assert.False(store.ContainsKey("b"));

        api.Calls.Clear();
        await sw.CloseAsync(["a", "b", "c"], CancellationToken.None); // 已关的不重复处理
        Assert.Empty(api.Calls);

        await sw.RestoreAsync(CancellationToken.None);
        Assert.Equal(["open a PreSale", "open c PreSale,AfterSale"], api.Calls);
        Assert.Empty(store);
    }

    [Fact]
    public async Task FailuresAreRetried()
    {
        var (sw, api, store) = Make();
        api.Open["a"] = true; api.Scenes["a"] = ["PreSale", "AfterSale"];
        api.FailClose.Add("a");
        await sw.CloseAsync(["a"], CancellationToken.None);
        Assert.Empty(store);
        api.FailClose.Clear();
        sw.ResetChecked();
        await sw.CloseAsync(["a"], CancellationToken.None);
        Assert.True(store.ContainsKey("a"));

        api.FailOpen.Add("a");
        await sw.RestoreAsync(CancellationToken.None);
        Assert.True(store.ContainsKey("a"));
        api.FailOpen.Clear();
        await sw.RestoreAsync(CancellationToken.None);
        Assert.Empty(store);
    }

    [Fact]
    public async Task UnknownStatusIsLeftAlone()
    {
        var (sw, api, store) = Make();
        api.Open["a"] = null;
        await sw.CloseAsync(["a"], CancellationToken.None);
        Assert.Empty(api.Calls);
        Assert.Empty(store);
    }

    [Fact]
    public async Task ManualOpenUsesSavedScenesThenSceneConfigAndStopsBreakFromTouchingIt()
    {
        var (sw, api, store) = Make();
        store["a"] = ["PreSale"];
        api.Open["a"] = false;
        api.Open["b"] = false; api.Scenes["b"] = ["AfterSale"];
        api.Open["c"] = false;
        Assert.True((await sw.SetAsync("a", true, CancellationToken.None)).Ok);
        Assert.True((await sw.SetAsync("b", true, CancellationToken.None)).Ok);
        Assert.True((await sw.SetAsync("c", true, CancellationToken.None)).Ok);
        Assert.Equal(["open a PreSale", "open b AfterSale", "open c PreSale,AfterSale"], api.Calls);
        Assert.Empty(store);
        api.Calls.Clear();
        await sw.CloseAsync(["a", "b", "c"], CancellationToken.None); // 休息中手动开启的不再自动关
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task ManualCloseIsNotReopenedWhenBreakEnds()
    {
        var (sw, api, store) = Make();
        store["a"] = ["PreSale"];
        api.Open["b"] = true;
        Assert.True((await sw.SetAsync("a", false, CancellationToken.None)).Ok);
        Assert.True((await sw.SetAsync("b", false, CancellationToken.None)).Ok);
        Assert.Empty(store);
        api.Calls.Clear();
        await sw.RestoreAsync(CancellationToken.None);
        Assert.Empty(api.Calls);
    }
}
