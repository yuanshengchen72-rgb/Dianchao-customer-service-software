using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

var appKey = Environment.GetEnvironmentVariable("DOUDIAN_APP_KEY");
var appSecret = Environment.GetEnvironmentVariable("DOUDIAN_APP_SECRET");
if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(appSecret))
    throw new InvalidOperationException("请在接收进程的环境中配置 DOUDIAN_APP_KEY 和 DOUDIAN_APP_SECRET。");

var databasePath = Path.GetFullPath(Environment.GetEnvironmentVariable("DOUDIAN_INBOX_PATH") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DouDianFeigePilot", "inbox.sqlite"));
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
using var inbox = new PushInbox(databasePath);
var keyBytes = Encoding.UTF8.GetBytes(appKey);
var secretBytes = Encoding.UTF8.GetBytes(appSecret);
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
    server.Listen(IPAddress.Loopback, builder.Configuration.GetValue("PushPort", 7326));
});
var app = builder.Build();
app.MapPost("/doudian/push", async (HttpRequest request, CancellationToken cancellation) =>
{
    if (request.Headers["app-id"].ToString() != appKey) return Results.Unauthorized();
    var signature = request.Headers["event-sign"].ToString();
    if (signature.Length != 64 || !signature.All(Uri.IsHexDigit)) return Results.Unauthorized();

    using var body = new MemoryStream();
    await request.Body.CopyToAsync(body, cancellation);
    using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secretBytes);
    hmac.AppendData(keyBytes);
    hmac.AppendData(body.GetBuffer(), 0, checked((int)body.Length));
    hmac.AppendData(secretBytes);
    if (!CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), Convert.FromHexString(signature)))
        return Results.Unauthorized();

    try
    {
        body.Position = 0;
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellation);
        var events = PushEvent.ReadBatch(document.RootElement);
        if (events == null) return Results.BadRequest();
        await inbox.SaveAsync(appKey, events, cancellation);
        return Results.Ok(new { code = 0, msg = "success" });
    }
    catch (JsonException)
    {
        return Results.BadRequest();
    }
});
app.Run();

internal sealed record PushEvent(string Id, string Tag, string? Shop, string Data)
{
    internal static List<PushEvent>? ReadBatch(JsonElement batch)
    {
        if (batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() is < 1 or > 50) return null;
        var result = new List<PushEvent>(batch.GetArrayLength());
        foreach (var item in batch.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("msg_id", out var id) || id.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(id.GetString()) ||
                !item.TryGetProperty("tag", out var tag) || tag.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                string.IsNullOrWhiteSpace(tag.ToString()) || !item.TryGetProperty("data", out var data)) return null;
            if (tag.ToString() == "0" && id.GetString() == "0") continue;
            result.Add(new PushEvent(id.GetString()!, tag.ToString(), ExtractShop(data), data.GetRawText()));
        }
        return result;
    }

    private static string? ExtractShop(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String)
        {
            var text = data.GetString()!;
            if (!text.TrimStart().StartsWith('{')) return null;
            try
            {
                using var nested = JsonDocument.Parse(text);
                return ReadShopId(nested.RootElement);
            }
            catch (JsonException) { return null; }
        }
        return ReadShopId(data);
    }

    private static string? ReadShopId(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("shop_id", out var shop) &&
        shop.ValueKind is JsonValueKind.String or JsonValueKind.Number ? shop.ToString() : null;
}

internal sealed class PushInbox : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SemaphoreSlim writer = new(1);

    internal PushInbox(string path)
    {
        connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();
        using var setup = connection.CreateCommand();
        setup.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS inbox (
                sequence INTEGER PRIMARY KEY, app_key TEXT NOT NULL, msg_id TEXT NOT NULL,
                tag TEXT NOT NULL, shop_id TEXT, data TEXT NOT NULL,
                received_at INTEGER NOT NULL DEFAULT (unixepoch()), UNIQUE(app_key, msg_id)
            );
            CREATE INDEX IF NOT EXISTS inbox_shop ON inbox(app_key, shop_id, sequence);
            """;
        setup.ExecuteNonQuery();
    }

    internal async Task SaveAsync(string appKey, List<PushEvent> events, CancellationToken cancellation)
    {
        if (events.Count == 0) return;
        await writer.WaitAsync(cancellation);
        try
        {
            using var transaction = connection.BeginTransaction();
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO inbox(app_key, msg_id, tag, shop_id, data) VALUES($app,$id,$tag,$shop,$data)
                ON CONFLICT(app_key, msg_id) DO NOTHING;
                """;
            insert.Parameters.AddWithValue("$app", appKey);
            var id = insert.Parameters.Add("$id", SqliteType.Text);
            var tag = insert.Parameters.Add("$tag", SqliteType.Text);
            var shop = insert.Parameters.Add("$shop", SqliteType.Text);
            var data = insert.Parameters.Add("$data", SqliteType.Text);
            foreach (var item in events)
            {
                id.Value = item.Id;
                tag.Value = item.Tag;
                shop.Value = (object?)item.Shop ?? DBNull.Value;
                data.Value = item.Data;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally { writer.Release(); }
    }

    public void Dispose() { connection.Dispose(); writer.Dispose(); }
}
