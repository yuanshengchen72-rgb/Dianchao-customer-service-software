namespace FeigeWorkbench;

/// <summary>
/// 自动更新地址：与 tools/publish.config.json 一致（腾讯云 COS，经已备案域名 img.dianchao1688.com 公有读）。
/// 只接受这个主机下的 HTTPS 下载地址。
/// </summary>
internal static class UpdateConfig
{
    public const string ManifestUrl = "https://img.dianchao1688.com/cloud-library/feige-workbench/version.json";
    // 发布中心「在线更新」返回限时签名的 COS 下载地址（存储桶域名），以“.”开头按后缀匹配
    public static readonly string[] AllowedHosts = ["img.dianchao1688.com", ".cos.ap-guangzhou.myqcloud.com"];
}
