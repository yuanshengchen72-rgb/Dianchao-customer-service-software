using FeigeCore.Pages;

namespace FeigeCore.Tests;

public class PagePolicyTests
{
    [Fact]
    public void ThirdPageEvictsLeastRecentlyUsed()
    {
        var p = new PagePolicy(2);
        Assert.Empty(p.Touch("A", preload: false));
        Assert.Empty(p.Touch("B", preload: false));
        Assert.Equal(["A"], p.Touch("C", preload: false));
        Assert.Equal(["C", "B"], p.Order);
    }

    [Fact]
    public void PreloadWhenFullDoesNothing()
    {
        var p = new PagePolicy(2);
        p.Touch("A", false);
        p.Touch("B", false);
        Assert.Null(p.TryPreload("D"));
        Assert.Equal(["B", "A"], p.Order);
    }

    [Fact]
    public void PreloadGoesToTheBackAndIsEvictedFirst()
    {
        var p = new PagePolicy(3);
        p.Touch("A", false);
        Assert.Equal("P", p.TryPreload("P"));
        p.Touch("B", false);
        Assert.Equal(["B", "A", "P"], p.Order);
        Assert.Equal(["P"], p.Touch("C", false));
    }

    [Fact]
    public void TouchExistingMovesToFront()
    {
        var p = new PagePolicy(3);
        p.Touch("A", false);
        p.Touch("B", false);
        Assert.Empty(p.Touch("A", false));
        Assert.Equal(["A", "B"], p.Order);
    }

    [Fact]
    public void LoweringLimitEvictsOldestFirst()
    {
        var p = new PagePolicy(4);
        foreach (var s in new[] { "A", "B", "C", "D" }) p.Touch(s, false);
        Assert.Equal(["A", "B"], p.SetLimit(2));
        Assert.Equal(["D", "C"], p.Order);
    }

    [Fact]
    public void RemoveForgetsPage()
    {
        var p = new PagePolicy(2);
        p.Touch("A", false);
        p.Remove("A");
        Assert.Empty(p.Order);
    }
}
