using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FeigeCore.Vault;

public sealed record StoredCookie(string Name, string Value, string Domain, string Path, bool Secure, bool HttpOnly, DateTime Expires);

public sealed record SavedAccountCredential(string LoginId, string Password);

public sealed class AccountRecord
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string LoginId { get; set; } = "";
    public string Remark { get; set; } = "";
    public bool HasSavedPassword { get; set; }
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
    private static readonly byte[] CredEntropy = "DouDianFeigePilot.subcred.v1"u8.ToArray();
    private readonly object gate = new();
    public string Root { get; }

    public ShopVault(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DouDianFeigePilot", "vault");
        Directory.CreateDirectory(Path.Combine(Root, "accounts"));
        Directory.CreateDirectory(Path.Combine(Root, "shops"));
        Directory.CreateDirectory(Path.Combine(Root, "creds"));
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
            try { File.Delete(Path.Combine(Root, "creds", accountKey + ".dat")); } catch (IOException) { }
        }
        Update(ix => ix.Accounts.RemoveAll(a => a.Key == accountKey));
        return shops;
    }

    /// <summary>严格校验是否为合法的抖店子账号登录标识（仅限标准邮箱或 11 位手机号，彻底拒绝把密码误当账号名）。</summary>
    public static bool IsValidLoginAccount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim();
        if (s.Contains(' ') || s.Length > 80) return false;
        var at = s.IndexOf('@');
        if (at > 0 && at < s.Length - 3 && s.IndexOf('.', at + 2) > at)
            return true;
        var digits = s.StartsWith("+86", StringComparison.Ordinal) ? s[3..].Trim('-', ' ') : s;
        return digits.Length == 11 && digits[0] == '1' && digits[1] is >= '3' and <= '9' && digits.All(char.IsAsciiDigit);
    }

    public void SetAccountRemark(string accountKey, string remark)
    {
        var clean = remark.Trim();
        Update(ix =>
        {
            if (ix.Accounts.FirstOrDefault(a => a.Key == accountKey) is { } rec)
                rec.Remark = clean;
        });
    }

    /// <summary>按需同步账号库 index.json 中已有店铺的最新店铺名与客服昵称（无变化时不写磁盘）。</summary>
    public IReadOnlyList<string> UpdateShopIdentities(IEnumerable<(string ShopId, string? ShopName, string? Agent)> updates)
    {
        var list = updates.Where(u => !string.IsNullOrWhiteSpace(u.ShopId)).ToList();
        if (list.Count == 0) return [];

        var changed = new List<string>();
        lock (gate)
        {
            if (!File.Exists(IndexPath)) return [];
            var index = JsonSerializer.Deserialize<VaultIndex>(File.ReadAllText(IndexPath)) ?? new VaultIndex();
            foreach (var (id, rawName, rawAgent) in list)
            {
                foreach (var s in index.Shops.Where(x => x.ShopId == id))
                {
                    var nextName = !string.IsNullOrWhiteSpace(rawName) && rawName.Trim() != id ? rawName.Trim() : s.ShopName;
                    var nextAgent = !string.IsNullOrWhiteSpace(rawAgent) ? rawAgent.Trim() : s.Agent;
                    if (nextName == s.ShopName && nextAgent == s.Agent) continue;
                    s.ShopName = nextName;
                    s.Agent = nextAgent;
                    changed.Add(id);
                }
            }
            if (changed.Count > 0)
            {
                var tmp = IndexPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(index, Json));
                File.Move(tmp, IndexPath, overwrite: true);
            }
        }
        return changed.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>本机 DPAPI 加密保存子账号登录名与可选密码（仅当 loginId 为合法邮箱/手机号时才保存，password 为空时清除已存密码）。</summary>
    public void SaveCredential(string accountKey, string loginId, string? password)
    {
        var cleanLogin = IsValidLoginAccount(loginId) ? loginId.Trim() : "";
        var cleanPwd = password ?? "";
        var credPath = Path.Combine(Root, "creds", accountKey + ".dat");

        // 若未识别到合法邮箱/手机号（例如扫码登录），或者密码等于账号名，绝不落盘无效凭证
        if (cleanLogin == "" || cleanPwd == "" || string.Equals(cleanLogin, cleanPwd, StringComparison.Ordinal))
        {
            lock (gate)
            {
                try { File.Delete(credPath); } catch (IOException) { }
            }
            Update(ix =>
            {
                if (ix.Accounts.FirstOrDefault(a => a.Key == accountKey) is { } rec)
                {
                    if (cleanLogin != "") rec.LoginId = cleanLogin;
                    rec.HasSavedPassword = false;
                }
            });
            return;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new SavedAccountCredential(cleanLogin, cleanPwd));
        var cipher = ProtectedData.Protect(payload, CredEntropy, DataProtectionScope.CurrentUser);
        lock (gate)
        {
            Directory.CreateDirectory(Path.Combine(Root, "creds"));
            var tmp = credPath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, credPath, overwrite: true);
        }
        Update(ix =>
        {
            if (ix.Accounts.FirstOrDefault(a => a.Key == accountKey) is { } rec)
            {
                rec.LoginId = cleanLogin;
                rec.HasSavedPassword = true;
            }
        });
    }

    public SavedAccountCredential? LoadCredential(string accountKey)
    {
        var credPath = Path.Combine(Root, "creds", accountKey + ".dat");
        byte[] cipher;
        lock (gate)
        {
            if (!File.Exists(credPath)) return null;
            cipher = File.ReadAllBytes(credPath);
        }
        try
        {
            var plain = ProtectedData.Unprotect(cipher, CredEntropy, DataProtectionScope.CurrentUser);
            var cred = JsonSerializer.Deserialize<SavedAccountCredential>(plain);
            if (cred != null && !IsValidLoginAccount(cred.LoginId)) return null;
            return cred;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// 启动自检与历史修复：
    /// 1. 若旧版因点击密码框“小眼睛”误把非邮箱/非手机号当成了 LoginId 或写进了 Label，自动抹除并恢复为纯客服昵称；
    /// 2. 自动清理名下 0 店铺且无有效登录账号的残留空记录。
    /// </summary>
    public int PruneEmptyAccounts()
    {
        var removedKeys = new List<string>();
        var sanitizedCredKeys = new List<string>();
        Update(ix =>
        {
            foreach (var acc in ix.Accounts)
            {
                var agent = ix.Shops.FirstOrDefault(s => s.AccountKey == acc.Key && !string.IsNullOrWhiteSpace(s.Agent))?.Agent ?? "";
                if (!string.IsNullOrEmpty(acc.LoginId) && !IsValidLoginAccount(acc.LoginId))
                {
                    acc.LoginId = "";
                    acc.HasSavedPassword = false;
                    acc.Label = agent;
                    sanitizedCredKeys.Add(acc.Key);
                }
                else if (acc.Label.Contains('（') && acc.Label.EndsWith('）'))
                {
                    var prefix = acc.Label[..acc.Label.IndexOf('（')].Trim();
                    if (prefix != "" && !IsValidLoginAccount(prefix) && prefix.All(c => c < 128))
                    {
                        acc.Label = agent;
                        sanitizedCredKeys.Add(acc.Key);
                    }
                }
            }

            var activeKeys = ix.Shops.Select(s => s.AccountKey).ToHashSet();
            foreach (var acc in ix.Accounts.Where(a => !activeKeys.Contains(a.Key) && !a.HasSavedPassword && !IsValidLoginAccount(a.LoginId)).ToList())
            {
                removedKeys.Add(acc.Key);
                ix.Accounts.Remove(acc);
            }
        });
        lock (gate)
        {
            foreach (var k in sanitizedCredKeys)
            {
                try { File.Delete(Path.Combine(Root, "creds", k + ".dat")); } catch (IOException) { }
            }
            foreach (var k in removedKeys)
            {
                try { File.Delete(Path.Combine(Root, "accounts", k + ".dat")); } catch (IOException) { }
                try { File.Delete(Path.Combine(Root, "creds", k + ".dat")); } catch (IOException) { }
            }
        }
        return removedKeys.Count;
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
