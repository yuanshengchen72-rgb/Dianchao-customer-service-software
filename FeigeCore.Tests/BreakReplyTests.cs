using FeigeCore.BreakReply;

namespace FeigeCore.Tests;

public class BreakScheduleTests
{
    private static DateTimeOffset At(int day, int h, int m) => new(2026, 11, day, h, m, 0, TimeSpan.FromHours(8));

    [Fact]
    public void ParsesLinesAndSeparators()
    {
        var (periods, error) = BreakSchedule.Parse("12:00-14:00\n 18:00 — 19:00 \r\n\n22:30～8:00");
        Assert.Null(error);
        Assert.Equal(3, periods.Count);
        Assert.Equal(new BreakPeriod(new TimeOnly(12, 0), new TimeOnly(14, 0)), periods[0]);
        Assert.Equal(new BreakPeriod(new TimeOnly(18, 0), new TimeOnly(19, 0)), periods[1]);
        Assert.Equal(new BreakPeriod(new TimeOnly(22, 30), new TimeOnly(8, 0)), periods[2]);
    }

    [Theory]
    [InlineData("12:00")]
    [InlineData("12:00-12:00")]
    [InlineData("25:00-26:00")]
    [InlineData("中午")]
    public void RejectsBadLines(string text)
    {
        var (_, error) = BreakSchedule.Parse(text);
        Assert.NotNull(error);
    }

    [Fact]
    public void CurrentStartInsideAndOutside()
    {
        var (p, _) = BreakSchedule.Parse("12:00-14:00");
        Assert.Equal(At(20, 12, 0), BreakSchedule.CurrentStart(p, At(20, 12, 0)));
        Assert.Equal(At(20, 12, 0), BreakSchedule.CurrentStart(p, At(20, 13, 59)));
        Assert.Null(BreakSchedule.CurrentStart(p, At(20, 14, 0)));
        Assert.Null(BreakSchedule.CurrentStart(p, At(20, 11, 59)));
    }

    [Fact]
    public void CurrentStartAcrossMidnight()
    {
        var (p, _) = BreakSchedule.Parse("22:00-08:00");
        Assert.Equal(At(20, 22, 0), BreakSchedule.CurrentStart(p, At(20, 23, 30)));
        Assert.Equal(At(20, 22, 0), BreakSchedule.CurrentStart(p, At(21, 7, 0)));
        Assert.Null(BreakSchedule.CurrentStart(p, At(21, 8, 0)));
    }
}

public class BreakReplyPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 30, 0, TimeSpan.FromHours(8));
    private static readonly BreakReplySettings On = new() { Enabled = true, Periods = "12:00-14:00", Text = "您好亲，客服上班时间为10:00—12:00" };

    private static ChatMessageEvent Msg(SenderKind sender, string conv = "c1", DateTimeOffset? at = null, string text = "在吗", string nick = "买家") =>
        new("s1", conv, Guid.NewGuid().ToString(), sender, nick, text, 1000, at ?? Now.AddSeconds(-5), "");

    [Fact]
    public void RepliesToEveryBuyerMessageInsidePeriod()
    {
        Assert.True(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer), Now));
        Assert.True(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer), Now.AddMinutes(1)));
        Assert.True(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer, at: Now.AddDays(1)), Now.AddDays(1).AddSeconds(5)));
    }

    [Fact]
    public void SkipsWhenOffOutsideOrNotBuyer()
    {
        Assert.False(BreakReplyPolicy.ShouldReply(On with { Enabled = false }, Msg(SenderKind.Buyer), Now));
        Assert.False(BreakReplyPolicy.ShouldReply(On with { Text = "  " }, Msg(SenderKind.Buyer), Now));
        Assert.False(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.HumanAgent), Now));
        Assert.False(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer, at: Now.AddHours(2)), Now.AddHours(2)));
    }

    [Fact]
    public void SkipsMessagesFromBeforePeriodOrTooOld()
    {
        Assert.False(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer, at: Now.Date.AddHours(11).AddMinutes(59)), Now));
        Assert.False(BreakReplyPolicy.ShouldReply(On, Msg(SenderKind.Buyer, at: Now.AddMinutes(-11)), Now));
    }

    [Fact]
    public void FormatRoundTrips()
    {
        var (p, _) = BreakSchedule.Parse("12:00-14:00\n22:30-08:00");
        Assert.Equal("12:00-14:00\n22:30-08:00", BreakSchedule.Format(p));
    }

    [Fact]
    public void RecognisesOwnReplyEvenWhenPreviewTruncated()
    {
        var longText = new string('亲', 300);
        var s = On with { Text = longText };
        Assert.True(BreakReplyPolicy.IsOwnReply(s, Msg(SenderKind.HumanAgent, text: longText[..200])));
        Assert.True(BreakReplyPolicy.IsOwnReply(On, Msg(SenderKind.HumanAgent, text: " 您好亲，客服上班时间为10:00—12:00 ")));
        Assert.False(BreakReplyPolicy.IsOwnReply(On, Msg(SenderKind.HumanAgent, text: "好的亲")));
        Assert.False(BreakReplyPolicy.IsOwnReply(On, Msg(SenderKind.Buyer, text: On.Text)));
        Assert.False(BreakReplyPolicy.IsOwnReply(On with { Text = "" }, Msg(SenderKind.HumanAgent, text: "")));
    }

    [Fact]
    public void RecognisesMultilineOwnReplyAcrossCrlfAndLf()
    {
        var s = On with { Text = "您好亲\r\n客服休息中\r\n稍后回复您" };
        Assert.True(BreakReplyPolicy.IsOwnReply(s, Msg(SenderKind.HumanAgent, text: "您好亲\n客服休息中\n稍后回复您")));
    }

    [Fact]
    public void ReclassifyTurnsOwnReplyIntoAutomatic()
    {
        var m = Msg(SenderKind.HumanAgent, text: On.Text);
        Assert.Equal(SenderKind.Automatic, BreakReplyPolicy.Reclassify(On, m).Sender);
        var other = Msg(SenderKind.HumanAgent, text: "好的");
        Assert.Same(other, BreakReplyPolicy.Reclassify(On, other));
    }
}
