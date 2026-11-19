using System.Net;
using Microsoft.Web.WebView2.Core;

namespace FeigeWorkbench.Pages;

internal static class CookieInjector
{
    /// <summary>
    /// 清空该店 profile 的 Cookie，换成账号库里的登录资料。
    /// .NET 会把 Domain=.jinritemai.com 记成不带点的 "jinritemai.com"；WebView2 里不带点表示仅本主机，
    /// im./pigeon. 子域就收不到 sessionid。主域（只有一个点）的 Cookie 一定是全站共享的，补回前导点。
    /// </summary>
    public static void Inject(CoreWebView2CookieManager manager, CookieContainer jar)
    {
        manager.DeleteAllCookies();
        foreach (Cookie c in jar.GetAllCookies())
        {
            if (c.Expired) continue;
            var domain = c.Domain;
            if (!domain.StartsWith('.') && domain.Count(ch => ch == '.') == 1) domain = "." + domain;
            var cookie = manager.CreateCookie(c.Name, c.Value, domain, string.IsNullOrEmpty(c.Path) ? "/" : c.Path);
            cookie.IsSecure = c.Secure;
            cookie.IsHttpOnly = c.HttpOnly;
            if (c.Expires != DateTime.MinValue) cookie.Expires = c.Expires;
            manager.AddOrUpdateCookie(cookie);
        }
    }
}
