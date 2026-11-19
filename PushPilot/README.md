# 抖店推送接收验证程序

这个程序验证“多家店共享一个消息入口”的本机开销。它按抖店开放平台通用推送格式验签，将整批事件提交到 SQLite 后应答。每个应用按消息 ID 去重。已能识别的 `shop_id` 用于索引，未知业务结构保留在 `data` 字段。飞鸽具体事件到会话、买家与回复动作的映射仍待获权联调。[推送接入指南](https://op.jinritemai.com/docs/api/153/99?docLabel=&from=list)

## 在 Windows 上复测

在本目录运行以下命令。需要 .NET 10 SDK 和 Python 3。装有 `psutil` 时，测试会额外输出接收进程的采样峰值专用提交内存。

```powershell
dotnet build -c Release
python verify_load.py
```

测试使用回环 HTTP、临时密钥和临时数据库，模拟 300 个店铺编号，每店 10 条事件，8 个并发客户端。随后将所有事件重推一遍，并重启接收进程验证幂等性。报告里的 P95 指发送一批 10 条事件至本机成功应答的耗时。桌面 UI、平台网络及真实客服消息不在这个测量范围内。

## 联调入口

接收进程从环境变量 `DOUDIAN_APP_KEY`、`DOUDIAN_APP_SECRET` 读取应用凭据。可用 `DOUDIAN_INBOX_PATH` 指定数据库，默认位于当前用户的 `LocalApplicationData/DouDianFeigePilot/inbox.sqlite`。配置完成后执行 `dotnet run -c Release --no-build`。本机入口为 `POST http://127.0.0.1:7326/doudian/push`，可用参数 `--PushPort` 改端口。验证程序的单次请求体上限为 2 MiB。

真实推送需要核对应用的客服实时消息权限、店铺授权和已订阅事件，并由能接收平台请求的公网服务承接回调。本程序采用 HMAC-SHA256，与平台推送配置中的签名选项应一致。当前交付仅监听本机；没有部署公网回调、开通店铺推送、连接桌面待接待队列或调用回复接口。飞鸽的店铺推送开关属于单独的授权接口。[飞鸽消息推送店铺设置](https://op.jinritemai.com/docs/api-docs/188/6016)
