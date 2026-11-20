using System.Net;
using FeigeCore.Sessions;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public sealed class RemoveShopTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-rm-" + Guid.NewGuid().ToString("N"));
    public RemoveShopTests() => Directory.CreateDirectory(dir);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static CookieContainer Jar()
    {
        var j = new CookieContainer();
        j.Add(new Cookie("sessionid", "x", "/", ".jinritemai.com"));
        return j;
    }

    [Fact]
    public void VaultRemoveShopDeletesCookiesAndIndexEntry()
    {
        var vault = new ShopVault(Path.Combine(dir, "vault"));
        vault.SaveShop("1", Jar());
        vault.SaveShop("2", Jar());
        vault.Update(ix => ix.Shops.AddRange([new ShopRecord { ShopId = "1", AccountKey = "a" }, new ShopRecord { ShopId = "2", AccountKey = "a" }]));
        vault.RemoveShop("1");
        Assert.Null(vault.LoadShop("1"));
        Assert.NotNull(vault.LoadShop("2"));
        Assert.Equal(["2"], vault.Load().Shops.Select(s => s.ShopId));
    }

    [Fact]
    public void VaultRemoveAccountDeletesItsShopsOnly()
    {
        var vault = new ShopVault(Path.Combine(dir, "vault"));
        vault.SaveAccount("a", Jar());
        vault.SaveAccount("b", Jar());
        foreach (var id in new[] { "1", "2", "3" }) vault.SaveShop(id, Jar());
        vault.Update(ix =>
        {
            ix.Accounts.AddRange([new AccountRecord { Key = "a" }, new AccountRecord { Key = "b" }]);
            ix.Shops.AddRange([new ShopRecord { ShopId = "1", AccountKey = "a" }, new ShopRecord { ShopId = "2", AccountKey = "a" }, new ShopRecord { ShopId = "3", AccountKey = "b" }]);
        });
        var removed = vault.RemoveAccount("a");
        Assert.Equal(["1", "2"], removed.Order());
        Assert.Null(vault.LoadAccount("a"));
        Assert.NotNull(vault.LoadAccount("b"));
        Assert.Equal(["3"], vault.Load().Shops.Select(s => s.ShopId));
        Assert.Equal(["b"], vault.Load().Accounts.Select(a => a.Key));
    }

    [Fact]
    public void RepositoriesDeleteShopAndItsConversations()
    {
        using var db = WorkbenchDb.Open(Path.Combine(dir, "w.db"), _ => { });
        var shops = new ShopRepository(db);
        var convs = new ConversationRepository(db);
        shops.SyncFromVault(new VaultIndex { Shops = [new ShopRecord { ShopId = "1", ShopName = "店一", AccountKey = "a", Status = "已登录" }, new ShopRecord { ShopId = "2", ShopName = "店二", AccountKey = "a", Status = "已登录" }] });
        var t = DateTimeOffset.Now;
        convs.Upsert(new ConversationRow("1", "c1", "甲", "在吗", t, t, 1, "", ""));
        convs.Upsert(new ConversationRow("2", "c2", "乙", "在吗", t, t, 1, "", ""));
        shops.Delete("1");
        convs.DeleteShop("1");
        Assert.Equal(["2"], shops.All().Select(s => s.ShopId));
        Assert.Equal(["2"], convs.Waiting().Select(c => c.ShopId));
    }

    [Fact]
    public async Task SessionManagerStopRemovesConnection()
    {
        var mgr = new SessionManager(s => new IdleConnection(s.ShopId), _ => { });
        mgr.StartAll([new ShopRecord { ShopId = "1" }, new ShopRecord { ShopId = "2" }]);
        await Task.Delay(150);
        await mgr.StopAsync("1");
        Assert.Equal(["2"], mgr.States.Keys);
        await mgr.DisposeAsync();
    }

    private sealed class IdleConnection(string id) : IShopConnection
    {
        public string ShopId { get; } = id;
        public ShopConnState State => ShopConnState.Online;
        public AgentStatus? Status => null;
        public async Task RunAsync(CancellationToken ct) { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } }
        public Task<StatusResult> SetStatusAsync(AgentStatus status, CancellationToken ct) => Task.FromResult(new StatusResult(true, ""));
    }
}
