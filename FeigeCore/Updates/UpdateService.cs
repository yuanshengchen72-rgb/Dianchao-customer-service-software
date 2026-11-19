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

    /// <summary>有比当前新的版本才返回；任何错误返回 null（不影响使用）。</summary>
    public async Task<ReleaseInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            var text = await http.GetStringAsync(manifestUrl, ct);
            var r = JsonSerializer.Deserialize<ReleaseInfo>(text, Json);
            if (r is not { Version.Length: > 0, Length: > 0, Sha256.Length: 64, DownloadUrl.Length: > 0 })
            {
                log?.Invoke("更新清单缺少必要字段，忽略");
                return null;
            }
            if (!Uri.TryCreate(r.DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                !allowedHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase) ||
                !url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"更新包地址不可信（{url?.Host}），忽略");
                return null;
            }
            return CompareVersions(r.Version, currentVersion) > 0 ? r : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"检查更新失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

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
