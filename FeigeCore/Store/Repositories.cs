using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FeigeCore.Store;

public sealed record ShopRow(string ShopId, string ShopName, string AccountKey, string Agent, long? GroupId, string Note, int Sort, bool Hidden);

/// <summary>Flag：""、"restart"（重启前未处理）、"maybe-missed"（掉线期间可能有遗漏）。</summary>
public sealed record ConversationRow(string ShopId, string ConvId, string BuyerNick, string LastText, DateTimeOffset LastAt,
    DateTimeOffset? WaitingSince, int Unreplied, string Ticket, string Flag);

public sealed record MessageRow(string MsgId, string Who, string Text, DateTimeOffset At);

public sealed record PhraseRow(long Id, string Group, string Text, int Sort, int UseCount);

public sealed record GroupRow(long Id, string Name, int Sort);

public sealed class ShopRepository(WorkbenchDb db)
{
    /// <summary>把账号库里已登录的店铺同步进来：新店插入；已有店只更新店名和客服名，不改绑定账号、分组、备注。</summary>
    public void SyncFromVault(VaultIndex index)
    {
        lock (db.Gate)
        {
            using var tx = db.Connection.BeginTransaction();
            foreach (var s in index.Shops.Where(s => s.Status == "已登录"))
            {
                db.Exec("""
                    INSERT INTO shops(shop_id, shop_name, account_key, agent) VALUES($id, $name, $acc, $agent)
                    ON CONFLICT(shop_id) DO UPDATE SET shop_name = excluded.shop_name, agent = excluded.agent
                    """, tx, ("$id", s.ShopId), ("$name", s.ShopName), ("$acc", s.AccountKey), ("$agent", s.Agent));
            }
            tx.Commit();
        }
    }

    public IReadOnlyList<ShopRow> All()
    {
        lock (db.Gate)
        {
            using var cmd = db.Command("SELECT shop_id, shop_name, account_key, agent, group_id, note, sort, hidden FROM shops ORDER BY sort, shop_name", null);
            using var r = cmd.ExecuteReader();
            var list = new List<ShopRow>();
            while (r.Read())
                list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4),
                    r.GetString(5), r.GetInt32(6), r.GetInt32(7) != 0));
            return list;
        }
    }

    public void Delete(string shopId) { lock (db.Gate) db.Exec("DELETE FROM shops WHERE shop_id=$id", null, ("$id", shopId)); }
    public void SetGroup(string shopId, long? groupId) { lock (db.Gate) db.Exec("UPDATE shops SET group_id=$g WHERE shop_id=$id", null, ("$g", groupId), ("$id", shopId)); }
    public void SetNote(string shopId, string note) { lock (db.Gate) db.Exec("UPDATE shops SET note=$n WHERE shop_id=$id", null, ("$n", note), ("$id", shopId)); }
    public void SetAccount(string shopId, string accountKey) { lock (db.Gate) db.Exec("UPDATE shops SET account_key=$a WHERE shop_id=$id", null, ("$a", accountKey), ("$id", shopId)); }

    /// <summary>按需更新已有店铺的最新店铺名与客服昵称（保留分组、备注与排序；仅返回实际发生变更的 ShopId 列表）。</summary>
    public IReadOnlyList<string> UpdateIdentities(IEnumerable<(string ShopId, string? ShopName, string? Agent)> updates)
    {
        var list = updates.Where(u => !string.IsNullOrWhiteSpace(u.ShopId)).ToList();
        if (list.Count == 0) return [];

        var changed = new List<string>();
        lock (db.Gate)
        {
            var current = new Dictionary<string, (string Name, string Agent)>(StringComparer.Ordinal);
            using (var cmd = db.Command("SELECT shop_id, shop_name, agent FROM shops", null))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                    current[r.GetString(0)] = (r.GetString(1), r.GetString(2));
            }

            List<(string Id, string Name, string Agent)>? pending = null;
            foreach (var (id, rawName, rawAgent) in list)
            {
                if (!current.TryGetValue(id, out var cur)) continue;
                var nextName = !string.IsNullOrWhiteSpace(rawName) && rawName.Trim() != id ? rawName.Trim() : cur.Name;
                var nextAgent = !string.IsNullOrWhiteSpace(rawAgent) ? rawAgent.Trim() : cur.Agent;
                if (nextName == cur.Name && nextAgent == cur.Agent) continue;

                current[id] = (nextName, nextAgent);
                pending ??= [];
                pending.Add((id, nextName, nextAgent));
                changed.Add(id);
            }

            if (pending is { Count: > 0 })
            {
                using var tx = db.Connection.BeginTransaction();
                foreach (var p in pending)
                    db.Exec("UPDATE shops SET shop_name=$name, agent=$agent WHERE shop_id=$id", tx,
                        ("$name", p.Name), ("$agent", p.Agent), ("$id", p.Id));
                tx.Commit();
            }
        }
        return changed.Distinct(StringComparer.Ordinal).ToList();
    }
}

