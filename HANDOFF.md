# 电潮抖店客服平台（原「飞鸽多店工作台」）· 完整交接

交接时间：2026-11-20（北京时间）。工程根目录：`E:\Myprojects\抖店客服`。
**当前线上正式版：1.0.4**（COS `version.json` 已是 1.0.4；发布中心后台里还显示 1.0.3，不影响更新，下次在发布中心上传 1.0.4 或更高即可补齐）。

---

## 1. 一句话现状

一台 Windows 电脑同时接待几十到几百家抖店：每家店一条飞鸽长连接在后台收消息（**不渲染网页**，每店约 1.2～1.5 MiB），左侧列出全部店铺、有消息的置顶，点店铺在右侧打开该店**官方飞鸽页面**（WebView2）并自动点开等待最久的买家，客服在官方页面里回复。已发布给员工使用，用户已用真实店铺验收。

## 2. 用户与沟通约定（务必遵守）

- 中文沟通；成本敏感；**先确认再做**；回答简明。
- **任何发版/上传（COS、发布中心）都要用户明确同意**。用户说「发版」即授权发正式版。
- 都是用户自有店铺、员工用子账号登录，不必担心风控。
- 回复必须在官方飞鸽页面完成（要处理订单等），不要做“工作台内聊天框”。
- 不保存、不填写抖店密码；不代替客服做用户没要求的发送。

## 3. 已实现功能（截至 1.0.4）

| 功能 | 说明 |
|---|---|
| 多店后台监听 | 每店一条 Frontier 长连接；断线自动重连；断开 >30 秒重连后标「掉线期间可能有遗漏」 |
| 布局 C | 竖条导航：有消息 / 全部 / 分组 / 掉线 / 设置；左店铺列表（虚拟化）；右官方飞鸽页；可收起快捷短语面板 |
| 有消息规则 | 一店一行，按最久等待排序；**该店所有买家都被真人回复（含手机抖店 App 回复）才移出**；会话超时关闭自动清除；右键「标记已处理」兜底；重启后恢复并标「重启前未处理」 |
| 点店铺 | 打开官方页并自动点开等待最久买家（按昵称在会话列表点击，用输入框提示「发送给 昵称，」核对）；失败时复制昵称到剪贴板 |
| 页面池 | 默认同时保留 8 个页面（可选 4～30），LRU 淘汰；新消息/单击时后台预载；启动时预热浏览器主进程 |
| 子账号批量登录 | 「设置 → 登录子账号」：抖店官方登录页登录一次，API 批量登录名下全部店铺（参照云商品库抖店群控登录链） |
| 客服接待状态 | 在线 1 / 小休 0 / 离线 2；单店右键或「批量操作」批量改；行内显示状态；启动自动上线只做一次 |
| 退出店铺 | 右键（支持 Ctrl/Shift 多选）或「批量操作」；设置里可退出整个子账号；先设离线再断开并删本机登录 |
| 快捷短语 | 全店共用，分组/搜索/增删/导入，点击填入当前会话输入框（不发送） |
| 商家后台入口 | 订单、售后、评价、商品管理，在该店登录状态里开新窗口 |
| 软件账号授权 | 启动登录发布中心账号（产品 `feige-workbench`），首登改密；每 30 分钟复查；停用/到期/设备超限立即断开全部店铺并锁定；断网 72 小时宽限 |
| 自动更新 | 先查发布中心 `/v1/product-updates/latest`，查不到再查 COS `version.json`；校验 HTTPS、主机白名单、.exe、长度与 SHA-256 |
| 自动回复（1.0.4，AI 回复会话做的） | 按设定时间段对买家每条消息代发固定话术（通过官方页面填入并点发送）；官方智能客服一键全开/全关，批量操作可按店开关 |
| 界面改版（1.0.4，界面会话做的） | 新配色与控件样式、深色竖条导航、Segoe 图标字体；显示名改为「电潮抖店客服平台」、新图标。**程序文件名、安装目录、安装包名、安装 AppId、单实例锁都没改**，员工原地覆盖更新 |

