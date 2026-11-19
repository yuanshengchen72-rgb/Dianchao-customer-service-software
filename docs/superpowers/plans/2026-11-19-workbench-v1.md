# 飞鸽多店工作台 v1 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把现有原型工作台改造成可安装、可自动更新、可扩到 300 店的日常客服软件（布局 C、回复完才移出、快捷短语、后台入口）。

**Architecture:** 新建无界面类库 `FeigeCore`（协议、登录、账号库、推送解析、会话管理、收件箱状态机、SQLite 存储），WPF 工作台只做界面与官方页面池。每店长连接把事件写入一个有界 Channel，单消费者更新状态与数据库，界面每 200 ms 批量刷新。

**Tech Stack:** .NET 10、WPF、WebView2 1.0.4258.31、Microsoft.Data.Sqlite 11、CommunityToolkit.Mvvm、xUnit、Inno Setup 6、腾讯云 COS。

**Spec:** `docs/superpowers/specs/2026-11-19-workbench-ui-design.md`（实现前通读；协议细节见 `飞鸽协议抓包分析.md`）

## Global Constraints

- 目标：Windows 10/11 x64，.NET 10 自包含发布；按当前用户安装，不需要管理员。
- 数据目录固定 `%LOCALAPPDATA%\DouDianFeigePilot`：`vault\`（凭证，DPAPI CurrentUser，熵 `DouDianFeigePilot.vault.v1`，格式不变）、`workbench.db`、`workbench.log`、`Workbench\`（WebView2 用户数据）。现有 16 家已登录店铺必须无需重登继续可用。
- 不保存/不填写密码；不代替客服发送任何消息；不修改其他客服账号状态。
- 判别不确定时保持“等待中”。
- 买家消息任何内容类型都计入等待；非文字预览文字：`[图片]` `[视频]` `[表情]` `[商品卡片]` `[订单卡片]` `[语音]`，未知 `[消息]`。
- 页面上限默认 8，可选 4/8/12/16/20/30；预热 profile `warmup`；店铺 profile `shop-<店铺ID>`。
- 掉线补拉不做；断开 > 30 秒重连后标「掉线期间可能有遗漏，请打开核对」；重启恢复的等待标「重启前未处理，请核对」。
- 性能：300 店后台监听私有内存 ≤ 0.6 GB；单次界面刷新 < 50 ms；点已加载店铺到点开会话 < 0.5 s；未加载（已预热）< 3 s；启动 30 s 内全部店铺完成连接。
- 更新：COS 目录 `feige-workbench/`，`version.json` 字段 `version,fileName,downloadUrl,sha256,length,releaseNotes,required,publishedAt`；仅 HTTPS 且主机在白名单；校验长度与 SHA-256；启动时及每 6 小时检查。版本从 1.0.0 起。
- 安装版不得开启 `--remote-debugging-port`（仅环境变量 `FEIGE_DEV_DEBUG_PORT` 存在时开启）。
- 界面文字为简体中文；日志不得写入 Cookie、token、ticket、pigeon_sign。

## Review Focus

1. **重复或乱序推送**（重连后服务端重推、客服回复先于买家消息到达）→ 按 `serverMessageId` 去重，按消息时间计算等待；测试在 Task 5。
2. **消息洪峰**（1 分钟 300 店各来消息、界面正忙）→ 一条不丢、不阻塞长连接；测试在 Task 6。
3. **特殊昵称**（含引号、反斜杠、emoji、与另一买家同名）→ 页面脚本参数安全转义；同名时以输入框提示核对，核对失败提示并复制昵称；测试在 Task 8。
4. **数据库损坏或被占用**（第二个实例、磁盘满、文件损坏）→ 不崩溃：损坏文件改名备份后重建，提示用户；测试在 Task 4。
5. **更新包异常**（下载中断、长度/哈希不符、version.json 格式错、主机不在白名单）→ 不安装、不影响使用、记日志；测试在 Task 12。

---

## 文件结构

```
抖店客服/
  FeigeSuite.sln
  .gitignore                         # bin/ obj/ .superpowers/ 发布/ *.user
  FeigeCore/                         # 无界面核心库（net10.0）
    Protocol/Pb.cs                   # ← FeigeListener/Pb.cs
    Protocol/PushParser.cs           # 新：推送 → FeigeEvent
    Protocol/FeigeEvents.cs          # 新：事件类型
    Sessions/ShopListener.cs         # ← 改为产出原始帧回调
    Sessions/SessionManager.cs       # 新：每店监听生命周期、事件写入 Channel
    Login/ShopLoginClient.cs, BatchLogin.cs, AccountRelogin.cs
    Vault/ShopVault.cs, CookieVault.cs
    Store/WorkbenchDb.cs             # 新：SQLite 架构与迁移
    Store/*Repository.cs             # 新：Shops/Groups/Conversations/Messages/Phrases/Settings
    Inbox/InboxService.cs            # 新：会话状态机与店铺汇总
    Inbox/EventPump.cs               # 新：单消费者、批量提交、界面通知
    Phrases/PhraseService.cs         # 新
    Updates/UpdateService.cs         # 新
  FeigeCore.Tests/                   # xUnit
    Fixtures/*.b64                   # 抓包得到的脱敏推送帧
  FeigeListener/                     # 命令行，引用 FeigeCore
  FeigeWorkbench/                    # WPF，引用 FeigeCore
    Pages/PagePool.cs, PagePolicy.cs, PageActions.cs, CookieInjector.cs
    ViewModels/MainViewModel.cs, ShopRowViewModel.cs, PhrasePanelViewModel.cs, SettingsViewModel.cs
    Views/MainWindow.xaml, ShopList.xaml, PhrasePanel.xaml, SettingsView.xaml, LoginWindow.cs
    Shortcuts/BackOfficeLinks.cs
  installer/飞鸽多店工作台.iss
  tools/publish.ps1
```

---

### Task 0: 仓库与核心库拆分

**Files:**
- Create: `FeigeSuite.sln`、`.gitignore`、`FeigeCore/FeigeCore.csproj`、`FeigeCore.Tests/FeigeCore.Tests.csproj`、`FeigeCore.Tests/PbTests.cs`
- Move: `FeigeListener/{Pb,ShopListener,ShopLoginClient,BatchLogin,AccountRelogin,ShopVault,CookieVault}.cs` → `FeigeCore/` 对应子目录，命名空间改为 `FeigeCore.*`
- Modify: `FeigeListener/FeigeListener.csproj`、`FeigeWorkbench/FeigeWorkbench.csproj`（改为 ProjectReference，删除链接源文件和 GlobalUsings 的变通）

**Interfaces:**
- Produces: 程序集 `FeigeCore`，公开现有类型（`ShopListener`、`ShopVault`、`BatchLogin` 等，签名不变，`internal` 改 `public`）。

- [ ] **Step 1:** `git init`，写 `.gitignore`，首个提交现有源码（不含 bin/obj/发布/.superpowers）。
- [ ] **Step 2: 写失败测试** `PbTests.WriterAndParserRoundTrip`：`new PbWriter().Varint(1,16001).Str(3,"1.1.4").Kv(15,"k","v")` 解析后 `First(1).Varint==16001`、`First(3).Text=="1.1.4"`、`Map(15)["k"]=="v"`。
- [ ] **Step 3:** 运行 `dotnet test FeigeCore.Tests`，期望编译失败（无 FeigeCore）。
- [ ] **Step 4:** 建库、迁移文件、改引用。
- [ ] **Step 5:** `dotnet build FeigeSuite.sln -c Release` 0 错误；`dotnet test` 通过；`FeigeListener list` 输出与迁移前一致（16 家）。
- [ ] **Step 6:** 提交 `refactor: extract FeigeCore library`。

### Task 1: 协议样本抓取（需用户配合）

**Files:**
- Create: `FeigeCore.Tests/Fixtures/<场景>.b64`（每行一个命令 500 推送帧的 base64；`pigeon_sign`、token、ticket、security 字段替换为 `X`）、`tools/capture-fixtures.py`
- Modify: `飞鸽协议抓包分析.md`（新增“判别字段”一节）

**Interfaces:**
- Produces: 夹具文件名固定为：`buyer_text`、`buyer_image`、`buyer_video`、`buyer_emoji`、`buyer_goods_card`、`buyer_order_card`、`buyer_voice`、`agent_reply_page`、`agent_reply_phone`、`auto_welcome`、`robot_reply`、`system_assign`（「客服XX接入」）、`conv_closed_timeout`、`conv_transferred`。并在分析文档写明：区分人工回复的字段与取值、各非文字类型的 `msgType`/`ext.type`、关闭与转接的标志。

- [ ] **Step 1:** 用开发环境变量 `FEIGE_DEV_DEBUG_PORT=9334` 启动工作台，`capture-fixtures.py` 连接调试端口记录命令 500 帧（复用 `scratchpad/cdp_capture.py` 逻辑，输出脱敏 base64）。
- [ ] **Step 2:** 请用户按清单逐项操作：买家发文字/图片/视频/表情/商品卡片/订单卡片/语音；客服在工作台页面回复；**用手机抖店 App 回复**；触发欢迎语与智能客服回复；等会话超时关闭；转接给其他客服。
- [ ] **Step 3:** 对照帧确定判别规则，写入分析文档；14 个夹具齐全（拿不到的场景在文档注明并在 Task 2 按“未知→保持等待”处理）。
- [ ] **Step 4:** 提交 `test: add push fixtures and classification notes`。

### Task 2: 推送解析与事件模型

**Files:**
- Create: `FeigeCore/Protocol/FeigeEvents.cs`、`FeigeCore/Protocol/PushParser.cs`、`FeigeCore.Tests/PushParserTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public enum SenderKind { Buyer, HumanAgent, Automatic, System, Unknown }
  public abstract record FeigeEvent(string ShopId, DateTimeOffset At);
  public sealed record ChatMessageEvent(string ShopId, string Conversation, string ServerMessageId,
      SenderKind Sender, string Nickname, string Preview, int MsgType, DateTimeOffset At, string Ticket) : FeigeEvent(ShopId, At);
  public sealed record ConversationEndedEvent(string ShopId, string Conversation, string Reason, DateTimeOffset At) : FeigeEvent(ShopId, At);
  public enum ShopConnState { Connecting, Online, Disconnected, LoginExpired }
  public sealed record ShopStatusEvent(string ShopId, string ShopName, string Agent, ShopConnState State,
      string Error, bool MaybeMissed, DateTimeOffset At) : FeigeEvent(ShopId, At);
  public static class PushParser { public static IReadOnlyList<FeigeEvent> Parse(ReadOnlyMemory<byte> frame, string shopId); }
  ```
- `Preview`：文字取正文（截断 200 字）；其余按 Global Constraints 的预览文字。

- [ ] **Step 1: 写失败测试**（每个夹具一个）：`buyer_text → Sender==Buyer, Preview=="测试…"`；`buyer_image → Buyer, "[图片]"`（视频/表情/商品卡片/订单卡片/语音同理）；`agent_reply_page`、`agent_reply_phone → HumanAgent`；`auto_welcome`、`robot_reply → Automatic`；`system_assign → System`；`conv_closed_timeout`、`conv_transferred → ConversationEndedEvent`；未知类型帧 → `Sender==Unknown` 或买家时 `Preview=="[消息]"`；非 500 命令帧 → 空列表；损坏帧 → 空列表不抛异常。
- [ ] **Step 2:** `dotnet test --filter PushParserTests` 期望失败。
- [ ] **Step 3:** 实现 `PushParser.Parse`，判别规则按 Task 1 文档；`ShopListener.HandleFrame` 改为调用它并通过新回调 `Action<FeigeEvent>` 输出（删除旧的 `BuyerMessage`/`onRaw` 回调，命令行工具同步改）。
- [ ] **Step 4:** 测试通过。
- [ ] **Step 5:** 提交 `feat: parse pushes into typed events`。

### Task 3: 会话管理器（SessionManager）

**Files:**
- Create: `FeigeCore/Sessions/SessionManager.cs`、`FeigeCore.Tests/SessionManagerTests.cs`
- Modify: `FeigeCore/Sessions/ShopListener.cs`（连接状态变化产出 `ShopStatusEvent`；记录 `DisconnectedAt`）

**Interfaces:**
- Consumes: `ShopVault`、`AccountRelogin`、`ShopListener`、`FeigeEvent`。
- Produces:
  ```csharp
  public sealed class SessionManager : IAsyncDisposable {
      public SessionManager(ShopVault vault, CommonConfig common, ChannelWriter<FeigeEvent> events, Action<string> log, bool setOnline);
      public void StartAll(IEnumerable<ShopRecord> shops);   // 并发启动，最多 20 个同时握手
      public void Start(ShopRecord shop);                     // 已在运行则忽略
      public Task ReloginAsync(string shopId);                // 用绑定子账号重登并重连
      public IReadOnlyDictionary<string, ShopConnState> States { get; }
  }
  public static class GapPolicy { public static bool MaybeMissed(DateTimeOffset? disconnectedAt, DateTimeOffset reconnectedAt) => /* > 30 s */; }
  ```

- [ ] **Step 1: 写失败测试** `GapPolicy`：29 秒 → false，31 秒 → true，`null` → false；`SessionManager.Start` 同一店调用两次只创建一个监听（用可注入的监听工厂 `Func<ShopRecord, IShopConnection>` 测）。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现；事件写入用 `await writer.WriteAsync`（有界 Channel 满时等待，不丢）。
- [ ] **Step 4:** 测试通过；`FeigeListener listen --shops all` 改用 SessionManager 后 16/16 在线。
- [ ] **Step 5:** 提交 `feat: session manager with gap detection`。

### Task 4: 本地数据库与存储

**Files:**
- Create: `FeigeCore/Store/WorkbenchDb.cs`、`ShopRepository.cs`、`GroupRepository.cs`、`ConversationRepository.cs`、`MessageRepository.cs`、`PhraseRepository.cs`、`SettingsRepository.cs`、`FeigeCore.Tests/StoreTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public sealed class WorkbenchDb : IDisposable {
      public static WorkbenchDb Open(string path, Action<string> log); // WAL；损坏则改名 *.corrupt-<时间> 后重建
      public SqliteConnection Connection { get; }
      public int SchemaVersion { get; }                                // 当前 1
  }
  public sealed record ShopRow(string ShopId, string ShopName, string AccountKey, string Agent, long? GroupId, string Note, int Sort, bool Hidden);
  public sealed record ConversationRow(string ShopId, string ConvId, string BuyerNick, string LastText, DateTimeOffset LastAt,
      DateTimeOffset? WaitingSince, int Unreplied, string Ticket, string Flag); // Flag: "" | "restart" | "maybe-missed"
  public sealed record PhraseRow(long Id, string Group, string Text, int Sort, int UseCount);
  ```
  仓储方法：`ShopRepository.SyncFromVault(VaultIndex)`（已存在的不改 AccountKey/分组/备注）、`Upsert/All/SetGroup/SetNote`；`ConversationRepository.Upsert/WaitingByShop/ClearShop/MarkAllRestored`；`MessageRepository.Add(..., keep: 50)`；`PhraseRepository.All/Add/Update/Delete/Import(IEnumerable<(string group,string text)>)`；`SettingsRepository.Get<T>/Set<T>`；`WorkbenchDb.ImportLegacyConversations(string jsonPath)`。

- [ ] **Step 1: 写失败测试**：建库后 `SchemaVersion==1`；`SyncFromVault` 两次不重复、不覆盖已改分组；消息超 50 条只留最新 50；损坏文件（写入随机字节）`Open` 后新库可用且存在 `*.corrupt-*` 备份；旧 `conversations.json` 导入后 `WaitingSince` 为空。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现。
- [ ] **Step 4:** 测试通过。
- [ ] **Step 5:** 提交 `feat: sqlite store`。

### Task 5: 收件箱状态机（InboxService）

**Files:**
- Create: `FeigeCore/Inbox/InboxService.cs`、`FeigeCore.Tests/InboxServiceTests.cs`

**Interfaces:**
- Consumes: `FeigeEvent`、`ConversationRow`。
- Produces:
  ```csharp
  public sealed record ShopInbox(string ShopId, int WaitingBuyers, DateTimeOffset? OldestWaiting,
      string LastNick, string LastPreview, DateTimeOffset? LastAt, string Flag);
  public sealed class InboxService {
      public InboxService(IEnumerable<ConversationRow> restored);   // 恢复的等待会话 Flag="restart"
      public IReadOnlyCollection<string> Apply(FeigeEvent e);       // 返回受影响的店铺 ID
      public void MarkHandled(string shopId, string? convId = null);
      public void ClearFlag(string shopId);                         // 打开该店页面时调用
      public IReadOnlyList<ShopInbox> Waiting();                    // 按 OldestWaiting 升序
      public ShopInbox? Get(string shopId);
      public string? OldestWaitingNick(string shopId);              // 点店铺时要点开的买家
      public IReadOnlyList<ConversationRow> Dirty();                // 自上次调用以来变化的会话（供落库）
  }
  ```

- [ ] **Step 1: 写失败测试**：买家文字 → 等待 1、`OldestWaiting==消息时间`；再来一条 → 等待买家数仍 1、Unreplied 2；买家图片也计入；`HumanAgent` → 清零、店铺移出 `Waiting()`；`Automatic`、`System`、`Unknown` → 不清零；`ConversationEndedEvent` → 清零；同 `serverMessageId` 重复两次只计一次；回复事件时间早于买家消息（乱序）时**不**清除较晚的买家消息；两店排序按最早等待；`MarkHandled(shop)` 清全部、`MarkHandled(shop, conv)` 只清一个；`ShopStatusEvent(MaybeMissed:true)` → Flag `maybe-missed`，`ClearFlag` 后为空；恢复的会话 Flag `restart`。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现（去重集合按会话保留最近 500 个 ID）。
- [ ] **Step 4:** 测试通过。
- [ ] **Step 5:** 提交 `feat: inbox state machine`。

### Task 6: 事件泵（EventPump）

**Files:**
- Create: `FeigeCore/Inbox/EventPump.cs`、`FeigeCore.Tests/EventPumpTests.cs`

**Interfaces:**
- Consumes: `ChannelReader<FeigeEvent>`、`InboxService`、`ConversationRepository`、`MessageRepository`。
- Produces:
  ```csharp
  public sealed class EventPump {
      public EventPump(ChannelReader<FeigeEvent> reader, InboxService inbox, ConversationRepository convs, MessageRepository msgs,
          TimeSpan batchWindow /*200 ms*/, int batchSize /*100*/, Action<string> log);
      public event Action<IReadOnlyCollection<string>, IReadOnlyList<ChatMessageEvent>>? Changed; // 受影响店铺、本批新买家消息
      public Task RunAsync(CancellationToken ct);
  }
  public static class EventChannel { public static Channel<FeigeEvent> Create() => /* Bounded(10_000), FullMode=Wait, SingleReader */; }
  ```

- [ ] **Step 1: 写失败测试**：写入 10 000 个事件（300 店）全部被处理、`Changed` 汇总的买家消息数 == 写入数；200 ms 内多次事件只触发一次 `Changed`；数据库中会话行与 `InboxService.Waiting()` 一致；处理器抛异常的单个事件被跳过并记日志，后续继续。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现（每批一个 SQLite 事务）。
- [ ] **Step 4:** 测试通过，记录 10 000 事件耗时（应 < 3 s）。
- [ ] **Step 5:** 提交 `feat: batched event pump`。

### Task 7: 页面池（PagePool）

**Files:**
- Create: `FeigeWorkbench/Pages/PagePolicy.cs`、`PagePool.cs`、`CookieInjector.cs`、`FeigeCore.Tests/PagePolicyTests.cs`（PagePolicy 放 FeigeCore 以便测试，或测试项目链接该文件）
- Modify: 从 `MainWindow.xaml.cs` 移出现有页面代码

**Interfaces:**
- Produces:
  ```csharp
  public sealed class PagePolicy { // 纯逻辑
      public PagePolicy(int limit);
      public int Limit { get; set; }
      public string? Touch(string shopId, bool preload);   // 返回需要淘汰的店铺；预载排在最后
      public void Remove(string shopId);
      public IReadOnlyList<string> Order { get; }
  }
  public sealed class PagePool {
      public PagePool(Grid host, Grid warmHost, ShopVault vault, string userDataFolder, Action<string> log);
      public Task WarmUpAsync();
      public Task<CoreWebView2> ShowAsync(string shopId, string shopName); // 显示并等待加载完成
      public void Preload(string shopId, string shopName);                 // 只占空闲名额
      public bool IsLoaded(string shopId);
      public int Limit { get; set; }
      public event Action<string, string>? PageStatus;                     // shopId, 文字（加载中/已打开 x 秒/登录失效）
  }
  ```
  `CookieInjector.Inject(CoreWebView2CookieManager m, CookieContainer jar)`：先 `DeleteAllCookies`，主域（一个点）Cookie 补前导点。调试端口只在 `FEIGE_DEV_DEBUG_PORT` 存在时加入环境参数。

- [ ] **Step 1: 写失败测试** `PagePolicy`：上限 2，依次 Touch A、B、C → 返回 A；预载 D 在已满时不淘汰任何页面（返回 null 并不加入）；Touch 已存在的页面移到最前；`Limit` 降低时按最久未用依次淘汰。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现 `PagePolicy` 与 `PagePool`（沿用已验证的叠放、预热、注入做法；页面出现“登录已过期”文字时重新注入并刷新一次，再失败发 `PageStatus` “登录失效”）。
- [ ] **Step 4:** 测试通过；手动：打开 3 家店、切换、超过上限淘汰正确。
- [ ] **Step 5:** 提交 `feat: page pool`。

### Task 8: 页面动作（PageActions）

**Files:**
- Create: `FeigeWorkbench/Pages/PageActions.cs`、`FeigeCore.Tests/PageActionsScriptTests.cs`
- Delete: `FeigeWorkbench/PageNavigator.cs`（并入）

**Interfaces:**
- Produces:
  ```csharp
  public sealed record PageResult(bool Ok, string Message);
  public static class PageActions {
      public static Task<PageResult> OpenConversationAsync(CoreWebView2 core, string nickname);
      public static Task<PageResult> InsertTextAsync(CoreWebView2 core, string text); // 不发送
      internal static string BuildCall(string script, params string[] args);         // JSON 序列化参数
  }
  ```
  `InsertTextAsync`：找 `textarea[placeholder^="发送给 "]`，在光标处插入（原生 value setter＋`input` 事件），光标移到插入文字之后；找不到返回 `Ok=false,"没找到输入框"`。

- [ ] **Step 1: 写失败测试** `BuildCall`：昵称 `a"b\c😀</script>` 生成的调用串中参数为合法 JSON 字面量且原样往返（用 `JsonDocument` 解析回来相等）。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现。
- [ ] **Step 4:** 测试通过；手动在真实页面：点开存在的买家 < 0.5 s；不存在的买家返回“没找到”；同名买家时核对提示文字；插入短语后输入框内容正确且未发送。
- [ ] **Step 5:** 提交 `feat: page actions`。

