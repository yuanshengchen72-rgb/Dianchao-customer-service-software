using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace FeigeCore.Licensing;

/// <summary>软件账号会话（发布中心 /v1/software-auth 返回的 data）。</summary>
public sealed record LicenseSession(string AccessToken, string RefreshToken, DateTimeOffset AccessExpiresAt, DateTimeOffset RefreshExpiresAt,
    string AccountId, string Login, string? DisplayName, DateTimeOffset? AccountExpiresAt, string DeviceId, string DeviceName,
    int ActiveDeviceCount, int MaxDevices, bool MustChangePassword, string Product);

/// <summary>Offline：连不上发布中心；Unauthorized：登录状态失效需重登；BadCredentials：账号或密码错；
/// Revoked：账号停用/到期/被锁；Device：设备超限或待审批；Other：其他。</summary>
public enum LicenseFailure { None, Offline, Unauthorized, BadCredentials, Revoked, Device, Other }

public sealed record LicenseResult(bool Ok, LicenseFailure Failure, string Message, LicenseSession? Session = null);

/// <summary>
/// 发布中心软件账号授权（多软件版，本软件的产品标识 feige-workbench）。
/// 只与发布中心通信；不保存密码，只保存加密的 refresh token。
/// </summary>
public sealed class LicenseClient(HttpClient http, string product, string softwareVersion)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LicenseResult> SignInAsync(string login, string password, string installationId, string deviceName, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v1/software-auth/sign-in", new
        {
            login = login.Trim(), password, installationId, deviceName, softwareVersion, product,
        }, null, ct);

    public Task<LicenseResult> RefreshAsync(string refreshToken, string installationId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v1/software-auth/refresh", new { refreshToken, installationId, softwareVersion, product }, null, ct);

    public Task<LicenseResult> ChangePasswordAsync(string accessToken, string currentPassword, string newPassword, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v1/software-auth/change-password", new { currentPassword, newPassword }, accessToken, ct);

    public Task<LicenseResult> SignOutAsync(string refreshToken, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v1/software-auth/sign-out", new { refreshToken }, null, ct);

    private async Task<LicenseResult> SendAsync(HttpMethod method, string path, object body, string? bearer, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Json) };
            req.Headers.Add("X-Software-Product", product);
            if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var res = await http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonElement root;
            try { root = JsonDocument.Parse(text).RootElement; }
            catch (JsonException) { return new(false, LicenseFailure.Offline, $"发布中心返回异常（HTTP {(int)res.StatusCode}）"); }
            var ok = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            var code = root.TryGetProperty("code", out var c) ? c.ToString() : "";
            var msg = root.TryGetProperty("msg", out var m) ? m.ToString() : "";
            if (ok)
            {
                LicenseSession? session = null;
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("accessToken", out _))
                    session = data.Deserialize<LicenseSession>(Json);
                return new(true, LicenseFailure.None, msg, session);
            }
            var failure = code.ToUpperInvariant() switch
            {
                "INVALIDCREDENTIALS" => LicenseFailure.BadCredentials,
                "ACCOUNTDISABLED" or "ACCOUNTEXPIRED" or "TEMPORARILYLOCKED" => LicenseFailure.Revoked,
                "DEVICELIMITREACHED" or "DEVICEPENDING" or "DEVICEUNAVAILABLE" => LicenseFailure.Device,
                "UNAUTHORIZED" => LicenseFailure.Unauthorized,
                _ when (int)res.StatusCode >= 500 => LicenseFailure.Offline,
                _ when (int)res.StatusCode == 401 => LicenseFailure.Unauthorized,
                _ => LicenseFailure.Other,
            };
            return new(false, failure, msg == "" ? $"登录失败（{code}）" : msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, LicenseFailure.Offline, "连不上授权服务器，请检查网络");
        }
    }
}

public sealed record StoredLicense(string Login, string RefreshToken, DateTimeOffset LastVerified);

/// <summary>本机保存的授权：refresh token 用 DPAPI（当前用户）加密；安装 ID 首次生成后固定（用于设备授权）。</summary>
public sealed class LicenseStore(string dataRoot)
{
    private static readonly byte[] Entropy = "DouDianFeigePilot.license.v1"u8.ToArray();
    private string FilePath => Path.Combine(dataRoot, "license.dat");
    private string IdPath => Path.Combine(dataRoot, "installation-id");

    public StoredLicense? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<StoredLicense>(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException) { return null; }
    }

    public void Save(StoredLicense license)
    {
        Directory.CreateDirectory(dataRoot);
        var cipher = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(license), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(FilePath, cipher);
    }

    public void Clear()
    {
        try { File.Delete(FilePath); } catch (IOException) { }
    }

    public string InstallationId()
    {
        Directory.CreateDirectory(dataRoot);
        if (File.Exists(IdPath) && Guid.TryParse(File.ReadAllText(IdPath).Trim(), out var g)) return g.ToString();
        var id = Guid.NewGuid().ToString();
        File.WriteAllText(IdPath, id);
        return id;
    }
}

public enum LicenseDecision { Allow, NeedLogin, Locked }

/// <summary>授权检查失败时怎么办：断网 72 小时内照常使用；停用、到期、设备不允许立即锁定；登录失效要求重新登录。</summary>
public static class LicenseGate
{
    public static readonly TimeSpan OfflineGrace = TimeSpan.FromHours(72);

    public static LicenseDecision Decide(LicenseFailure failure, DateTimeOffset lastVerified, DateTimeOffset now) => failure switch
    {
        LicenseFailure.None => LicenseDecision.Allow,
        LicenseFailure.Offline => now - lastVerified <= OfflineGrace ? LicenseDecision.Allow : LicenseDecision.NeedLogin,
        LicenseFailure.Revoked or LicenseFailure.Device => LicenseDecision.Locked,
        _ => LicenseDecision.NeedLogin,
    };
}