## 4. 代码地图

```
FeigeSuite.slnx
FeigeCore/                 无界面核心库（net10.0，可单测）
  Protocol/  Pb.cs（pbbp2 读写）、PushParser.cs（推送→事件）、FeigeEvents.cs
  Sessions/  ShopListener.cs（单店长连接）、SessionManager.cs（多店生命周期/重启/停止/设状态）、AgentStatusClient.cs
  Login/     ShopLoginClient.cs（子账号→各店 API 登录链）、BatchLogin.cs、AccountRelogin.cs
  Vault/     ShopVault.cs（DPAPI 加密账号库）、CookieVault.cs（读 WebView2 profile Cookie）
  Store/     WorkbenchDb.cs（SQLite，损坏自动备份重建）、Repositories.cs
  Inbox/     InboxService.cs（会话状态机，按店索引+24h 淘汰）、EventPump.cs（单消费者批处理）、ShopListQuery.cs
  Pages/     PagePolicy.cs（页面池 LRU）、PageScript.cs（页面脚本：点开会话/填入/填入并发送）
  Phrases/   PhraseService.cs
  Updates/   UpdateService.cs（发布中心 + COS 双来源）
  Licensing/ LicenseClient.cs（发布中心软件账号、令牌存储、离线宽限判定）
  （自动回复相关代码由 AI 回复会话添加，见第 9 节分支）
FeigeCore.Tests/           xUnit；Fixtures/*.b64 为真实抓包夹具（含真实买家昵称，勿推公开仓库）
FeigeWorkbench/            WPF 客户端（程序集名「飞鸽多店工作台」）
  MainWindow.xaml(.cs)     组装与界面（代码后置 + ShopRowViewModel）
  Pages/ PagePool.cs、PageActions.cs、CookieInjector.cs
  Views/ LicenseWindow.cs、PromptWindow.cs；LoginWindow.cs（抖店子账号登录）
  UpdateConfig.cs          COS 清单地址与下载主机白名单
FeigeListener/             命令行排障工具：login / list / listen
installer/飞鸽多店工作台.iss  Inno Setup 6 安装脚本（中文文案用 [Messages] 覆盖）
tools/publish.ps1          编译→打包→生成 version.json→（-Upload）上传 COS
tools/cos_upload.py        COS 上传（签名 v5，密钥只读环境变量）
tools/extract-fixtures.py  从抓帧文件提取测试夹具
docs/superpowers/specs、plans  设计与实施计划
飞鸽协议抓包分析.md          协议全部结论（长连接、推送字段、判别规则、状态接口、后台网址）
```

## 5. 运行、测试、构建

```powershell
dotnet test FeigeCore.Tests                     # 当前全部通过（≥121 项，含 300 店负载与 5 万会话测试）
dotnet build FeigeSuite.slnx -c Release
# 开发版（同一时间只能运行一个实例；先正常关闭正在运行的）：
$env:FEIGE_DEV_DEBUG_PORT='9334'               # 可选：给页面开 CDP 调试端口，安装版不带
FeigeWorkbench\bin\Release\net10.0-windows\飞鸽多店工作台.exe
# 抓协议样本（开发用）：设置 FEIGE_DEV_DUMP_FRAMES=文件路径 后运行监听，把每个帧写入文件
```

注意：Windows PowerShell 5.1 读无 BOM 的 .ps1 会乱码，`tools/publish.ps1` 必须保持 UTF-8 **带 BOM**。

## 6. 发布流程

**以后发新版只需两步（1.0.3 起客户端优先查发布中心）：**
1. 生成安装包：`powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Version 1.0.x -Notes "…"`
   → `发布\installer\飞鸽多店工作台-安装-1.0.x.exe`
2. 用户在发布中心后台（https://cloud.dianchao1688.com/admin → 切到「飞鸽多店工作台」→「在线更新」）上传该安装包。