### Task 9: 主界面（布局 C）

**Files:**
- Create: `FeigeWorkbench/ViewModels/MainViewModel.cs`、`ShopRowViewModel.cs`、`SettingsViewModel.cs`、`Views/ShopList.xaml(.cs)`、`Views/SettingsView.xaml(.cs)`、`Themes/Default.xaml`、`FeigeCore.Tests/ShopListOrderingTests.cs`（排序/筛选逻辑放 `FeigeCore/Inbox/ShopListQuery.cs`）
- Modify: `MainWindow.xaml(.cs)`（重写为外壳：竖条导航＋列表＋页面区＋顶栏）、`App.xaml.cs`（组装 Db、SessionManager、EventPump、PagePool）
- Add package: `CommunityToolkit.Mvvm`

**Interfaces:**
- Consumes: Task 3～8 全部。
- Produces:
  ```csharp
  public enum NavView { Waiting, All, Groups, Offline, Settings }
  public static class ShopListQuery {
      public static IReadOnlyList<ShopRow> Filter(IEnumerable<ShopRow> shops, NavView view, string search,
          long? groupId, IReadOnlyDictionary<string, ShopConnState> states, InboxService inbox);
  }
  ```
  排序：Waiting 视图按 `OldestWaiting` 升序；All/Groups 先有等待的（同上），再按 `Sort`、店名；Offline 只含 `Disconnected/LoginExpired`。搜索匹配店名与备注（不区分大小写）。

