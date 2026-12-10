using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace FeigeCore.Updates;

public sealed record ReleaseInfo(string Version, string FileName, string DownloadUrl, string Sha256, long Length,
    string ReleaseNotes, bool Required, DateTimeOffset PublishedAt);

/// <summary>
/// 自动更新（参照云商品库，但不需要发布中心账号）：读 COS 上的 version.json，
/// 只接受 HTTPS 且主机在白名单内的下载地址；下载后校验长度和 SHA-256，失败不留文件。
/// </summary>
public sealed class UpdateService(HttpClient http, Uri manifestUrl, IReadOnlyCollection<string> allowedHosts,
    string currentVersion, string downloadDir, Action<string>? log = null)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>COS 上的 version.json：有比当前新的版本才返回；附带时间戳防 CDN 缓存；任何错误返回 null（不影响使用）。</summary>
    public async Task<ReleaseInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            var sep = string.IsNullOrEmpty(manifestUrl.Query) ? "?" : "&";
            var freshUrl = new Uri($"{manifestUrl}{sep}t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            var text = await http.GetStringAsync(freshUrl, ct);
            return Accept(JsonSerializer.Deserialize<ReleaseInfo>(text, Json));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            log?.Invoke($"检查更新失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 发布中心「在线更新」：GET /v1/product-updates/latest（带软件账号 access token，按产品返回）。
    /// 下载地址是限时签名的 COS 地址。没有更新、未授权或出错都返回 null。
    /// </summary>
    public async Task<ReleaseInfo?> CheckReleaseCenterAsync(Uri center, string accessToken, string product, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(center, $"/v1/product-updates/latest?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            req.Headers.Add("X-Software-Product", product);
            using var res = await http.SendAsync(req, ct);
            var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
            if (!res.IsSuccessStatusCode || !(root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True))
            {
                log?.Invoke($"发布中心检查更新失败：HTTP {(int)res.StatusCode} {(root.TryGetProperty("msg", out var m) ? m.ToString() : "")}");
                return null;
            }
            var data = root.GetProperty("data");
            if (!data.TryGetProperty("available", out var av) || av.ValueKind != JsonValueKind.True || !data.TryGetProperty("release", out var rel))
                return null;
            return Accept(rel.Deserialize<ReleaseInfo>(Json));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            log?.Invoke($"发布中心检查更新失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 校验更新信息：字段齐全；只接受 HTTPS；主机在白名单（以“.”开头的条目按域名后缀匹配，如 .cos.ap-guangzhou.myqcloud.com）；
    /// 安装包是 .exe；版本比当前新。
    /// </summary>
    private ReleaseInfo? Accept(ReleaseInfo? r)
    {
        if (r is not { Version.Length: > 0, Length: > 0, Sha256.Length: 64, DownloadUrl.Length: > 0 })
        {
            log?.Invoke("更新信息缺少必要字段，忽略");
            return null;
        }
        if (!Uri.TryCreate(r.DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || !HostAllowed(url.Host) ||
            !(url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
              (Path.GetExtension(url.AbsolutePath) == "" && (r.FileName ?? "").EndsWith(".exe", StringComparison.OrdinalIgnoreCase))))
        {
            log?.Invoke($"更新包地址不可信（{url?.Host}），忽略");
            return null;
        }
        return CompareVersions(r.Version, currentVersion) > 0 ? r : null;
    }

    private bool HostAllowed(string host) => allowedHosts.Any(h =>
        h.StartsWith('.') ? host.EndsWith(h, StringComparison.OrdinalIgnoreCase) && host.Length > h.Length
                          : host.Equals(h, StringComparison.OrdinalIgnoreCase));

    /// <summary>下载并校验，成功返回本地安装包路径；长度或哈希不符抛 <see cref="InvalidDataException"/>。</summary>
    public async Task<string> DownloadAsync(ReleaseInfo r, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(downloadDir);
        var safeName = Path.GetFileName(r.FileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"setup-{r.Version}.exe";
        var final = Path.Combine(downloadDir, safeName);
        var temp = final + ".part";
        try
        {
            using (var res = await http.GetAsync(r.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                await using var src = await res.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(temp);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                    sha.AppendData(buffer, 0, n);
                    total += n;
                    if (total > r.Length) throw new InvalidDataException("下载内容比声明的大");
                    progress?.Report((double)total / r.Length);
                }
                if (total != r.Length) throw new InvalidDataException($"长度不符（{total}/{r.Length}）");
                if (!Convert.ToHexStringLower(sha.GetHashAndReset()).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 校验不符");
            }
            File.Move(temp, final, overwrite: true);
            return final;
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        var pb = b.Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var d = (i < pa.Length ? pa[i] : 0) - (i < pb.Length ? pb[i] : 0);
            if (d != 0) return Math.Sign(d);
        }
        return 0;
    }

    /// <summary>静默运行安装包（安装完成后由安装包重新启动程序），调用方随后退出。</summary>
    public static void LaunchInstaller(string path) =>
        Process.Start(new ProcessStartInfo(path, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTAPP") { UseShellExecute = true });
}
