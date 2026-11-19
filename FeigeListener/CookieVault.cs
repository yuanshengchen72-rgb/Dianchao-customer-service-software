using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FeigeListener;

/// <summary>
/// 账号库：直接从 WebView2 用户数据目录读取各店铺 profile 的登录 Cookie，
/// 不需要启动浏览器。profile 被浏览器占用时退回到导出的 JSON。
/// </summary>
internal sealed class CookieVault
{
    private static readonly string[] Domains = ["jinritemai.com"];
    private readonly string userDataRoot;
    private readonly byte[] masterKey;

    public CookieVault(string userDataRoot)
    {
        this.userDataRoot = userDataRoot;
        using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(userDataRoot, "Local State")));
        var encrypted = Convert.FromBase64String(
            state.RootElement.GetProperty("os_crypt").GetProperty("encrypted_key").GetString()!);
        if (Encoding.ASCII.GetString(encrypted, 0, 5) != "DPAPI")
            throw new InvalidOperationException("Local State 密钥格式未知");
        masterKey = ProtectedData.Unprotect(encrypted[5..], null, DataProtectionScope.CurrentUser);
    }

    public IEnumerable<string> Profiles() =>
        Directory.EnumerateDirectories(userDataRoot, "WV2Profile_*")
            .Select(d => Path.GetFileName(d)!["WV2Profile_".Length..])
            .Order();

    /// <summary>读取 profile 的 Cookie；被占用时返回 null。</summary>
    public CookieContainer? TryLoad(string profile, out int count)
    {
        count = 0;
        var source = Path.Combine(userDataRoot, "WV2Profile_" + profile, "Network", "Cookies");
        if (!File.Exists(source)) return null;
        var copy = Path.Combine(Path.GetTempPath(), $"feige-cookies-{Guid.NewGuid():N}.db");
        try
        {
            try { File.Copy(source, copy); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            var jar = new CookieContainer();
            using (var db = new SqliteConnection($"Data Source={copy};Mode=ReadOnly;Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT host_key, name, path, encrypted_value FROM cookies";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var host = r.GetString(0);
                    if (!Domains.Any(d => host.EndsWith(d, StringComparison.OrdinalIgnoreCase))) continue;
                    var value = Decrypt((byte[])r[3]);
                    if (value == null) continue;
                    try { jar.Add(new Cookie(r.GetString(1), value, r.GetString(2), host)); count++; }
                    catch (CookieException) { }
                }
            }
            return jar;
        }
        finally
        {
            try { File.Delete(copy); } catch { }
        }
    }

    private string? Decrypt(byte[] blob)
    {
        if (blob.Length < 3 + 12 + 16 || blob[0] != 'v' || blob[1] != '1' || blob[2] != '0') return null;
        var nonce = blob.AsSpan(3, 12);
        var cipher = blob.AsSpan(15, blob.Length - 15 - 16);
        var tag = blob.AsSpan(blob.Length - 16);
        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(masterKey, 16);
            gcm.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException) { return null; }
        // 新版 Chromium 在明文前加 32 字节的 host_key SHA-256。
        var text = plain.Length >= 32 && plain.Take(32).Any(b => b < 0x20 || b > 0x7E)
            ? plain.AsSpan(32) : plain.AsSpan();
        return Encoding.UTF8.GetString(text);
    }

    public static CookieContainer LoadExported(string path, out int count)
    {
        count = 0;
        var jar = new CookieContainer();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var c in doc.RootElement.GetProperty("cookies").EnumerateArray())
        {
            try
            {
                jar.Add(new Cookie(c.GetProperty("name").GetString()!, c.GetProperty("value").GetString()!,
                    c.GetProperty("path").GetString()!, c.GetProperty("domain").GetString()!));
                count++;
            }
            catch (CookieException) { }
        }
        return jar;
    }
}
