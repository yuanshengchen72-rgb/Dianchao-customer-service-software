using FeigeCore.Phrases;
using FeigeCore.Store;

namespace FeigeCore.Tests;

public sealed class PhraseServiceTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "feige-phrase-" + Guid.NewGuid().ToString("N"));
    private readonly WorkbenchDb db;
    private readonly PhraseService svc;

    public PhraseServiceTests()
    {
        Directory.CreateDirectory(dir);
        db = WorkbenchDb.Open(Path.Combine(dir, "w.db"), _ => { });
        svc = new PhraseService(new PhraseRepository(db));
    }

    public void Dispose()
    {
        db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void ImportSupportsPlainTabAndCsvLinesSkippingBlanksAndDuplicates()
    {
        var text = "您好，在的\n\n物流\t快递已经在路上了\n售后,亲，可以申请退货\n您好，在的\n物流\t快递已经在路上了\n";
        Assert.Equal(3, svc.Import(text));
        var all = svc.Search("", null);
        Assert.Equal(3, all.Count);
        Assert.Contains(all, p => p.Group == "默认" && p.Text == "您好，在的");
        Assert.Contains(all, p => p.Group == "物流" && p.Text == "快递已经在路上了");
        Assert.Contains(all, p => p.Group == "售后" && p.Text == "亲，可以申请退货");
    }

    [Fact]
    public void CsvLineWithCommaInsideTextKeepsTheRest()
    {
        Assert.Equal(1, svc.Import("售后,亲，可以退货,运费我们出"));
        Assert.Equal("亲，可以退货,运费我们出", Assert.Single(svc.Search("", "售后")).Text);
    }

    [Fact]
    public void SearchFiltersByKeywordAndGroup()
    {
        svc.Add("物流", "快递已经在路上了");
        svc.Add("物流", "今天下午发货");
        svc.Add("问候", "您好，在的");
        Assert.Equal(2, svc.Search("", "物流").Count);
        Assert.Single(svc.Search("发货", null));
        Assert.Equal(["物流", "问候"], svc.Groups());
    }

    [Fact]
    public void RecordUseMovesPhraseToTop()
    {
        var a = svc.Add("问候", "第一条");
        var b = svc.Add("问候", "第二条");
        Assert.Equal(a.Id, svc.Search("", null)[0].Id);
        svc.RecordUse(b.Id);
        Assert.Equal(b.Id, svc.Search("", null)[0].Id);
    }

    [Fact]
    public void UpdateAndDelete()
    {
        var a = svc.Add("问候", "旧内容");
        svc.Update(a with { Text = "新内容" });
        Assert.Equal("新内容", Assert.Single(svc.Search("", null)).Text);
        svc.Delete(a.Id);
        Assert.Empty(svc.Search("", null));
    }
}