- [ ] **Step 1: 写失败测试** `ShopListQuery`：三店两店等待 → Waiting 视图只两店且最早等待在前；搜索“珀羽”只命中店名或备注含该词的店；Offline 视图只含断开/失效；分组视图只含该组。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现查询与界面：
  - 竖条导航（64 px）角标：有消息数、掉线数。
  - 店铺行：店名、状态点（绿/灰/橙）、等待买家数红角标、最久等待“等 N 分”、最近买家与预览、Flag 提示文字、已加载标记；`VirtualizingStackPanel`。
  - 单击：`PagePool.ShowAsync` → `InboxService.ClearFlag` → `PageActions.OpenConversationAsync(inbox.OldestWaitingNick)`；顶栏显示“店铺 · 客服 · 买家 · 耗时/结果”。
  - 右键：「标记已处理」「设置分组」「备注」「重新登录」「打开商家后台」。
  - 新买家消息：提示音（设置可关）、窗口未激活时任务栏闪烁、标题显示等待总数、预载该店。
  - 设置页：同时保留页面数、提示音、启动自动设在线（默认开）、子账号列表与「登录子账号」「重新登录」、店铺改绑子账号、日志位置、当前版本。
  - 界面刷新只响应 `EventPump.Changed`，在 UI 线程合并更新受影响行。
