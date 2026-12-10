using FeigeCore.AiReply;
using FeigeCore.Licensing;
using FeigeCore.Pages;
using FeigeCore.Security;

namespace FeigeCore.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-sec-" + Guid.NewGuid().ToString("N"));

    public SecurityTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void SecretVaultDecryptsAllCoreAssetsAccurately()
    {
        Assert.Equal("f8a69f1719916z", SecretVault.Get("feige_ws_salt"));
        Assert.StartsWith("https://pigeon.jinritemai.com/", SecretVault.Get("feige_get_link_url"));
        Assert.Contains("qa-conversation-chat-item", PageScript.OpenConversation);
        Assert.Contains("qa-send-message-button", PageScript.FillAndSend);
        Assert.Equal(34, DefaultKeywordRules.Create().Count);
        Assert.Contains("转人工", AiReplySettings.DefaultHandoffKeywords);
    }

    [Fact]
    public void DirectNetBypassesSystemProxyAndRejectsMitmCertificates()
    {
        using var handler = DirectNet.CreateHandler();
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);

        Assert.False(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=DO_NOT_TRUST_FiddlerRoot, O=DO_NOT_TRUST"));
        Assert.False(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=Charles Proxy CA (21 Nov 2026)"));
        Assert.False(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=Reqable Proxy Root CA"));
        Assert.False(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=mitmproxy"));
        Assert.False(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=SunnyNet"));

        Assert.True(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=*.dianchao1688.com, O=TrustAsia Technologies"));
        Assert.True(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=R10, O=Let's Encrypt, C=US"));
        Assert.True(DirectNet.IsCleanCertificateSubjectOrIssuer("CN=GlobalSign RSA OV SSL CA 2018"));
    }

    [Fact]
    public void RuntimeGuardVerifiesLiveSessionAndOfflineGrace()
    {
        var store = new LicenseStore(dir);
        var now = new DateTimeOffset(2026, 11, 21, 17, 0, 0, TimeSpan.FromHours(8));

        // 无本地授权且无会话 -> 拒绝
        Assert.False(RuntimeGuard.HasValidLicenseState(null, store, now));

        // 有效在线会话 -> 允许
        var live = new LicenseSession("token-1234567890", "ref-1", now.AddHours(1), now.AddDays(7),
            "acc-1", "18200886788", "测试", null, "dev-1", "PC", 1, 2, false, "feige-workbench");
        Assert.True(RuntimeGuard.HasValidLicenseState(live, store, now));

        // 72 小时离线宽限期内 -> 允许；超过 72 小时 -> 拒绝
        store.Save(new StoredLicense("18200886788", "refresh-valid", now.AddHours(-24)));
        Assert.True(RuntimeGuard.HasValidLicenseState(null, store, now));
        Assert.False(RuntimeGuard.HasValidLicenseState(null, store, now.AddHours(60)));
    }

    [Fact]
    public void VaultEncryptsSubAccountCredentialsAndPrunesEmptyGhostAccounts()
    {
        var vault = new FeigeCore.Vault.ShopVault(Path.Combine(dir, "vault"));
        vault.Update(ix =>
        {
            ix.Accounts.Add(new FeigeCore.Vault.AccountRecord { Key = "ghost1", Status = "正常" });
            ix.Accounts.Add(new FeigeCore.Vault.AccountRecord { Key = "ghost2", Status = "正常" });
            ix.Accounts.Add(new FeigeCore.Vault.AccountRecord { Key = "active1", Label = "小贰", Status = "正常" });
            ix.Shops.Add(new FeigeCore.Vault.ShopRecord { ShopId = "s1", ShopName = "诺拉良品", AccountKey = "active1", Status = "已登录" });
        });

        // 清理 0 店铺且无邮箱记录的残留空壳子账号
        var pruned = vault.PruneEmptyAccounts();
        Assert.Equal(2, pruned);
        Assert.Single(vault.Load().Accounts);

        // 本机 DPAPI 加密存储邮箱与密码（磁盘无明文，取消勾选可随时清除密码）
        vault.SaveCredential("active1", "test_sub@163.com", "SamplePass#99");
        var rawFile = File.ReadAllText(Path.Combine(dir, "vault", "creds", "active1.dat"), System.Text.Encoding.Latin1);
        Assert.DoesNotContain("SamplePass#99", rawFile);
        Assert.DoesNotContain("SamplePass#99", File.ReadAllText(Path.Combine(dir, "vault", "index.json")));

        var loaded = vault.LoadCredential("active1");
        Assert.NotNull(loaded);
        Assert.Equal("test_sub@163.com", loaded.LoginId);
        Assert.Equal("SamplePass#99", loaded.Password);
        Assert.True(vault.Load().Accounts[0].HasSavedPassword);

        vault.SaveCredential("active1", "test_sub@163.com", "");
        Assert.Null(vault.LoadCredential("active1"));
        Assert.False(vault.Load().Accounts[0].HasSavedPassword);
        Assert.Equal("test_sub@163.com", vault.Load().Accounts[0].LoginId);

        // 严格拒绝非邮箱/非手机号（如点开小眼睛后的明文密码），并能自动清洗已误存的历史记录
        Assert.True(FeigeCore.Vault.ShopVault.IsValidLoginAccount("xishiyinanz@163.com"));
        Assert.True(FeigeCore.Vault.ShopVault.IsValidLoginAccount("18200886788"));
        Assert.False(FeigeCore.Vault.ShopVault.IsValidLoginAccount("SamplePwd123."));

        vault.Update(ix =>
        {
            ix.Accounts.Add(new FeigeCore.Vault.AccountRecord
            {
                Key = "badpwd1",
                LoginId = "SamplePwd123.",
                Label = "SamplePwd123.（客服1）",
                HasSavedPassword = true,
                Status = "正常",
            });
            ix.Shops.Add(new FeigeCore.Vault.ShopRecord
            {
                ShopId = "s2",
                ShopName = "测试二店",
                AccountKey = "badpwd1",
                Agent = "客服1",
                Status = "已登录",
            });
        });
        vault.PruneEmptyAccounts();
        var cleaned = vault.Load().Accounts.First(a => a.Key == "badpwd1");
        Assert.Equal("", cleaned.LoginId);
        Assert.Equal("客服1", cleaned.Label);
        Assert.False(cleaned.HasSavedPassword);

        vault.SetAccountRemark("badpwd1", "女装一组");
        Assert.Equal("女装一组", vault.Load().Accounts.First(a => a.Key == "badpwd1").Remark);
    }
}
