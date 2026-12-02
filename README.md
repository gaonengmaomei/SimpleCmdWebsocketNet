# SimpleCmdWebsocketNet

基于 `ClientWebSocket` 的轻量级异步指令集 WebSocket 客户端，面向 **.NET Standard 2.0**（兼容 .NET Framework 4.6.1+、.NET Core / .NET 5+、Unity 等运行时）。

## 核心特性

- **两种交互模式**
  - **主动监听 (`Handle` / `HandleAsync`)**：注册指令回调，收到服务端推送（如心跳、状态变更、通知）时按到达顺序执行。
  - **异步等待 (`SendAndWaitAsync` / `WaitHandleAsync`)**：发送指令后直接 `await` 回包，像调用本地方法一样进行网络通讯；支持同名指令 FIFO 队列匹配以及基于 `RequestId` 的并发乱序精准匹配。
- **支持 Binary 与 Text 帧**：发送与解析均支持 `WebSocketMessageType.Binary` 和 `WebSocketMessageType.Text`。
- **生产级安全细节**：
  - 内部发送串行化（避免 `ClientWebSocket` 并发发送异常）与有界通道背压；
  - 自动拼接多帧分片消息，支持 `MaxMessageSize` 防止异常大包 OOM；
  - 优雅关闭握手 (`CloseAsync`) 与断线通知 (`OnDisconnected`)，断线或 `Dispose` 时立即唤醒所有等待中的任务，避免干等超时或永久挂起；
  - 全链路 `ConfigureAwait(false)`，防止 WinForms / WPF 等带同步上下文环境发生死锁。

> **生命周期说明**：每个 `CmdClient` 实例对应**单次** WebSocket 连接会话，连接断开或释放后不可复用；如需重新连接，请创建新的 `CmdClient` 实例。

---

## 快速上手

### 1. 创建客户端并连接

```csharp
using System;
using System.Text;
using System.Threading.Tasks;
using SimpleCmdWebsocketNet;

// 默认内部创建 ClientWebSocket，也可传入自定义的 ClientWebSocket 实例
using var client = new CmdClient();

// 订阅事件（可选）
client.OnError += ex => Console.WriteLine($"[Warn] {ex.Message}");
client.OnFatalError += ex => Console.WriteLine($"[Fatal] {ex.Message}");
client.OnDisconnected += e => Console.WriteLine(
    $"[Closed] ClientInitiated={e.IsClientInitiated}, Status={e.CloseStatus}, Reason={e.CloseStatusDescription}");

// 1) 注册主动监听（可在连接前或连接后注册）
client.Handle<string>("heartbeat", msg =>
{
    Console.WriteLine($"收到服务端心跳: {msg}");
});

client.HandleAsync<string>("notify", async msg =>
{
    await Task.Delay(10);
    Console.WriteLine($"异步处理推送: {msg}");
});

// 2) 建立连接，提供协议解析器
await client.ConnectAsync(new CmdClientOptions
{
    Url = "ws://127.0.0.1:8080/ws",
    ConnectTimeoutSeconds = 10,
    // 示例协议："<cmd>|<requestId>|<payload>"
    MessageParser = rawBytes =>
    {
        var text = Encoding.UTF8.GetString(rawBytes);
        var parts = text.Split('|');
        if (parts.Length < 3) return null;

        return new MessageParseResult
        {
            Name = parts[0],
            RequestId = string.IsNullOrEmpty(parts[1]) ? null : parts[1],
            Data = parts[2]
        };
    }
});
```

### 2. 发送指令并异步等待回包 (`SendAndWaitAsync` / `SendTextAndWaitAsync`)

```csharp
// 发送二进制帧并等待回包（默认超时 10 秒）
byte[] reqBytes = Encoding.UTF8.GetBytes("login||alice");
string loginResult = await client.SendAndWaitAsync<string>("login", reqBytes, timeoutMs: 5000);

// 发送文本帧并等待回包
string pong = await client.SendTextAndWaitAsync<string>("ping", "ping||hello");

// 同名指令并发请求：通过 RequestId 精准匹配乱序回包
var req1 = client.SendTextAndWaitAsync<string>("query", "query|req-1|userA", requestId: "req-1");
var req2 = client.SendTextAndWaitAsync<string>("query", "query|req-2|userB", requestId: "req-2");
string[] results = await Task.WhenAll(req1, req2);
```

### 3. 一次性被动等待 (`WaitHandleAsync`)

适合在某段业务流程中临时等待服务端主动发来的一条特定消息（**优先级高于 `Handle`**，仅拦截一次）：

```csharp
try
{
    string welcome = await client.WaitHandleAsync<string>("welcome", timeoutMs: 5000);
    Console.WriteLine($"收到欢迎消息: {welcome}");
}
catch (TimeoutException)
{
    Console.WriteLine("等待欢迎消息超时");
}
```

也可以随时调用 `client.UnWaitHandle("welcome")` 手动取消等待。

### 4. 优雅关闭

```csharp
await client.CloseAsync();
```

---

## `CmdClientOptions` 配置项

| 属性 | 默认值 | 说明 |
| --- | --- | --- |
| `Url` | `null` | WebSocket 地址，必须以 `ws://` 或 `wss://` 开头 |
| `AddOrigin` | `true` | 握手时是否自动附加 `Origin` 请求头 |
| `Origin` | 自动推导 | 可手动指定自定义 `Origin`；未指定时根据 `Url` 自动推导并保留非默认端口 |
| `EnableTls12` | `true` | 当使用 `wss://` 时，尝试为旧版 .NET Framework 启用 TLS 1.2 |
| `EnableConnectTimeout` | `true` | 是否开启连接超时 |
| `ConnectTimeoutSeconds` | `10` | 连接超时时间（秒） |
| `ReceiveBufferSize` | `8192` | 底层单次接收缓冲区大小（字节） |
| `MaxMessageSize` | `4194304` (4MB) | 单条完整消息最大允许字节数，`<= 0` 表示不限制 |
| `ChannelCapacity` | `1024` | 内部消费通道容量（启用背压），`<= 0` 表示无界 |
| `PreserveMessageOrder` | `true` | 是否严格按到达顺序串行执行 `Handle` 回调 |
| `MessageParser` | `null` | 基础消息解析委托：`Func<byte[], MessageParseResult>` |
| `MessageParserWithType` | `null` | 带帧类型的消息解析委托：`Func<byte[], WebSocketMessageType, MessageParseResult>`（优先于 `MessageParser`） |

---

## 构建与测试

```bash
cd SimpleCmdWebsocketNet
dotnet build SimpleCmdWebsocketNet/SimpleCmdWebsocketNet.csproj
dotnet test
```