public sealed class GroupRepository(WorkbenchDb db)
{
    public long Add(string name)
    {
        lock (db.Gate)
        {
            db.Exec("INSERT INTO groups(name, sort) VALUES($n, (SELECT IFNULL(MAX(sort),0)+1 FROM groups))", null, ("$n", name));
            return (long)db.Scalar("SELECT last_insert_rowid()")!;
        }
    }

    public void Rename(long id, string name) { lock (db.Gate) db.Exec("UPDATE groups SET name=$n WHERE id=$id", null, ("$n", name), ("$id", id)); }

    /// <summary>删除分组，组内店铺变为未分组。</summary>
    public void Delete(long id)
    {
        lock (db.Gate)
        {
            using var tx = db.Connection.BeginTransaction();
            db.Exec("UPDATE shops SET group_id=NULL WHERE group_id=$id", tx, ("$id", id));
            db.Exec("DELETE FROM groups WHERE id=$id", tx, ("$id", id));
            tx.Commit();
        }
    }

    public IReadOnlyList<GroupRow> All()
    {
        lock (db.Gate)
        {
            using var cmd = db.Command("SELECT id, name, sort FROM groups ORDER BY sort, id", null);
            using var r = cmd.ExecuteReader();
            var list = new List<GroupRow>();
            while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt32(2)));
            return list;
        }
    }
}

public sealed class ConversationRepository(WorkbenchDb db)
{
    internal WorkbenchDb Db => db;
    private const string Columns = "shop_id, conv_id, buyer_nick, last_text, last_at, waiting_since, unreplied, ticket, flag";

    public void Upsert(ConversationRow c, SqliteTransaction? tx = null)
    {
        lock (db.Gate)
            db.Exec($"""
                INSERT INTO conversations({Columns}) VALUES($s, $c, $n, $t, $a, $w, $u, $k, $f)
                ON CONFLICT(shop_id, conv_id) DO UPDATE SET buyer_nick=excluded.buyer_nick, last_text=excluded.last_text,
                  last_at=excluded.last_at, waiting_since=excluded.waiting_since, unreplied=excluded.unreplied,
                  ticket=excluded.ticket, flag=excluded.flag
                """, tx, ("$s", c.ShopId), ("$c", c.ConvId), ("$n", c.BuyerNick), ("$t", c.LastText), ("$a", WorkbenchDb.Iso(c.LastAt)),
                ("$w", c.WaitingSince is { } w ? WorkbenchDb.Iso(w) : null), ("$u", c.Unreplied), ("$k", c.Ticket), ("$f", c.Flag));
    }

    /// <summary>删除一家店的会话和消息记录（退出店铺时）。</summary>
    public void DeleteShop(string shopId)
    {
        lock (db.Gate)
        {
            db.Exec("DELETE FROM conversations WHERE shop_id=$s", null, ("$s", shopId));
            db.Exec("DELETE FROM messages WHERE shop_id=$s", null, ("$s", shopId));
        }
    }

    public ConversationRow? Get(string shopId, string convId) =>
        Query($"SELECT {Columns} FROM conversations WHERE shop_id=$s AND conv_id=$c", ("$s", shopId), ("$c", convId)).FirstOrDefault();

    /// <summary>所有等待中的会话（启动时恢复用）。</summary>
    public IReadOnlyList<ConversationRow> Waiting() =>
        Query($"SELECT {Columns} FROM conversations WHERE waiting_since IS NOT NULL ORDER BY waiting_since");

