using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FeigeCore.Store;

/// <summary>数据库无法使用（被占用、磁盘满、无法读写），消息是给用户看的中文原因。</summary>
public sealed class WorkbenchDbException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 工作台本地数据库（SQLite，WAL）。只存业务状态，凭证仍在账号库。
/// 打开时文件损坏：改名为 *.corrupt-时间 备份后重建，并写日志。
/// </summary>
public sealed class WorkbenchDb : IDisposable
{
    private const int CurrentVersion = 1;
    public SqliteConnection Connection { get; }
    public int SchemaVersion { get; private set; }
    /// <summary>本次打开时发现文件损坏，已备份并重建（界面应提示用户一次）。</summary>
    public bool RecoveredFromCorruption { get; private set; }
    internal readonly object Gate = new();
    private readonly Action<string> log;

    private WorkbenchDb(SqliteConnection connection, Action<string> log)
    {
        Connection = connection;
        this.log = log;
    }

    /// <summary>
    /// 打开数据库。只有真正损坏（SQLITE_CORRUPT 11、SQLITE_NOTADB 26、完整性检查不通过）才改名备份并重建；
    /// 被占用、磁盘满等其他错误不动文件，抛 <see cref="WorkbenchDbException"/> 说明原因。
    /// </summary>
    public static WorkbenchDb Open(string path, Action<string> log)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            return OpenChecked(path, log);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            SqliteConnection.ClearAllPools();
            var backup = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            try
            {
                File.Move(path, backup);
                foreach (var side in new[] { "-wal", "-shm" })
                    if (File.Exists(path + side)) File.Move(path + side, backup + side);
            }
            catch (IOException io)
            {
                throw new WorkbenchDbException("数据库文件损坏，且被其他程序占用无法备份，请关闭占用它的程序后重启工作台", io);
            }
            log($"数据库文件损坏（{ex.SqliteErrorCode}），已备份为 {Path.GetFileName(backup)} 并重建");
            try
            {
                var db = OpenChecked(path, log);
                db.RecoveredFromCorruption = true;
                return db;
            }
            catch (SqliteException again) { throw Explain(again); }
        }
        catch (SqliteException ex) { throw Explain(ex); }
    }

    private static WorkbenchDbException Explain(SqliteException ex) => new(ex.SqliteErrorCode switch
    {
        5 or 6 => "数据库文件被其他程序占用（可能工作台还没完全退出，或被杀毒软件、数据库工具打开），请稍后重启工作台",
        13 => "磁盘空间已满，请清理磁盘后重启工作台",
        14 => "无法打开数据库文件，请检查数据目录的读写权限",
        10 => "读写数据库文件失败，请检查磁盘",
        _ => $"数据库无法使用（错误 {ex.SqliteErrorCode}）",
    }, ex);

    private static WorkbenchDb OpenChecked(string path, Action<string> log)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString());
        try
        {
            conn.Open();
            var db = new WorkbenchDb(conn, log);
            var check = db.Scalar("PRAGMA quick_check")?.ToString();
            if (check != "ok") throw new SqliteException("quick_check: " + check, 11);
            db.Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
            db.Migrate();
            return db;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private void Migrate()
    {
        SchemaVersion = Convert.ToInt32(Scalar("PRAGMA user_version"));
        if (SchemaVersion >= CurrentVersion) return;
        using var tx = Connection.BeginTransaction();
        Exec("""
            CREATE TABLE IF NOT EXISTS shops(
              shop_id TEXT PRIMARY KEY, shop_name TEXT NOT NULL, account_key TEXT NOT NULL, agent TEXT NOT NULL DEFAULT '',
              group_id INTEGER NULL, note TEXT NOT NULL DEFAULT '', sort INTEGER NOT NULL DEFAULT 0, hidden INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS groups(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, sort INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS conversations(
              shop_id TEXT NOT NULL, conv_id TEXT NOT NULL, buyer_nick TEXT NOT NULL, last_text TEXT NOT NULL, last_at TEXT NOT NULL,
              waiting_since TEXT NULL, unreplied INTEGER NOT NULL, ticket TEXT NOT NULL DEFAULT '', flag TEXT NOT NULL DEFAULT '',
              PRIMARY KEY(shop_id, conv_id));
            CREATE INDEX IF NOT EXISTS ix_conv_waiting ON conversations(waiting_since) WHERE waiting_since IS NOT NULL;
            CREATE TABLE IF NOT EXISTS messages(
              id INTEGER PRIMARY KEY AUTOINCREMENT, shop_id TEXT NOT NULL, conv_id TEXT NOT NULL, msg_id TEXT NOT NULL,
              who TEXT NOT NULL, text TEXT NOT NULL, at TEXT NOT NULL, UNIQUE(shop_id, conv_id, msg_id));
            CREATE INDEX IF NOT EXISTS ix_msg_conv ON messages(shop_id, conv_id, at);
            CREATE TABLE IF NOT EXISTS phrases(id INTEGER PRIMARY KEY AUTOINCREMENT, group_name TEXT NOT NULL, text TEXT NOT NULL,
              sort INTEGER NOT NULL DEFAULT 0, use_count INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            PRAGMA user_version = 1;
            """, tx);
        tx.Commit();
        SchemaVersion = CurrentVersion;
    }

    /// <summary>把原型版 conversations.json 导入为历史会话（不恢复等待状态）。只执行一次，返回导入条数。</summary>
    public int ImportLegacyConversations(string jsonPath)
    {
        if (!File.Exists(jsonPath) || Scalar("SELECT value FROM meta WHERE key='legacy_conv_imported'") != null) return 0;
        var count = 0;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(jsonPath)); }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            log($"旧版消息列表无法读取，已跳过：{ex.Message}");
            Exec("INSERT OR REPLACE INTO meta(key, value) VALUES('legacy_conv_imported', $v)", null, ("$v", "skipped"));
            return 0;
        }
        using var _ = doc;
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            log("旧版消息列表格式不对，已跳过");
            Exec("INSERT OR REPLACE INTO meta(key, value) VALUES('legacy_conv_imported', $v)", null, ("$v", "skipped"));
            return 0;
        }
        lock (Gate)
        {
            using var tx = Connection.BeginTransaction();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                try
                {
                Exec("""
                    INSERT OR IGNORE INTO conversations(shop_id, conv_id, buyer_nick, last_text, last_at, waiting_since, unreplied)
                    VALUES($s, $c, $n, $t, $a, NULL, 0)
                    """, tx,
                    ("$s", e.GetProperty("ShopId").GetString()!), ("$c", e.GetProperty("Conversation").GetString()!),
                    ("$n", e.GetProperty("Nickname").GetString() ?? ""), ("$t", e.GetProperty("LastText").GetString() ?? ""),
                    ("$a", Iso(DateTimeOffset.Parse(e.GetProperty("LastAt").GetString()!, CultureInfo.InvariantCulture))));
                count++;
                }
                catch (Exception ex) when (ex is KeyNotFoundException or FormatException or InvalidOperationException or ArgumentNullException)
                {
                    // 单条记录不完整就跳过
                }
            }
            Exec("INSERT OR REPLACE INTO meta(key, value) VALUES('legacy_conv_imported', $v)", tx, ("$v", Iso(DateTimeOffset.Now)));
            tx.Commit();
        }
        return count;
    }

    internal static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    internal static DateTimeOffset FromIso(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    internal SqliteCommand Command(string sql, SqliteTransaction? tx, params (string Name, object? Value)[] args)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    internal int Exec(string sql, SqliteTransaction? tx = null, params (string, object?)[] args)
    {
        using var cmd = Command(sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    internal object? Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, null, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public void RunInTransaction(Action<SqliteTransaction> work)
    {
        lock (Gate)
        {
            using var tx = Connection.BeginTransaction();
            work(tx);
            tx.Commit();
        }
    }

    public void Dispose() => Connection.Dispose();
}
