using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FeigeCore.Vault;

public sealed record StoredCookie(string Name, string Value, string Domain, string Path, bool Secure, bool HttpOnly, DateTime Expires);

public sealed class AccountRecord
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTimeOffset? ProbedAt { get; set; }
    public string Status { get; set; } = "";
}

public sealed class ShopRecord
{
    public string ShopId { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string AccountKey { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string MemberId { get; set; } = "";
    public string Agent { get; set; } = "";
    public DateTimeOffset? LoggedInAt { get; set; }
    public string Status { get; set; } = "";
    public string Error { get; set; } = "";
}

public sealed class VaultIndex
{
    public List<AccountRecord> Accounts { get; set; } = [];
    public List<ShopRecord> Shops { get; set; } = [];
}

/// <summary>
/// 本机账号库：子账号与各店铺的 Cookie 用 Windows DPAPI（当前用户）加密存放；
/// index.json 只有店名、编号和状态，不含凭证。
/// </summary>
public sealed class ShopVault
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly byte[] Entropy = "DouDianFeigePilot.vault.v1"u8.ToArray();
    private readonly object gate = new();
    public string Root { get; }

    public ShopVault(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DouDianFeigePilot", "vault");
        Directory.CreateDirectory(Path.Combine(Root, "accounts"));
        Directory.CreateDirectory(Path.Combine(Root, "shops"));
    }

    private string IndexPath => Path.Combine(Root, "index.json");

    public VaultIndex Load()
    {
        lock (gate)
            return File.Exists(IndexPath)
                ? JsonSerializer.Deserialize<VaultIndex>(File.ReadAllText(IndexPath)) ?? new()
                : new();
    }

    public void Update(Action<VaultIndex> change)
    {
        lock (gate)
        {
            var index = File.Exists(IndexPath)
                ? JsonSerializer.Deserialize<VaultIndex>(File.ReadAllText(IndexPath)) ?? new()
                : new VaultIndex();
            change(index);
            var tmp = IndexPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(index, Json));
            File.Move(tmp, IndexPath, overwrite: true);
        }
    }

    public static string AccountKeyOf(string secUserId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secUserId)))[..16];

    public void SaveAccount(string key, CookieContainer jar) => Write(Path.Combine(Root, "accounts", key + ".dat"), jar);
    public CookieContainer? LoadAccount(string key) => Read(Path.Combine(Root, "accounts", key + ".dat"));
    /// <summary>从本机移除一家店：删除加密登录资料和索引记录。</summary>
    public void RemoveShop(string shopId)
    {
        lock (gate)
        {
            try { File.Delete(Path.Combine(Root, "shops", shopId + ".dat")); } catch (IOException) { }
        }
        Update(ix => ix.Shops.RemoveAll(s => s.ShopId == shopId));
    }

    /// <summary>从本机移除一个子账号及其名下全部店铺，返回被移除的店铺 ID。</summary>
    public IReadOnlyList<string> RemoveAccount(string accountKey)
    {
        var shops = Load().Shops.Where(s => s.AccountKey == accountKey).Select(s => s.ShopId).ToList();
        foreach (var id in shops) RemoveShop(id);
        lock (gate)
        {
            try { File.Delete(Path.Combine(Root, "accounts", accountKey + ".dat")); } catch (IOException) { }
        }
        Update(ix => ix.Accounts.RemoveAll(a => a.Key == accountKey));
        return shops;
    }

    public void SaveShop(string shopId, CookieContainer jar) => Write(Path.Combine(Root, "shops", shopId + ".dat"), jar);
    public CookieContainer? LoadShop(string shopId) => Read(Path.Combine(Root, "shops", shopId + ".dat"));

    private void Write(string path, CookieContainer jar)
    {
        var cookies = jar.GetAllCookies().Where(c => !c.Expired)
            .Select(c => new StoredCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly, c.Expires)).ToList();
        var plain = JsonSerializer.SerializeToUtf8Bytes(cookies);
        var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        lock (gate)
        {
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, path, overwrite: true);
        }
    }

    private CookieContainer? Read(string path)
    {
        byte[] cipher;
        lock (gate)
        {
            if (!File.Exists(path)) return null;
            cipher = File.ReadAllBytes(path);
        }
        var cookies = JsonSerializer.Deserialize<List<StoredCookie>>(ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser))!;
        var jar = new CookieContainer();
        foreach (var c in cookies)
        {
            if (c.Expires != DateTime.MinValue && c.Expires < DateTime.Now) continue;
            try { jar.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain) { Secure = c.Secure, HttpOnly = c.HttpOnly, Expires = c.Expires }); }
            catch (CookieException) { }
        }
        return jar;
    }
}
