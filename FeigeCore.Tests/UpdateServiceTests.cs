using System.Net;
using System.Security.Cryptography;
using System.Text;
using FeigeCore.Updates;

namespace FeigeCore.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private static readonly Uri Manifest = new("https://updates.example.com/feige-workbench/version.json");
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-upd-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("installer-bytes-0123456789");
    private static readonly string PayloadSha = Convert.ToHexStringLower(SHA256.HashData(Payload));

    public UpdateServiceTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch (IOException) { } }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(handle(request));
    }

    private static string Json(string version, string url = "https://updates.example.com/feige-workbench/setup.exe", string? sha = null, long? length = null) => $$"""
        {"version":"{{version}}","fileName":"setup.exe","downloadUrl":"{{url}}","sha256":"{{sha ?? PayloadSha}}",
         "length":{{length ?? Payload.Length}},"releaseNotes":"修复","required":false,"publishedAt":"2026-11-20T10:00:00+08:00"}
        """;

    private readonly List<string> logs = [];

    private UpdateService Svc(string manifest, byte[]? payload = null, bool breakDownload = false) =>
        new(new HttpClient(new Stub(req =>
        {
            if (req.RequestUri?.AbsolutePath == Manifest.AbsolutePath) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) };
            if (breakDownload) throw new HttpRequestException("connection reset");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload ?? Payload) };
        })), Manifest, ["updates.example.com"], "1.0.0", dir, logs.Add);

    [Fact]
    public async Task ManifestMissingFieldsReturnsNullAndLogs()
    {
        var r = await Svc("""{"version":"1.0.1","downloadUrl":"https://updates.example.com/a.exe","length":10}""").CheckAsync(CancellationToken.None);
        Assert.Null(r);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task MalformedManifestIsLogged()
    {
        Assert.Null(await Svc("{not json").CheckAsync(CancellationToken.None));
        Assert.Contains(logs, l => l.Contains("更新"));
    }

    [Fact]
    public async Task NonExeInstallerIsRejected() =>
        Assert.Null(await Svc(Json("1.0.1", "https://updates.example.com/feige-workbench/setup.bat")).CheckAsync(CancellationToken.None));

    [Fact]
    public void CompareVersionsIsNumeric()
    {
        Assert.True(UpdateService.CompareVersions("1.0.10", "1.0.9") > 0);
        Assert.Equal(0, UpdateService.CompareVersions("1.0", "1.0.0"));
        Assert.True(UpdateService.CompareVersions("0.9.9", "1.0.0") < 0);
    }

    [Fact]
    public async Task NewerVersionIsReturned()
    {
        var r = await Svc(Json("1.0.1")).CheckAsync(CancellationToken.None);
        Assert.Equal("1.0.1", r!.Version);
        Assert.Equal("修复", r.ReleaseNotes);
    }

    [Fact]
    public async Task SameVersionReturnsNull() => Assert.Null(await Svc(Json("1.0.0")).CheckAsync(CancellationToken.None));

    [Fact]
    public async Task MalformedManifestReturnsNull() => Assert.Null(await Svc("{not json").CheckAsync(CancellationToken.None));

    [Theory]
    [InlineData("http://updates.example.com/feige-workbench/setup.exe")]
    [InlineData("https://evil.example.net/setup.exe")]
    public async Task UntrustedDownloadUrlIsRejected(string url) =>
        Assert.Null(await Svc(Json("1.0.1", url)).CheckAsync(CancellationToken.None));

    [Fact]
    public async Task DownloadVerifiesAndReturnsPath()
    {
        var svc = Svc(Json("1.0.1"));
        var r = await svc.CheckAsync(CancellationToken.None);
        var path = await svc.DownloadAsync(r!, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task HashMismatchIsRejectedAndFileRemoved()
    {
        var svc = Svc(Json("1.0.1", sha: new string('0', 64)));
        var r = await svc.CheckAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAsync(r!, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task LengthMismatchIsRejected()
    {
        var svc = Svc(Json("1.0.1", length: 999));
        var r = await svc.CheckAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAsync(r!, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task InterruptedDownloadLeavesNoFile()
    {
        var svc = Svc(Json("1.0.1"), breakDownload: true);
        var r = await svc.CheckAsync(CancellationToken.None);
        await Assert.ThrowsAsync<HttpRequestException>(() => svc.DownloadAsync(r!, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir));
    }

    private static string CenterJson(string version, string url) =>
        "{\"success\":true,\"code\":\"UPDATE_AVAILABLE\",\"msg\":\"\",\"data\":{\"available\":true,\"release\":{" +
        $"\"channel\":\"stable\",\"platform\":\"win-x64\",\"version\":\"{version}\",\"fileName\":\"飞鸽多店工作台-安装-{version}.exe\"," +
        $"\"sha256\":\"{PayloadSha}\",\"length\":{Payload.Length},\"releaseNotes\":\"中心发布\",\"required\":false," +
        $"\"publishedAt\":\"2026-11-20T10:00:00+08:00\",\"downloadUrl\":\"{url}\",\"downloadExpiresAt\":\"2026-11-20T11:00:00+08:00\"}}}}}}";

    private (UpdateService Svc, List<string?> Auth) CenterSvc(HttpStatusCode code, string json)
    {
        var auth = new List<string?>();
        var svc = new UpdateService(new HttpClient(new Stub(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/product-updates/latest")
            {
                auth.Add(req.Headers.Authorization?.ToString());
                return new HttpResponseMessage(code) { Content = new StringContent(json) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
        })), Manifest, ["updates.example.com", ".cos.ap-guangzhou.myqcloud.com"], "1.0.2", dir, logs.Add);
        return (svc, auth);
    }

    [Fact]
    public async Task ReleaseCenterUpdateIsReadWithBearerAndSignedCosUrl()
    {
        var url = "https://bkt-123.cos.ap-guangzhou.myqcloud.com/published/t/feige/setup-1.0.3.exe?q-sign-algorithm=sha1&q-signature=abc";
        var (svc, auth) = CenterSvc(HttpStatusCode.OK, CenterJson("1.0.3", url));
        var r = await svc.CheckReleaseCenterAsync(new Uri("https://center.example.com"), "AT", "feige-workbench", CancellationToken.None);
        Assert.Equal("1.0.3", r!.Version);
        Assert.Equal(url, r.DownloadUrl);
        Assert.Equal("Bearer AT", Assert.Single(auth));
        var path = await svc.DownloadAsync(r, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ReleaseCenterNoUpdateOrUnauthorizedReturnsNull()
    {
        var (none, _) = CenterSvc(HttpStatusCode.OK, "{\"success\":true,\"code\":\"NO_UPDATE\",\"msg\":\"\",\"data\":{\"available\":false}}");
        Assert.Null(await none.CheckReleaseCenterAsync(new Uri("https://center.example.com"), "AT", "feige-workbench", CancellationToken.None));
        var (unauth, _) = CenterSvc(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"UNAUTHORIZED\",\"msg\":\"x\",\"data\":{}}");
        Assert.Null(await unauth.CheckReleaseCenterAsync(new Uri("https://center.example.com"), "AT", "feige-workbench", CancellationToken.None));
    }

    [Fact]
    public async Task HostSuffixDoesNotMatchLookalikeDomain()
    {
        var (svc, _) = CenterSvc(HttpStatusCode.OK, CenterJson("1.0.3", "https://evil-cos.ap-guangzhou.myqcloud.com.attacker.net/a.exe"));
        Assert.Null(await svc.CheckReleaseCenterAsync(new Uri("https://center.example.com"), "AT", "feige-workbench", CancellationToken.None));
    }
}
