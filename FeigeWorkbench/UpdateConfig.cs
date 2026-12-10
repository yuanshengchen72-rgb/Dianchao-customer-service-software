using FeigeCore.Security;

namespace FeigeWorkbench;

/// <summary>
/// 自动更新地址：密文存于核心保险箱，只接受受信主机下的 HTTPS 下载地址。
/// </summary>
internal static class UpdateConfig
{
    public static string ManifestUrl => SecretVault.Get("update_manifest_url");
    public static readonly string[] AllowedHosts = [SecretVault.Get("update_host_1"), SecretVault.Get("update_host_2")];
}