- [ ] **Step 4:** 测试通过；手动：16 家店全部显示；买家发消息后该店置顶、显示等待；在页面回复后移出；手机回复后移出；右键标记已处理生效；重启后等待恢复并带「重启前未处理」。
- [ ] **Step 5:** 提交 `feat: layout C main window`。

### Task 10: 快捷短语

**Files:**
- Create: `FeigeCore/Phrases/PhraseService.cs`、`FeigeWorkbench/ViewModels/PhrasePanelViewModel.cs`、`Views/PhrasePanel.xaml(.cs)`、`FeigeCore.Tests/PhraseServiceTests.cs`

**Interfaces:**
- Consumes: `PhraseRepository`、`PageActions.InsertTextAsync`。
- Produces:
  ```csharp
  public sealed class PhraseService {
      public PhraseService(PhraseRepository repo);
      public IReadOnlyList<PhraseRow> Search(string query, string? group); // 按 UseCount 降序、Sort 升序
      public IReadOnlyList<string> Groups();
      public PhraseRow Add(string group, string text); public void Update(PhraseRow p); public void Delete(long id);
      public int Import(string fileText);   // 每行一条；“分组<TAB>内容”或 CSV“分组,内容”；空行跳过；重复（同组同文）跳过
      public void RecordUse(long id);
  }
  ```
