namespace FeigeWorkbench;

/// <summary>
/// 自动更新地址：与 tools/publish.config.json 一致（腾讯云 COS，经已备案域名 img.dianchao1688.com 公有读）。
/// 只接受这个主机下的 HTTPS 下载地址。
/// </summary>
internal static class UpdateConfig
{
    public const string ManifestUrl = "https://img.dianchao1688.com/cloud-library/feige-workbench/version.json";
    public static readonly string[] AllowedHosts = ["img.dianchao1688.com"];
}