    private List<ConversationRow> Query(string sql, params (string, object?)[] args)
    {
        lock (db.Gate)
        {
            using var cmd = db.Command(sql, null, args);
            using var r = cmd.ExecuteReader();
            var list = new List<ConversationRow>();
            while (r.Read())
                list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), WorkbenchDb.FromIso(r.GetString(4)),
                    r.IsDBNull(5) ? null : WorkbenchDb.FromIso(r.GetString(5)), r.GetInt32(6), r.GetString(7), r.GetString(8)));
            return list;
        }
    }
}

public sealed class MessageRepository(WorkbenchDb db)
{
    /// <summary>记一条消息；同 msgId 只记一次；每会话只保留最近 keep 条。</summary>
    public void Add(string shopId, string convId, string msgId, string who, string text, DateTimeOffset at, int keep = 50, SqliteTransaction? tx = null)
    {
        lock (db.Gate)
        {
            db.Exec("INSERT OR IGNORE INTO messages(shop_id, conv_id, msg_id, who, text, at) VALUES($s,$c,$m,$w,$t,$a)", tx,
                ("$s", shopId), ("$c", convId), ("$m", msgId), ("$w", who), ("$t", text), ("$a", WorkbenchDb.Iso(at)));
            db.Exec("""
                DELETE FROM messages WHERE shop_id=$s AND conv_id=$c AND id NOT IN
                  (SELECT id FROM messages WHERE shop_id=$s AND conv_id=$c ORDER BY at DESC, id DESC LIMIT $k)
                """, tx, ("$s", shopId), ("$c", convId), ("$k", keep));
        }
    }

    public IReadOnlyList<MessageRow> Recent(string shopId, string convId)
    {
        lock (db.Gate)
        {
            using var cmd = db.Command("SELECT msg_id, who, text, at FROM messages WHERE shop_id=$s AND conv_id=$c ORDER BY at, id", null,
                ("$s", shopId), ("$c", convId));
            using var r = cmd.ExecuteReader();
            var list = new List<MessageRow>();
            while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), WorkbenchDb.FromIso(r.GetString(3))));
            return list;
        }
    }
}

public sealed class PhraseRepository(WorkbenchDb db)
{
    public IReadOnlyList<PhraseRow> All()
    {
        lock (db.Gate)
        {
            using var cmd = db.Command("SELECT id, group_name, text, sort, use_count FROM phrases ORDER BY sort, id", null);
            using var r = cmd.ExecuteReader();
            var list = new List<PhraseRow>();
            while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4)));
            return list;
        }
    }

    public PhraseRow Add(string group, string text)
    {
        lock (db.Gate)
        {
            db.Exec("INSERT INTO phrases(group_name, text, sort) VALUES($g, $t, (SELECT IFNULL(MAX(sort),0)+1 FROM phrases))", null, ("$g", group), ("$t", text));
            var id = (long)db.Scalar("SELECT last_insert_rowid()")!;
            return All().Single(p => p.Id == id);
        }
    }

    public void Update(PhraseRow p) { lock (db.Gate) db.Exec("UPDATE phrases SET group_name=$g, text=$t, sort=$s WHERE id=$id", null, ("$g", p.Group), ("$t", p.Text), ("$s", p.Sort), ("$id", p.Id)); }
    public void Delete(long id) { lock (db.Gate) db.Exec("DELETE FROM phrases WHERE id=$id", null, ("$id", id)); }
    public void IncrementUse(long id) { lock (db.Gate) db.Exec("UPDATE phrases SET use_count=use_count+1 WHERE id=$id", null, ("$id", id)); }
}

public sealed class SettingsRepository(WorkbenchDb db)
{
    public T Get<T>(string key, T fallback)
    {
        string? raw;
        lock (db.Gate) raw = db.Scalar("SELECT value FROM settings WHERE key=$k", ("$k", key)) as string;
        if (raw == null) return fallback;
        try { return JsonSerializer.Deserialize<T>(raw) ?? fallback; }
        catch (JsonException) { return fallback; }
    }

    public void Set<T>(string key, T value)
    {
        lock (db.Gate)
            db.Exec("INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", null,
                ("$k", key), ("$v", JsonSerializer.Serialize(value)));
    }
}