- [ ] **Step 1: 写失败测试**：`Import` 三种行格式、空行、重复；`Search` 关键词与分组过滤及排序；`RecordUse` 后排序变化。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现服务与面板（右侧 300 px，可收起，状态记入设置；单击插入当前页面并 `RecordUse`；右键编辑/删除；底部新增、导入）。
- [ ] **Step 4:** 测试通过；手动插入到真实页面不发送。
- [ ] **Step 5:** 提交 `feat: quick phrases`。

### Task 11: 后台快捷入口

**Files:**
- Create: `FeigeWorkbench/Shortcuts/BackOfficeLinks.cs`
- Modify: 顶栏加「商家后台」下拉；右键菜单项

**Interfaces:**
- Produces: `BackOfficeLinks.All` 返回 `(string Name, string Url)` 四项：订单管理、售后、评价、商品管理（URL 在商家后台实测后写入，存为设置项便于改）；`PagePool.OpenBackOfficeWindow(string shopId, string url)` 在该店 profile 打开新窗口。

- [ ] **Step 1:** 在已登录页面上找到四个页面的实际 URL，记入分析文档。
- [ ] **Step 2:** 实现；手动：对两家店分别打开订单管理，显示的是各自店铺数据（核对右上角店名）。
- [ ] **Step 3:** 提交 `feat: back-office shortcuts`。

