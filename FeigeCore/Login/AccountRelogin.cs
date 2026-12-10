using System.Collections.Concurrent;
using System.Net;

namespace FeigeCore.Login;

/// <summary>店铺掉登录时用所属子账号重登；同一子账号的探测结果缓存 1 分钟，子账号失效后 5 分钟内不再尝试。</summary>
public sealed class AccountRelogin(ShopVault vault, string userAgent, Action<string> log, Action<string>? onAccountExpired = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();
    private readonly ConcurrentDictionary<string, (DateTime At, AccountProbe? Probe, CookieContainer? Jar)> cache = new();

    public void Invalidate(string accountKey) => cache.TryRemove(accountKey, out _);

    public async Task<CookieContainer?> ReloginAsync(ShopRecord shop, CancellationToken ct)
    {
        var gate = locks.GetOrAdd(shop.AccountKey, _ => new SemaphoreSlim(1, 1));
        AccountProbe? probe;
        CookieContainer? account;
        await gate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(shop.AccountKey, out var c) &&
                DateTime.UtcNow - c.At < (c.Probe == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1)))
            {
                (probe, account) = (c.Probe, c.Jar);
            }
            else
            {
                account = vault.LoadAccount(shop.AccountKey);
                probe = null;
                if (account != null)
                {
                    try { probe = await ShopLoginClient.ProbeAsync(account, userAgent, ct); }
                    catch (ShopLoginException ex) when (ex.AccountExpired)
                    {
                        log($"子账号 {shop.AccountKey} 登录已失效，需要重新登录：{ex.Message}");
                        vault.Update(ix => { if (ix.Accounts.FirstOrDefault(a => a.Key == shop.AccountKey) is { } a) a.Status = "需要重新登录"; });
                        onAccountExpired?.Invoke(shop.AccountKey);
                    }
                }
                else if (!string.IsNullOrEmpty(shop.AccountKey))
                {
                    log($"子账号 {shop.AccountKey} 缺少登录凭证，需要重新登录");
                    vault.Update(ix => { if (ix.Accounts.FirstOrDefault(a => a.Key == shop.AccountKey) is { } a) a.Status = "需要重新登录"; });
                    onAccountExpired?.Invoke(shop.AccountKey);
                }
                cache[shop.AccountKey] = (DateTime.UtcNow, probe, account);
            }
        }
        finally { gate.Release(); }
        if (probe == null || account == null) return null;

        var entry = probe.Shops.FirstOrDefault(s => s.ShopId == shop.ShopId)
            ?? throw new ShopLoginException("子账号已看不到这家店");
        var jar = await ShopLoginClient.LoginShopAsync(account, probe, entry, userAgent, ct);
        vault.SaveShop(shop.ShopId, jar);
        vault.Update(ix =>
        {
            if (ix.Shops.FirstOrDefault(s => s.ShopId == shop.ShopId) is { } r)
            {
                if (!string.IsNullOrWhiteSpace(entry.ShopName)) r.ShopName = entry.ShopName.Trim();
                r.LoggedInAt = DateTimeOffset.Now;
                r.Status = "已登录";
                r.Error = "";
            }
        });
        return jar;
    }
}
