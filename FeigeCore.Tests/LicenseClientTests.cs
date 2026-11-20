using System.Net;
using System.Text.Json;
using FeigeCore.Licensing;

namespace FeigeCore.Tests;

public sealed class LicenseClientTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-lic-" + Guid.NewGuid().ToString("N"));
    public LicenseClientTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch (IOException) { } }

    private sealed class Stub(Func<HttpRequestMessage, string, (HttpStatusCode, string)> handle) : HttpMessageHandler
    {
        public readonly List<(string Path, string Body, string? Auth)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
            var (code, json) = handle(request, body);
            return new HttpResponseMessage(code) { Content = new StringContent(json) };
        }
    }

    private const string SessionJson = """
        {"success":true,"code":"AUTHORIZED","msg":"ok","data":{"accessToken":"AT","refreshToken":"RT",
         "accessExpiresAt":"2026-11-20T03:00:00+00:00","refreshExpiresAt":"2026-12-20T03:00:00+00:00",
         "accountId":"a1","login":"13800000000","displayName":"小王","accountExpiresAt":"2027-11-20T00:00:00+00:00",
         "deviceId":"d1","deviceName":"PC-1","activeDeviceCount":1,"maxDevices":2,"mustChangePassword":true,"product":"feige-workbench"}}
        """;

    private LicenseClient Client(Stub stub) =>
        new(new HttpClient(stub) { BaseAddress = new Uri("https://center.example.com") }, "feige-workbench", "1.0.2");

    [Fact]
    public async Task SignInSendsProductAndDeviceAndParsesSession()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, SessionJson));
        var r = await Client(stub).SignInAsync("13800000000", "pw", "inst-1", "PC-1", CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Equal("RT", r.Session!.RefreshToken);
        Assert.True(r.Session.MustChangePassword);
        Assert.Equal("小王", r.Session.DisplayName);
        var (path, body, _) = Assert.Single(stub.Calls);
        Assert.Equal("/v1/software-auth/sign-in", path);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("feige-workbench", doc.RootElement.GetProperty("product").GetString());
        Assert.Equal("inst-1", doc.RootElement.GetProperty("installationId").GetString());
        Assert.Equal("1.0.2", doc.RootElement.GetProperty("softwareVersion").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "INVALIDCREDENTIALS", LicenseFailure.BadCredentials)]
    [InlineData(HttpStatusCode.Locked, "ACCOUNTDISABLED", LicenseFailure.Revoked)]
    [InlineData(HttpStatusCode.Locked, "ACCOUNTEXPIRED", LicenseFailure.Revoked)]
    [InlineData(HttpStatusCode.Conflict, "DEVICELIMITREACHED", LicenseFailure.Device)]
    [InlineData(HttpStatusCode.Conflict, "DEVICEPENDING", LicenseFailure.Device)]
    public async Task FailuresAreClassifiedWithServerMessage(HttpStatusCode status, string code, LicenseFailure kind)
    {
        var stub = new Stub((_, _) => (status, "{\"success\":false,\"code\":\"" + code + "\",\"msg\":\"服务端说明\",\"data\":{}}"));
        var r = await Client(stub).SignInAsync("1", "2", "i", "d", CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(kind, r.Failure);
        Assert.Equal("服务端说明", r.Message);
    }

    [Fact]
    public async Task NetworkErrorIsOfflineNotRevoked()
    {
        var stub = new Stub((_, _) => throw new HttpRequestException("no route"));
        var r = await Client(stub).RefreshAsync("RT", "inst-1", CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(LicenseFailure.Offline, r.Failure);
    }

    [Fact]
    public async Task ChangePasswordUsesBearerToken()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, """{"success":true,"code":"OK","msg":"","data":{}}"""));
        var r = await Client(stub).ChangePasswordAsync("AT", "old", "new", CancellationToken.None);
        Assert.True(r.Ok);
        var (path, _, auth) = Assert.Single(stub.Calls);
        Assert.Equal("/v1/software-auth/change-password", path);
        Assert.Equal("Bearer AT", auth);
    }

    [Fact]
    public void TokenStoreRoundTripsAndClears()
    {
        var store = new LicenseStore(dir);
        Assert.Null(store.Load());
        store.Save(new StoredLicense("13800000000", "RT", DateTimeOffset.Parse("2026-11-20T00:00:00Z")));
        var back = store.Load()!;
        Assert.Equal("RT", back.RefreshToken);
        Assert.DoesNotContain("RT", File.ReadAllText(Path.Combine(dir, "license.dat")));   // 加密存放
        var id = store.InstallationId();
        Assert.Equal(id, new LicenseStore(dir).InstallationId());
        store.Clear();
        Assert.Null(store.Load());
    }

    [Theory]
    [InlineData(LicenseFailure.Offline, 10, LicenseDecision.Allow)]      // 断网，上次验证 10 小时前：放行
    [InlineData(LicenseFailure.Offline, 80, LicenseDecision.NeedLogin)]  // 断网超过 72 小时：要求联网登录
    [InlineData(LicenseFailure.Revoked, 1, LicenseDecision.Locked)]      // 停用/到期：立即锁定
    [InlineData(LicenseFailure.Device, 1, LicenseDecision.Locked)]
    [InlineData(LicenseFailure.Unauthorized, 1, LicenseDecision.NeedLogin)]
    public void GateDecidesFromFailureAndLastVerified(LicenseFailure failure, int hoursSinceVerified, LicenseDecision expected)
    {
        var now = DateTimeOffset.Parse("2026-11-20T12:00:00Z");
        Assert.Equal(expected, LicenseGate.Decide(failure, now.AddHours(-hoursSinceVerified), now));
    }
}
