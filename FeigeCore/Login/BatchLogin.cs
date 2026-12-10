using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FeigeCore.Security;

namespace FeigeCore.Login;

public sealed record BatchLoginResult(string AccountKey, int Visible, int Succeeded, int Attempted, TimeSpan Elapsed, List<ShopRecord> Shops);

/// <summary>用一个已登录子账号的 Cookie 批量登录名下店铺，写入账号库（命令行和工作台共用）。</summary>
public static class BatchLogin
{
    public static async Task<BatchLoginResult> RunAsync(ShopVault vault, CookieContainer account, string userAgent,
        string label, Func<ShopEntry, bool> select, int concurrency, Action<string> log, CancellationToken ct,
        string loginId = "")
    {
        var cleanLogin = ShopVault.IsValidLoginAccount(loginId) ? loginId.Trim() : "";
        var probe = await ShopLoginClient.ProbeAsync(account, userAgent, ct);
        var key = ShopVault.AccountKeyOf(probe.SecUserId);
        vault.SaveAccount(key, account);
        vault.Update(ix =>
        {
            var rec = ix.Accounts.FirstOrDefault(a => a.Key == key) ?? new AccountRecord { Key = key };
            if (!ix.Accounts.Contains(rec)) ix.Accounts.Add(rec);
            if (label != "") rec.Label = label;
            if (cleanLogin != "") rec.LoginId = cleanLogin;
            rec.ProbedAt = DateTimeOffset.Now;
            rec.Status = "正常";
        });
        log($"子账号 {key}{(label == "" ? (cleanLogin == "" ? "" : $"（{cleanLogin}）") : $"（{label}）")} 可见 {probe.Shops.Count} 家店铺，可登录 {probe.Shops.Count(s => s.CanLogin)} 家");

        var existing = vault.Load();
        var healthyOtherAccounts = existing.Accounts
            .Where(a => a.Key != key && a.Status != "需要重新登录")
            .Select(a => a.Key)
            .ToHashSet();
        var boundToOther = existing.Shops
            .Where(s => s.Status == "已登录" && healthyOtherAccounts.Contains(s.AccountKey))
            .Select(s => s.ShopId)
            .ToHashSet();

        var allTargets = probe.Shops.Where(s => s.CanLogin && select(s)).ToList();
        var targets = new List<ShopEntry>(allTargets.Count);
        foreach (var shop in allTargets)
        {
            if (boundToOther.Contains(shop.ShopId))
            {
                log($"  ↷ 跳过 {shop.ShopName}（{shop.ShopId}）：已绑定另一正常子账号，避免覆盖串号");
                continue;
            }
            targets.Add(shop);
        }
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
        // 登录完成后自动补全直观的子账号显示名（优先「邮箱（客服名）」，其次邮箱或客服昵称，绝不留空显示哈希码）
        vault.Update(ix =>
        {
            if (ix.Accounts.FirstOrDefault(a => a.Key == key) is not { } rec) return;
            var agentName = results.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Agent))?.Agent
                            ?? ix.Shops.FirstOrDefault(s => s.AccountKey == key && !string.IsNullOrWhiteSpace(s.Agent))?.Agent
                            ?? "";
            var effectiveLogin = cleanLogin != "" ? cleanLogin : rec.LoginId;
            if (label == "")
            {
                if (effectiveLogin != "" && agentName != "" && !string.Equals(effectiveLogin, agentName, StringComparison.OrdinalIgnoreCase))
                    rec.Label = $"{effectiveLogin}（{agentName}）";
                else if (effectiveLogin != "")
                    rec.Label = effectiveLogin;
                else if (agentName != "" && string.IsNullOrWhiteSpace(rec.Label))
                    rec.Label = agentName;
            }
        });
        return new BatchLoginResult(key, probe.Shops.Count, ok, targets.Count, watch.Elapsed, results);
    }

    public static async Task<string> PigeonAgentAsync(CookieContainer jar, string userAgent, CancellationToken ct)
    {
        using var http = new HttpClient(DirectNet.CreateHandler(jar))
            { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        http.DefaultRequestHeaders.Add("Origin", SecretVault.Get("feige_im_origin"));
        http.DefaultRequestHeaders.Referrer = new Uri(SecretVault.Get("feige_workspace_url"));
        var root = JsonDocument.Parse(await http.GetStringAsync(SecretVault.Get("feige_currentuser_url"), ct)).RootElement;
        if (root.GetProperty("code").ToString() != "0")
            throw new InvalidOperationException($"飞鸽不可用：code={root.GetProperty("code")} {root.GetProperty("msg")}");
        return root.GetProperty("data").GetProperty("CustomerServiceInfo").GetProperty("screen_name").GetString() ?? "";
    }
}
