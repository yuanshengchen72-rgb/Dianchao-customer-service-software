// 飞鸽多店轻量监听原型。
//   login  用一个已登录的子账号批量登录名下店铺，Cookie 加密存进本机账号库（不存密码）。
//   list   列出账号库里的店铺。
//   listen 为账号库里的店铺各保持一条长连接，打印买家新消息；店铺掉登录时用子账号自动重登。
// 监听不发送已读、不回复、不修改任何设置。
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using FeigeCore.Protocol;
using FeigeCore.Sessions;
using FeigeCore.Login;
using FeigeCore.Vault;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var command = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : "help";
var opts = ParseArgs(args.Skip(command == "help" ? 0 : 1).ToArray());
var commonPath = opts.GetValueOrDefault("common") ?? FindCommon();
var common = JsonSerializer.Deserialize<CommonConfig>(File.ReadAllText(commonPath),
    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var vault = new ShopVault(opts.GetValueOrDefault("vault"));
var logLock = new object();
void Log(string text) { lock (logLock) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}"); }
var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

return command switch
{
    "login" => await LoginAsync(),
    "list" => List(),
    "listen" => await ListenAsync(),
    _ => Help(),
};

int Help()
{
    Console.WriteLine("""
        用法：
          FeigeListener login  --account <profile:名称 | cookies.json> [--label 备注] [--shops all|店铺ID,...] [--concurrency 20]
          FeigeListener list
          FeigeListener listen [--shops all|店铺ID,...] [--set-online yes] [--log messages.jsonl]
        通用：[--common common.json] [--vault 账号库目录]
        """);
    return 2;
}

CookieContainer LoadAccountSource(string spec)
{
    if (spec.StartsWith("profile:"))
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DouDianFeigePilot", "Browser", "EBWebView");
        var jar = new CookieVault(root).TryLoad(spec["profile:".Length..], out var n);
        if (jar == null) throw new InvalidOperationException("该 WebView2 profile 正被浏览器占用，请先关闭登录窗口，或改用导出的 cookies.json");
        Log($"从 WebView2 profile 读取 {n} 个 Cookie");
        return jar;
    }
    var exported = CookieVault.LoadExported(spec, out var count);
    Log($"从导出文件读取 {count} 个 Cookie");
    return exported;
}

async Task<int> LoginAsync()
{
    if (!opts.TryGetValue("account", out var spec)) return Help();
    var account = LoadAccountSource(spec);
    var wanted = opts.GetValueOrDefault("shops") ?? "all";
    var r = await BatchLogin.RunAsync(vault, account, common.UserAgent, opts.GetValueOrDefault("label") ?? "",
        s => wanted == "all" || wanted.Split(',').Contains(s.ShopId),
        int.Parse(opts.GetValueOrDefault("concurrency") ?? "20"), Log, stop.Token);
    Log($"完成：{r.Succeeded}/{r.Attempted} 家登录成功，用时 {r.Elapsed.TotalSeconds:N1} 秒。账号库：{vault.Root}");
    return r.Succeeded == r.Attempted ? 0 : 1;
}

int List()
{
    var ix = vault.Load();
    foreach (var a in ix.Accounts)
    {
        var shops = ix.Shops.Where(s => s.AccountKey == a.Key).OrderBy(s => s.ShopName).ToList();
        Console.WriteLine($"子账号 {a.Key} {a.Label} — {a.Status}，{shops.Count} 家");
        foreach (var s in shops)
            Console.WriteLine($"  {s.ShopId,-12} {s.ShopName}  客服 {s.Agent}  {s.Status} {s.LoggedInAt:MM-dd HH:mm} {s.Error}");
    }
    return 0;
}

async Task<int> ListenAsync()
{
    var ix = vault.Load();
    var wanted = opts.GetValueOrDefault("shops");
    if (wanted == null)
    {
        Console.WriteLine("请用 --shops all 或 --shops 店铺ID,... 指定要上线的店铺（上线后平台会给这些店的该客服分配新会话）。");
        return 2;
    }
    var shops = ix.Shops.Where(s => s.Status == "已登录" && (wanted == "all" || wanted.Split(',').Contains(s.ShopId))).ToList();
    if (shops.Count == 0) { Log("账号库里没有符合条件的已登录店铺"); return 1; }

    var logPath = opts.GetValueOrDefault("log") ?? Path.Combine(AppContext.BaseDirectory, "messages.jsonl");
    var setOnline = opts.GetValueOrDefault("set-online") == "yes";
    var fileLock = new object();
    var relogin = new AccountRelogin(vault, common.UserAgent, Log);
    var listeners = new List<ShopListener>();
    foreach (var s in shops)
    {
        var jar = vault.LoadShop(s.ShopId);
        if (jar == null) { Log($"[{s.ShopName}] 账号库缺少登录资料，跳过"); continue; }
        var rec = s;
        listeners.Add(new ShopListener(s.ShopId, jar, () => relogin.ReloginAsync(rec, stop.Token), common, Log,
            m =>
            {
                Console.Beep(1200, 250);
                Log($"【新咨询】{m.ShopName}（{m.ShopId}）· 会话 {m.Conversation} · {m.Nickname}：{m.Content}" +
                    $"（发送 {m.SentAt:HH:mm:ss.fff}，延迟 {(m.ReceivedAt - m.SentAt).TotalSeconds:N1} 秒）");
            },
            (_, raw) => { lock (fileLock) File.AppendAllText(logPath, raw.GetRawText() + "\n"); })
            { SetOnline = setOnline });
    }
    Log($"开始监听 {listeners.Count} 家店铺");
    var tasks = listeners.Select(l => Task.Run(() => l.RunAsync(stop.Token))).ToList();
    _ = Task.Run(async () =>
    {
        var proc = Process.GetCurrentProcess();
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), stop.Token); } catch (OperationCanceledException) { break; }
            proc.Refresh();
            Log($"状态：在线 {listeners.Count(l => l.Connected)}/{listeners.Count} 家，私有提交 {proc.PrivateMemorySize64 / 1048576.0:N1} MiB，" +
                $"工作集 {proc.WorkingSet64 / 1048576.0:N1} MiB，线程 {proc.Threads.Count}，累计重连 {listeners.Sum(l => l.Reconnects)} 次");
            foreach (var l in listeners.Where(l => !l.Connected && l.LastError != ""))
                Log($"  离线：{(l.ShopName == "" ? l.Profile : l.ShopName)} — {l.LastError}");
        }
    });
    await Task.WhenAll(tasks);
    return 0;
}

static string FindCommon()
{
    foreach (var dir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        if (File.Exists(Path.Combine(dir, "common.json"))) return Path.Combine(dir, "common.json");
    throw new FileNotFoundException("找不到 common.json，请用 --common 指定");
}

static Dictionary<string, string> ParseArgs(string[] a)
{
    var d = new Dictionary<string, string>();
    for (var i = 0; i + 1 < a.Length; i += 2)
        if (a[i].StartsWith("--")) d[a[i][2..]] = a[i + 1];
    return d;
}