### Task 12: 自动更新

**Files:**
- Create: `FeigeCore/Updates/UpdateService.cs`、`FeigeCore.Tests/UpdateServiceTests.cs`
- Modify: 主界面顶部更新提示条；`App.xaml.cs` 启动检查

**Interfaces:**
- Produces:
  ```csharp
  public sealed record ReleaseInfo(string Version, string FileName, string DownloadUrl, string Sha256, long Length,
      string ReleaseNotes, bool Required, DateTimeOffset PublishedAt);
  public sealed class UpdateService {
      public UpdateService(HttpClient http, Uri manifestUrl, IReadOnlyCollection<string> allowedHosts, string currentVersion, string downloadDir);
      public Task<ReleaseInfo?> CheckAsync(CancellationToken ct);        // 新版本才返回
      public Task<string> DownloadAsync(ReleaseInfo r, IProgress<double>? p, CancellationToken ct); // 校验后返回本地路径
      public static int CompareVersions(string a, string b);
      public void LaunchInstallerAndExit(string path);                    // /VERYSILENT /SUPPRESSMSGBOXES /NORESTART，安装后自动重启程序
  }
  ```
- [ ] **Step 1: 写失败测试**（`HttpMessageHandler` 桩）：`CompareVersions("1.0.10","1.0.9")>0`；相同版本 → null；`version.json` 格式错 → null 且不抛；`downloadUrl` 为 http 或主机不在白名单 → 拒绝；长度不符、SHA-256 不符 → 抛 `InvalidDataException` 并删除临时文件；下载中断 → 不留下半个文件。
- [ ] **Step 2:** 运行期望失败。
- [ ] **Step 3:** 实现；启动时及每 6 小时检查；提示条「有新版本 x.y.z」＋说明＋「立即更新」（`Required` 时不可关闭）；失败只记日志。
- [ ] **Step 4:** 测试通过。
- [ ] **Step 5:** 提交 `feat: auto update`。

