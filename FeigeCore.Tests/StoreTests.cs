using FeigeCore.Store;

namespace FeigeCore.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-store-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(dir, "workbench.db");

    public StoreTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static VaultIndex Index(params (string id, string name, string account)[] shops) => new()
    {
        Shops = shops.Select(s => new ShopRecord { ShopId = s.id, ShopName = s.name, AccountKey = s.account, Status = "已登录", Agent = "小贰" }).ToList(),
    };

    [Fact]
    public void NewDatabaseHasSchemaVersion1()
    {
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        Assert.Equal(1, db.SchemaVersion);
    }

    [Fact]
    public void SyncFromVaultDoesNotDuplicateOrOverwriteUserEdits()
    {
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        var shops = new ShopRepository(db);
        var groups = new GroupRepository(db);
        shops.SyncFromVault(Index(("1", "店一", "accA"), ("2", "店二", "accA")));
        var g = groups.Add("童装");
        shops.SetGroup("1", g);
        shops.SetNote("1", "主力店");
        shops.SyncFromVault(Index(("1", "店一改名", "accB"), ("2", "店二", "accA"), ("3", "店三", "accA")));

        var all = shops.All();
        Assert.Equal(3, all.Count);
        var one = all.Single(s => s.ShopId == "1");
        Assert.Equal(g, one.GroupId);
        Assert.Equal("主力店", one.Note);
        Assert.Equal("accA", one.AccountKey);      // 已绑定账号不被覆盖
        Assert.Equal("店一改名", one.ShopName);      // 店名跟随平台
    }

    [Fact]
    public void MessagesKeepOnlyLatest50PerConversation()
    {
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        var msgs = new MessageRepository(db);
        var t0 = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");
        for (var i = 0; i < 60; i++) msgs.Add("1", "c1", $"m{i}", "buyer", $"text{i}", t0.AddSeconds(i), keep: 50);
        var list = msgs.Recent("1", "c1");
        Assert.Equal(50, list.Count);
        Assert.Equal("text10", list.First().Text);
        Assert.Equal("text59", list.Last().Text);
    }

    [Fact]
    public void CorruptFileIsBackedUpAndRecreated()
    {
        File.WriteAllBytes(DbPath, Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray());
        var logs = new List<string>();
        using var db = WorkbenchDb.Open(DbPath, logs.Add);
        Assert.Equal(1, db.SchemaVersion);
        new ShopRepository(db).SyncFromVault(Index(("1", "店一", "a")));
        Assert.Single(new ShopRepository(db).All());
        Assert.Single(Directory.GetFiles(dir, "workbench.db.corrupt-*"));
        Assert.Contains(logs, l => l.Contains("损坏"));
        Assert.True(db.RecoveredFromCorruption);
    }

    [Fact]
    public void LockedDatabaseIsReportedAndNotRenamed()
    {
        using (var first = WorkbenchDb.Open(DbPath, _ => { })) { }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var locker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False");
        locker.Open();
        using (var cmd = locker.CreateCommand()) { cmd.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;"; cmd.ExecuteNonQuery(); }
        var ex = Assert.Throws<WorkbenchDbException>(() => WorkbenchDb.Open(DbPath, _ => { }));
        Assert.Contains("占用", ex.Message);
        Assert.Empty(Directory.GetFiles(dir, "workbench.db.corrupt-*"));
    }

    [Fact]
    public void TruncatedLegacyFileDoesNotThrowAndIsNotRetried()
    {
        var json = Path.Combine(dir, "conversations.json");
        File.WriteAllText(json, "[{\"ShopId\":\"1\",\"Conv");
        var logs = new List<string>();
        using var db = WorkbenchDb.Open(DbPath, logs.Add);
        Assert.Equal(0, db.ImportLegacyConversations(json));
        Assert.Contains(logs, l => l.Contains("旧版消息列表"));
        Assert.Equal(0, db.ImportLegacyConversations(json));
    }

    [Fact]
    public void LegacyRecordMissingFieldsIsSkipped()
    {
        var json = Path.Combine(dir, "conversations.json");
        File.WriteAllText(json, """
            [{"ShopId":"1","Conversation":"c1","Nickname":"甲","LastText":"在吗"},
             {"ShopId":"1","Conversation":"c2","Nickname":"乙","LastText":"好","LastAt":"2026-11-19T20:00:00+08:00"}]
            """);
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        Assert.Equal(1, db.ImportLegacyConversations(json));
        Assert.NotNull(new ConversationRepository(db).Get("1", "c2"));
    }

    [Fact]
    public void LegacyConversationsImportWithoutWaitingState()
    {
        var json = Path.Combine(dir, "conversations.json");
        File.WriteAllText(json, """
            [{"ShopId":"1","ShopName":"店一","Conversation":"c9","Nickname":"买家","LastText":"在吗","LastAt":"2026-11-19T20:00:00+08:00","Unread":2}]
            """);
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        Assert.Equal(1, db.ImportLegacyConversations(json));
        var row = new ConversationRepository(db).Get("1", "c9")!;
        Assert.Equal("买家", row.BuyerNick);
        Assert.Null(row.WaitingSince);
        Assert.Equal(0, row.Unreplied);
        Assert.Equal(0, db.ImportLegacyConversations(json)); // 只导入一次
    }

    [Fact]
    public void ConversationUpsertAndWaitingQuery()
    {
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        var convs = new ConversationRepository(db);
        var t = DateTimeOffset.Parse("2026-11-19T10:00:00+08:00");
        convs.Upsert(new ConversationRow("1", "c1", "甲", "在吗", t, t, 1, "tk", ""));
        convs.Upsert(new ConversationRow("1", "c2", "乙", "好的", t, null, 0, "tk", ""));
        convs.Upsert(new ConversationRow("1", "c1", "甲", "人呢", t.AddMinutes(1), t, 2, "tk", ""));
        var waiting = convs.Waiting();
        var only = Assert.Single(waiting);
        Assert.Equal("人呢", only.LastText);
        Assert.Equal(2, only.Unreplied);
    }

    [Fact]
    public void SettingsRoundTripTypedValues()
    {
        using var db = WorkbenchDb.Open(DbPath, _ => { });
        var s = new SettingsRepository(db);
        Assert.Equal(8, s.Get("pageLimit", 8));
        s.Set("pageLimit", 12);
        s.Set("sound", false);
        Assert.Equal(12, s.Get("pageLimit", 8));
        Assert.False(s.Get("sound", true));
    }
}
