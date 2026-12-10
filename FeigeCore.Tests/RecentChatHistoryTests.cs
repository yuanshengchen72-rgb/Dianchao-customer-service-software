using FeigeCore.Inbox;
using FeigeCore.Protocol;
using FeigeCore.Store;
using FeigeCore.Vault;

namespace FeigeCore.Tests;

public class RecentChatHistoryTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-21T23:00:00+08:00");

    [Fact]
    public void StepBackWalksThroughVisitedChatsAndPromotesActiveWhenVisitingNew()
    {
        var h = new RecentChatHistory(10);
        Assert.False(h.CanStepBack);

        h.Visit("s1", "温弥良品", "周周学姐", T0);
        Assert.False(h.CanStepBack);

        h.Visit("s2", "诺拉良品", "张三", T0.AddSeconds(10));
        h.Visit("s3", "珀羽优品", "李四", T0.AddSeconds(20));
        Assert.True(h.CanStepBack);
        Assert.Equal("诺拉良品 · 张三", h.Previous!.DisplayTitle);

        // 第一次点「← 上一个」回到 诺拉良品 · 张三
        var b1 = h.StepBack()!;
        Assert.Equal("s2", b1.ShopId);
        Assert.Equal("张三", b1.BuyerNick);

        // 连续第二次点「← 上一个」回到 温弥良品 · 周周学姐
        var b2 = h.StepBack()!;
        Assert.Equal("s1", b2.ShopId);
        Assert.Equal("周周学姐", b2.BuyerNick);
        Assert.False(h.CanStepBack);

        // 在「温弥良品 · 周周学姐」页面处理完后点开新店 s4：此时 s4 的「上一个」应当正是刚看的「温弥良品 · 周周学姐」
        h.Visit("s4", "旧线新织", "王五", T0.AddSeconds(40));
        Assert.Equal("温弥良品 · 周周学姐", h.Previous!.DisplayTitle);
    }

    [Fact]
    public void RecordActivityUpgradesEmptyNickAndSupportsMultipleBuyersInSameShop()
    {
        var h = new RecentChatHistory(10);
        // 在「全部」里点开无未读消息的店铺（初始无买家昵称）
        h.Visit("s1", "温弥良品", "", T0);
        Assert.Equal("温弥良品", h.Current!.DisplayTitle);

        // 客服在页面里给「买家甲」发了回复 -> 自动补全昵称为「买家甲」
        h.RecordActivity("s1", "温弥良品", "买家甲", isCurrentPage: true, T0.AddSeconds(5));
        Assert.Equal("温弥良品 · 买家甲", h.Current!.DisplayTitle);
        Assert.Equal(1, h.Count);

        // 同店又点开「买家乙」回复 -> 保留同店两个不同买家的独立轨迹，可从乙退回甲
        h.RecordActivity("s1", "温弥良品", "买家乙", isCurrentPage: true, T0.AddSeconds(15));
        Assert.Equal(2, h.Count);
        Assert.Equal("温弥良品 · 买家甲", h.Previous!.DisplayTitle);
    }

    [Fact]
    public void CapacityAndRemoveShopMaintainValidCursor()
    {
        var h = new RecentChatHistory(3);
        h.Visit("s1", "店1", "客1", T0);
        h.Visit("s2", "店2", "客2", T0.AddSeconds(1));
        h.Visit("s3", "店3", "客3", T0.AddSeconds(2));
        h.Visit("s4", "店4", "客4", T0.AddSeconds(3));
        Assert.Equal(3, h.Count);
        Assert.Equal(["s4", "s3", "s2"], h.ListRecent().Select(x => x.Entry.ShopId).ToArray());

        h.RemoveShop("s3");
        Assert.Equal("店2 · 客2", h.Previous!.DisplayTitle);
    }

    [Fact]
    public async Task ShopIdentitySyncUpdatesDbVaultHistoryAndEventPumpWithoutLosingNotesOrGroups()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "feige-shopname-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var vault = new ShopVault(Path.Combine(tempDir, "vault"));
            vault.Update(ix =>
            {
                ix.Shops.Add(new ShopRecord
                {
                    ShopId = "1001",
                    ShopName = "忻州市忻府区诺拉斐尔商贸有限公司企业店",
                    AccountKey = "acc1",
                    Agent = "小贰",
                    Status = "已登录",
                });
            });

            using var db = WorkbenchDb.Open(Path.Combine(tempDir, "wb.db"), _ => { });
            var shopRepo = new ShopRepository(db);
            var groupRepo = new GroupRepository(db);
            var convRepo = new ConversationRepository(db);
            var msgRepo = new MessageRepository(db);

            shopRepo.SyncFromVault(vault.Load());
            var gid = groupRepo.Add("主力组");
            shopRepo.SetGroup("1001", gid);
            shopRepo.SetNote("1001", "重点女装店");

            var history = new RecentChatHistory(10);
            history.Visit("1001", "忻州市忻府区诺拉斐尔商贸有限公司企业店", "买家A", T0);

            // 通过 EventPump 收到连接后的最新店名推送
            var ch = EventChannel.Create();
            var inbox = new InboxService([]);
            var pump = new EventPump(ch.Reader, inbox, convRepo, msgRepo, TimeSpan.FromMilliseconds(20), 10, _ => { });
            var seenIdentities = new List<(string ShopId, string ShopName, string Agent)>();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pump.ShopIdentities += list =>
            {
                seenIdentities.AddRange(list);
                tcs.TrySetResult();
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var runTask = Task.Run(() => pump.RunAsync(cts.Token));
            await ch.Writer.WriteAsync(new ShopStatusEvent("1001", "诺拉良品", "小叁", ShopConnState.Online, "", false, T0), cts.Token);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ch.Writer.Complete();
            await runTask;

            Assert.Contains(seenIdentities, x => x.ShopId == "1001" && x.ShopName == "诺拉良品" && x.Agent == "小叁");

            // 更新数据库与账号库：分组与备注完整保留，且重复同值更新返回空（零多余写盘）
            var dbChanged = shopRepo.UpdateIdentities(seenIdentities.Select(x => (x.ShopId, (string?)x.ShopName, (string?)x.Agent)));
            var vaultChanged = vault.UpdateShopIdentities(seenIdentities.Select(x => (x.ShopId, (string?)x.ShopName, (string?)x.Agent)));
            Assert.Equal(["1001"], dbChanged);
            Assert.Equal(["1001"], vaultChanged);

            Assert.Empty(shopRepo.UpdateIdentities([("1001", "诺拉良品", "小叁")]));
            Assert.Empty(vault.UpdateShopIdentities([("1001", "诺拉良品", "小叁")]));

            // 空店名或纯店铺ID兜底值绝不覆盖已有真实店名
            Assert.Empty(shopRepo.UpdateIdentities([("1001", "", ""), ("1001", "1001", null)]));

            var updatedRow = Assert.Single(shopRepo.All());
            Assert.Equal("诺拉良品", updatedRow.ShopName);
            Assert.Equal("小叁", updatedRow.Agent);
            Assert.Equal(gid, updatedRow.GroupId);
            Assert.Equal("重点女装店", updatedRow.Note);
            Assert.Equal("诺拉良品", Assert.Single(vault.Load().Shops).ShopName);

            history.UpdateShopName("1001", "诺拉良品");
            Assert.Equal("诺拉良品 · 买家A", history.Current!.DisplayTitle);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }
}
