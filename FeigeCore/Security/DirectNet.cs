using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace FeigeCore.Security;

/// <summary>
/// 防抓包直连传输构造器（仅用于本软件自有授权中心、COS 更新源及抖店飞鸽接口，不影响用户自定义海外 AI 接口）：
/// 1. UseProxy = false 绕过本机系统代理（既防止 Fiddler / Charles / Reqable 系统代理抓包，又避免用户开梯子导致飞鸽频繁闪断）；
/// 2. 校验标准系统根证书链并拦截常见中间人抓包伪造根证书（兼容服务端 SSL 证书正常到期自动续期，无证书过期锁死风险）。
/// </summary>
public static class DirectNet
{
    private static readonly string[] BlockedCertMarkers =
    [
        "DO_NOT_TRUST",
        "Fiddler",
        "Charles Proxy",
        "XK72",
        "Proxyman",
        "Reqable",
        "mitmproxy",
        "PortSwigger",
        "Burp",
        "SunnyNet",
        "HttpCanary",
        "Whistle",
    ];

    public static SocketsHttpHandler CreateHandler(CookieContainer? cookies = null, bool allowAutoRedirect = true)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        if (cookies != null)
        {
            handler.UseCookies = true;
            handler.CookieContainer = cookies;
        }
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = ValidateGenuineCertificate,
        };
        return handler;
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout, Uri? baseAddress = null)
    {
        var client = new HttpClient(CreateHandler()) { Timeout = timeout };
        if (baseAddress != null) client.BaseAddress = baseAddress;
        return client;
    }

    public static bool ValidateGenuineCertificate(
        object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors != SslPolicyErrors.None || certificate == null)
            return false;

        if (ContainsBlockedMarker(certificate.Subject) || ContainsBlockedMarker(certificate.Issuer))
            return false;

        if (chain != null)
        {
            foreach (var elem in chain.ChainElements)
            {
                var cert = elem.Certificate;
                if (ContainsBlockedMarker(cert.Subject) || ContainsBlockedMarker(cert.Issuer))
                    return false;
            }
        }
        return true;
    }

    public static bool IsCleanCertificateSubjectOrIssuer(string text) => !ContainsBlockedMarker(text);

    private static bool ContainsBlockedMarker(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var marker in BlockedCertMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
