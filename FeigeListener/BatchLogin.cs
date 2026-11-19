using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace FeigeListener;

internal sealed record BatchLoginResult(string AccountKey, int Visible, int Succeeded, int Attempted, TimeSpan Elapsed, List<ShopRecord> Shops);

/// <summary>用一个已登录子账号的 Cookie 批量登录名下店铺，写入账号库（命令行和工作台共用）。</summary>
internal static class BatchLogin
{
    public static async Task<BatchLoginResult> RunAsync(ShopVault vault, CookieContainer account, string userAgent,
        string label, Func<ShopEntry, bool> select, int concurrency, Action<string> log, CancellationToken ct)
    {
        var probe = await ShopLoginClient.ProbeAsync(account, userAgent, ct);
        var key = ShopVault.AccountKeyOf(probe.SecUserId);
        vault.SaveAccount(key, account);
        vault.Update(ix =>
        {
            var rec = ix.Accounts.FirstOrDefault(a => a.Key == key) ?? new AccountRecord { Key = key };
            if (!ix.Accounts.Contains(rec)) ix.Accounts.Add(rec);
            if (label != "") rec.Label = label;
            rec.ProbedAt = DateTimeOffset.Now;
            rec.Status = "正常";
        });
        log($"子账号 {key}{(label == "" ? "" : $"（{label}）")} 可见 {probe.Shops.Count} 家店铺，可登录 {probe.Shops.Count(s => s.CanLogin)} 家");

        var targets = probe.Shops.Where(s => s.CanLogin && select(s)).ToList();
        var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var watch = Stopwatch.StartNew();
        var ok = 0;
        var results = new List<ShopRecord>();
        await Task.WhenAll(targets.Select(async shop =>
        {
            await gate.WaitAsync(ct);
            var rec = new ShopRecord { ShopId = shop.ShopId, ShopName = shop.ShopName, AccountKey = key, SubjectId = shop.SubjectId, MemberId = shop.MemberId };
            try
            {
                CookieContainer jar;
                for (var attempt = 1; ; attempt++)
                {
                    try { jar = await ShopLoginClient.LoginShopAsync(account, probe, shop, userAgent, ct); break; }
                    catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested &&
                                               ex is ShopLoginException { AccountExpired: false } or HttpRequestException or TaskCanceledException)
                    {
                        await Task.Delay(1000 * attempt, ct); // 平台偶发 502 等临时错误
                    }
                }
                rec.Agent = await PigeonAgentAsync(jar, userAgent, ct);
                vault.SaveShop(shop.ShopId, jar);
                rec.LoggedInAt = DateTimeOffset.Now;
                rec.Status = "已登录";
                Interlocked.Increment(ref ok);
                log($"  ✓ {shop.ShopName}（{shop.ShopId}）飞鸽客服：{rec.Agent}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                rec.Status = "登录失败";
                rec.Error = ex.Message;
                log($"  ✗ {shop.ShopName}（{shop.ShopId}）：{ex.Message}");
            }
            finally
            {
                gate.Release();
                lock (results) results.Add(rec);
                vault.Update(ix =>
                {
                    ix.Shops.RemoveAll(s => s.ShopId == rec.ShopId);
                    ix.Shops.Add(rec);
                });
            }
        }));
        return new BatchLoginResult(key, probe.Shops.Count, ok, targets.Count, watch.Elapsed, results);
    }

    public static async Task<string> PigeonAgentAsync(CookieContainer jar, string userAgent, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = jar, AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        http.DefaultRequestHeaders.Add("Origin", "https://im.jinritemai.com");
        http.DefaultRequestHeaders.Referrer = new Uri("https://im.jinritemai.com/pc_seller_v2/main/workspace");
        var root = JsonDocument.Parse(await http.GetStringAsync("https://pigeon.jinritemai.com/backstage/currentuser?biz_type=4&_pms=1", ct)).RootElement;
        if (root.GetProperty("code").ToString() != "0")
            throw new InvalidOperationException($"飞鸽不可用：code={root.GetProperty("code")} {root.GetProperty("msg")}");
        return root.GetProperty("data").GetProperty("CustomerServiceInfo").GetProperty("screen_name").GetString() ?? "";
    }
}
