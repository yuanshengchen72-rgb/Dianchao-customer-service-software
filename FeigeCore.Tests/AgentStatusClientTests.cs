using System.Net;
using FeigeCore.Sessions;

namespace FeigeCore.Tests;

public class AgentStatusClientTests
{
    private sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            handle(request, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
    }

    [Theory]
    [InlineData(AgentStatus.Rest, "{\"status\":0}")]
    [InlineData(AgentStatus.Online, "{\"status\":1}")]
    [InlineData(AgentStatus.Offline, "{\"status\":2}")]
    public async Task SetPostsStatusValue(AgentStatus status, string expectedBody)
    {
        string? url = null, body = null;
        var http = new HttpClient(new Stub((req, b) =>
        {
            url = req.RequestUri!.AbsolutePath;
            body = b;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"msg\":\"\"}") };
        }));
        var r = await AgentStatusClient.SetAsync(http, status, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Equal("/backstage/uponlineservice", url);
        Assert.Equal(expectedBody, body);
    }

    [Fact]
    public async Task SetReportsPlatformError()
    {
        var http = new HttpClient(new Stub((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":10005,\"msg\":\"登录过期\"}") }));
        var r = await AgentStatusClient.SetAsync(http, AgentStatus.Online, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("登录过期", r.Message);
    }

    [Fact]
    public async Task GetFindsOwnStatusByAgentId()
    {
        var http = new HttpClient(new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"code":0,"data":[{"service_name":"别人","service_toutiao_id_str":"111","online_status":1},
                                  {"service_name":"小贰","service_toutiao_id_str":"222","online_status":0}]}
                """),
        }));
        Assert.Equal(AgentStatus.Rest, await AgentStatusClient.GetAsync(http, "222", "小贰", CancellationToken.None));
    }

    [Fact]
    public async Task GetFallsBackToAgentNameAndReturnsNullWhenMissing()
    {
        var http = new HttpClient(new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"code":0,"data":[{"service_name":"小贰","online_status":2}]}"""),
        }));
        Assert.Equal(AgentStatus.Offline, await AgentStatusClient.GetAsync(http, "", "小贰", CancellationToken.None));
        Assert.Null(await AgentStatusClient.GetAsync(http, "", "不存在", CancellationToken.None));
    }

    [Fact]
    public void AgentIdIsSubAccountIdNotShopMainAccount()
    {
        var user = System.Text.Json.JsonDocument.Parse("""
            {"ShopId":"198981200","ToutiaoId":"2250000000776","SubToutiaoId":"7440677907888528931",
             "CustomerServiceInfo":{"id":"7440677907888528931","screen_name":"小贰"}}
            """).RootElement;
        Assert.Equal("7440677907888528931", AgentStatusClient.AgentIdOf(user));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"code":10005,"msg":"未登录"}""")]
    [InlineData(HttpStatusCode.OK, """{"code":10008,"msg":"登录过期"}""")]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized")]
    [InlineData(HttpStatusCode.OK, "<html><body>请重新登录 passport.jinritemai.com</body></html>")]
    public async Task GetThrowsLoginExpiredWhenAuthInvalid(HttpStatusCode status, string body)
    {
        var http = new HttpClient(new Stub((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body) }));
        await Assert.ThrowsAsync<LoginExpiredException>(() => AgentStatusClient.GetAsync(http, "222", "小贰", CancellationToken.None));
    }

    [Fact]
    public async Task GetReturnsNullOnTransientGatewayHtml()
    {
        var http = new HttpClient(new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html><body>502 Bad Gateway</body></html>"),
        }));
        Assert.Null(await AgentStatusClient.GetAsync(http, "222", "小贰", CancellationToken.None));
    }
}
