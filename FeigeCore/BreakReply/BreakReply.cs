using System.Text.RegularExpressions;

namespace FeigeCore.BreakReply;

/// <summary>自动回复的设置（存在设置键 <see cref="Key"/>）。只在设置的时间段里回复。</summary>
public sealed record BreakReplySettings
{
    public const string Key = "breakReply";
    public bool Enabled { get; init; }
    /// <summary>每行一段，如「12:00-14:00」；可跨零点。</summary>
    public string Periods { get; init; } = "12:00-14:00";
    public string Text { get; init; } = "";
}

public sealed record BreakPeriod(TimeOnly Start, TimeOnly End);

public static partial class BreakSchedule
{
    [GeneratedRegex(@"^(\d{1,2}):(\d{2})\s*[-—～~至到]+\s*(\d{1,2}):(\d{2})$")]
    private static partial Regex Line();

    /// <summary>解析时间段；任一行格式不对时返回错误说明。</summary>
    public static (IReadOnlyList<BreakPeriod> Periods, string? Error) Parse(string text)
    {
        var list = new List<BreakPeriod>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Replace('：', ':');
            if (line == "") continue;
            var m = Line().Match(line);
            if (!m.Success || !TryTime(m.Groups[1].Value, m.Groups[2].Value, out var start) || !TryTime(m.Groups[3].Value, m.Groups[4].Value, out var end))
                return ([], $"「{raw.Trim()}」格式不对，应为 12:00-14:00");
            if (start == end) return ([], $"「{raw.Trim()}」开始和结束时间相同");
            list.Add(new BreakPeriod(start, end));
        }
        return (list, null);
    }

    private static bool TryTime(string h, string m, out TimeOnly t)
    {
        t = default;
        if (!int.TryParse(h, out var hh) || !int.TryParse(m, out var mm) || hh > 23 || mm > 59) return false;
        t = new TimeOnly(hh, mm);
        return true;
    }

    /// <summary>把时间段写回设置用的文字（每行「HH:mm-HH:mm」）。</summary>
    public static string Format(IEnumerable<BreakPeriod> periods) =>
        string.Join("\n", periods.Select(p => Hm(p.Start) + "-" + Hm(p.End)));

    private static string Hm(TimeOnly t) => t.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>当前所在休息段的开始时刻；不在休息时间返回 null。</summary>
    public static DateTimeOffset? CurrentStart(IReadOnlyList<BreakPeriod> periods, DateTimeOffset now)
    {
        var t = TimeOnly.FromTimeSpan(now.TimeOfDay);
        var today = new DateTimeOffset(now.Date, now.Offset);
        foreach (var p in periods)
        {
            if (p.Start < p.End)
            {
                if (t >= p.Start && t < p.End) return today + p.Start.ToTimeSpan();
            }
            else if (t >= p.Start) return today + p.Start.ToTimeSpan();
            else if (t < p.End) return today.AddDays(-1) + p.Start.ToTimeSpan();
        }
        return null;
    }
}

/// <summary>
/// 判断哪些买家消息要自动回复：开启、在设置的时间段内、消息在本时间段开始之后发出且在 10 分钟以内。每条买家消息都回。
/// </summary>
public sealed class BreakReplyPolicy
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public static bool ShouldReply(BreakReplySettings s, ChatMessageEvent m, DateTimeOffset now)
    {
        if (!s.Enabled || string.IsNullOrWhiteSpace(s.Text) || m.Sender != SenderKind.Buyer) return false;
        return Window(s, now) is { } start && m.At >= start && now - m.At <= MaxAge;
    }

    private static DateTimeOffset? Window(BreakReplySettings s, DateTimeOffset now)
    {
        var (periods, error) = BreakSchedule.Parse(s.Periods);
        return error == null ? BreakSchedule.CurrentStart(periods, now) : null;
    }

    /// <summary>页面代发的消息推送回来时和真人回复一样；正文与回复内容一致的视为自己发的。</summary>
    public static bool IsOwnReply(BreakReplySettings s, ChatMessageEvent m)
    {
        if (m.Sender != SenderKind.HumanAgent) return false;
        var text = s.Text.Trim();
        var preview = m.Preview.Trim();
        if (text == "" || preview == "") return false;
        return preview == text || (preview.Length >= 50 && text.StartsWith(preview, StringComparison.Ordinal));
    }

    /// <summary>自己发的自动回复改为 Automatic：不清除买家的等待状态。</summary>
    public static ChatMessageEvent Reclassify(BreakReplySettings s, ChatMessageEvent m) =>
        IsOwnReply(s, m) ? m with { Sender = SenderKind.Automatic } : m;
}
