using FeigeCore.Store;

namespace FeigeCore.Phrases;

/// <summary>快捷短语：所有店铺共用一套，按使用次数和顺序排列。</summary>
public sealed class PhraseService(PhraseRepository repo)
{
    public const string DefaultGroup = "默认";

    public IReadOnlyList<PhraseRow> Search(string query, string? group)
    {
        var q = query.Trim();
        return repo.All()
            .Where(p => (group == null || p.Group == group) && (q == "" || p.Text.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(p => p.UseCount).ThenBy(p => p.Sort).ThenBy(p => p.Id)
            .ToList();
    }

    public IReadOnlyList<string> Groups() =>
        repo.All().Select(p => p.Group).Distinct().Order(StringComparer.Ordinal).ToList();

    public PhraseRow Add(string group, string text) =>
        repo.Add(string.IsNullOrWhiteSpace(group) ? DefaultGroup : group.Trim(), text.Trim());

    public void Update(PhraseRow p) => repo.Update(p with { Text = p.Text.Trim() });
    public void Delete(long id) => repo.Delete(id);
    public void RecordUse(long id) => repo.IncrementUse(id);

    /// <summary>
    /// 每行一条：「内容」、「分组&lt;TAB&gt;内容」或 CSV「分组,内容」（内容里可再有逗号）。
    /// 空行跳过；同组同内容已存在的跳过。返回新增条数。
    /// </summary>
    public int Import(string fileText)
    {
        var existing = repo.All().Select(p => (p.Group, p.Text)).ToHashSet();
        var added = 0;
        foreach (var raw in fileText.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '﻿');
            if (line == "") continue;
            string group = DefaultGroup, text = line;
            var sep = line.IndexOf('\t') is var t and >= 0 ? t : line.IndexOf(',');
            if (sep > 0 && sep < line.Length - 1)
            {
                group = line[..sep].Trim();
                text = line[(sep + 1)..].Trim();
            }
            if (text == "" || !existing.Add((group, text))) continue;
            repo.Add(group, text);
            added++;
        }
        return added;
    }
}