### Task 13: 安装包与发布脚本

**Files:**
- Create: `installer/飞鸽多店工作台.iss`、`tools/publish.ps1`
- Modify: `FeigeWorkbench.csproj`（`<Version>1.0.0</Version>`；窗口标题显示版本）

**Interfaces:**
- Consumes: `UpdateService` 的 `version.json` 字段。
- `publish.ps1 -Version 1.0.1 -Notes "…" [-Required]`：`dotnet publish` 自包含 → `ISCC` 生成 `飞鸽多店工作台-安装-<版本>.exe` → 计算长度与 SHA-256 → 生成 `version.json` → 用 `coscli`（或 COS SDK）上传到 `feige-workbench/`；COS 密钥读环境变量 `FEIGE_COS_SECRET_ID/KEY`，桶、地域、域名读 `tools/publish.config.json`（不提交密钥）。
- `.iss`：`PrivilegesRequired=lowest`、安装到 `{localappdata}\Programs\飞鸽多店工作台`、桌面与开始菜单快捷方式、检测 WebView2（注册表 `pv`），缺失时运行随包的 `MicrosoftEdgeWebview2Setup.exe /silent /install`；卸载默认保留 `%LOCALAPPDATA%\DouDianFeigePilot`。

- [ ] **Step 1:** 向用户索取 COS 桶名、地域、对外域名与上传密钥，写入 `publish.config.json`（密钥只放环境变量），并把域名加入 `UpdateService` 白名单。
- [ ] **Step 2:** 实现脚本与安装包；本机运行 `publish.ps1 -Version 1.0.0`。
- [ ] **Step 3:** 验证：干净的 Windows 用户账户安装成功、快捷方式可用、首次运行可「登录子账号」；再发布 1.0.1，已装客户端自动提示并升级成功，数据保留。
- [ ] **Step 4:** 提交 `build: installer and publish script`。

### Task 14: 规模与验收

**Files:**
- Create: `FeigeCore.Tests/LoadTests.cs`（标记 `[Trait("Category","Load")]`）、`docs/验收记录-v1.md`

- [ ] **Step 1: 写测试** `EventPump` 300 店 × 每店 20 条在 60 秒内涌入：全部处理、单批处理 < 50 ms（P95）。
- [ ] **Step 2:** 运行并记录结果。
- [ ] **Step 3:** 真实验收（16 店）：启动 30 s 内全部在线；监听进程私有内存；已加载店铺点开 < 0.5 s；未加载 < 3 s；页面回复、手机回复移出；标记已处理；掉线遗漏标记；重启恢复标记；快捷短语；后台入口；自动更新。结果写入 `docs/验收记录-v1.md`。
- [ ] **Step 4:** 按 `16 店内存 / 16 × 300` 估算并记录 300 店内存，超过 0.6 GB 时列出优化项。
- [ ] **Step 5:** 提交 `test: load and acceptance`。