**可选：同时更新 COS（兜底与新员工下载链接）**：加 `-Upload`。需要环境变量 `FEIGE_COS_SECRET_ID/KEY`——从 `E:\Myprojects\云商品库\runtime\private\erp-api.env` 的 `CLOUD_COS_SECRET_ID/KEY` 读入环境变量（**值带单引号要去掉；绝不打印、不写文件**）。桶 `product-background-published-1306116141`（广州），目录 `cloud-library/feige-workbench/`（该密钥只允许写 `cloud-library/*`），公网 `https://img.dianchao1688.com/cloud-library/feige-workbench/version.json`。
- 发布后核对：下载线上 `version.json` 与安装包，比对长度和 SHA-256。
- 新员工下载链接格式：`https://img.dianchao1688.com/cloud-library/feige-workbench/feige-workbench-setup-<版本>.exe`
- 员工安装：不需管理员；未签名会弹 SmartScreen，点「更多信息→仍要运行」；Win10 缺 WebView2 时安装包自动从微软下载。

## 7. 发布中心（授权与更新）

- 地址 https://cloud.dianchao1688.com/admin；源码 `C:\Users\82531\Desktop\myProjects\codex\Sub2API\desktop\src\ProductBackground.ImageHost`（.NET，腾讯云轻量广州 `product-background-publish-api`）。已由另一个会话改为**多软件**，本软件产品标识 `feige-workbench`。
- 客户端接口：`POST /v1/software-auth/sign-in|refresh|change-password|sign-out`（JSON camelCase，带 `product` 与 `X-Software-Product` 头），`GET /v1/product-updates/latest`（Bearer）。下载地址是签名 COS 地址（主机 `product-background-published-1306116141.cos.ap-guangzhou.myqcloud.com`，已在白名单并实测通过）。
- 用户账号：自己 `18200886788` 已建并在本机登录；员工账号已建。每账号默认 2 台设备。
- 发布中心会话（另一会话）遗留待用户决定：是否提交该目录的 git（里面原有一批未提交的卡密改动）；永久账号「有效期」显示修正。

## 8. 关键协议事实（细节见《飞鸽协议抓包分析》）

- 长连接：`get_link_info`（只要 Cookie）给 token/pigeon_sign；`access_key = md5(fpId+appKey+device_id+"f8a69f1719916z")`；`wss://ws.fxg.jinritemai.com/ws/v2`，子协议 pbbp2；每 30 秒发命令 16001。
- 推送命令 500：消息类型 1000 新消息、1005 会话关闭（`close_type`，`end_scene_type=6` 超时）；50001/50002 是属性/已读更新，不算新消息。
- 判别：买家 = `s:sender_biz_role=Buyer`+`sender_role=1`（商品卡片无昵称）；真人回复 = `CurrentServer`+`sender_role=2`（页面 `src=pc`，手机 `src=openHarmony`）；`CurrentServer` 无 `sender_role` = 自动消息；`allocated_service` = 系统「客服XX接入」。
- 客服状态：`POST /backstage/uponlineservice {status}`；读 `/backstage/onlineservice`，本人用 `currentuser.SubToutiaoId`（=CustomerServiceInfo.id）匹配 `service_toutiao_id_str`（`ToutiaoId` 是店铺主账号，别用错）。
- **发消息内容被前端加密（命令 100 字段 7），未破解**——只能在官方页面里填入并点发送（自动回复就是这样做的）。
- 子账号→各店登录链：`getallshop` → `sso_mode` → `check_login` → 每店 `subject/login`（ID 逐字节 xor 5 转 hex）→ ticket → `login/callback` → `chooseshop` → `/common/index/index` 核对。得到的店铺会话直接可用于飞鸽（去掉旧的 `PIGEON_CID`/`SHOP_ID`）。
- WebView2 注入 Cookie：.NET 把 `Domain=.jinritemai.com` 记成不带点，**主域 Cookie 必须补前导点**，否则页面提示登录过期。
- WebView2 是原生窗口，**永远画在 WPF 内容之上**：设置页显示时要折叠 `PageHost`；不要在页面区上叠 WPF 弹层。

## 9. 分支与会话

| 分支 | 内容 | 状态 |
|---|---|---|
| `main` | 原型导入（f11b945） | 未合并 workbench-v1 |
| `workbench-v1` | **主线**，含全部功能、界面改版、自动回复，HEAD `2d3e828`，即 1.0.4 | 当前主工作分支 |
| `claude/feige-ui-e6579c` | 界面改版（已并入 workbench-v1） | 可删 |
| `claude/feige-ai-reply-0fa640` / `claude/feige-ai-reply-with-ui` | 自动回复（已并入 workbench-v1） | 可删 |

工作树：`.claude/worktrees/feige-ai-reply-0fa640`、`.claude/worktrees/feige-ui-e6579c`（确认无用后可 `git worktree remove`）。仓库未推送到任何远端。
执行账本：`.superpowers/sdd/2026-11-19-workbench-v1/progress.md`（所有 Ruling 与次要问题清单）。

## 10. 本机数据与凭证（都不在仓库里）

- `%LOCALAPPDATA%\DouDianFeigePilot\`：`vault\`（各店/子账号 Cookie，DPAPI 当前用户加密，熵 `DouDianFeigePilot.vault.v1`）、`workbench.db`（SQLite）、`workbench.log`、`license.dat`（软件账号 refresh token，DPAPI，熵 `DouDianFeigePilot.license.v1`）、`installation-id`、`Workbench\`（WebView2 数据，每店 profile `shop-<店铺ID>`，预热 profile `warmup`）。
- 换电脑必须重新登录（DPAPI 只在本机本用户可解）。
- 本机装有 Clash Verge：2026-11-20 04:06 一次全量断线（128 次）即代理重启所致；建议把 `jinritemai.com` 设为 DIRECT。

## 11. 待办与已知问题（按优先级）

1. **把 1.0.4 也上传到发布中心「在线更新」**（目前发布中心最新是 1.0.3，只有 COS 是 1.0.4；1.0.3+ 客户端先查发布中心，查到 1.0.3 不比自己新就回落 COS，所以仍能更新，但应补齐）。
2. **AI 智能回复**：1.0.4 只做了“时间段固定话术自动回复”和官方智能客服开关；真正的大模型回复（豆包/火山方舟，可复用云商品库接入方式，密钥不进安装包）尚未做——AI 回复会话已梳理约束（AI 只能看到本机记录的最近 50 条；发送只能走页面）。
3. 样本缺失：会话**转接**、**智能客服（机器人）回复**的推送形态未抓到；目前未知发送方不算回复、转接不自动清除等待（靠「标记已处理」）。
4. 终审记录的 11 个次要问题（账本 `Final: minor (deferred)`）：同名买家无法区分；被挡住的旧买家消息仍响铃；maybe-missed 无等待时不在「有消息」视图；消息时间缺失变 1970；写库未按批开事务；退出时未等事件泵就释放数据库；通道满时同步 Wait；启动时每店在界面线程解密；AccountRelogin 两个实例/PagePool 重开页面可能被误关；仓库含 `tools/__pycache__` 与真实抓包夹具。
5. 安装包未代码签名（SmartScreen 提示）。
6. 掉线期间的消息不补拉（命令 301 拉历史未实测）。
7. 300 店实测：目前最多实测 54 店（内存约 37 MiB/16 店），300 店估算 0.4～0.5 GiB，需在 32 GB 目标机上实测。

## 12. 常用排障

- 看日志：`%LOCALAPPDATA%\DouDianFeigePilot\workbench.log`（不含 Cookie/token）。
- 读界面状态而不点鼠标：PowerShell + UIAutomation（`AutomationElement.FromHandle(进程主窗口)` 找 Text/ListItem/RadioButton，第 0 个 RadioButton 是「设置」，第 2 个是「全部」）。
- 页面调试：开发版设 `FEIGE_DEV_DEBUG_PORT=9334`，用 CDP 连接 `http://127.0.0.1:9334/json/list`。
- 命令行查账号库：`FeigeListener list --common FeigeListener/common.json`。
