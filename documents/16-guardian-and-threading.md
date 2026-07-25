# Guardian、心跳、重启与线程模型

[上一章：配置与虚拟化](15-configuration-and-virtualization.md) | [返回目录](README.md) | [下一章：故障排除](17-troubleshooting.md)

`ServerGuardian` 和 `ClientGuardian` 负责连接生命周期，而 `ObjectChannel` 负责双向 RPC 消息。Guardian 不只是一个心跳定时器，它还协调环境握手、连接发布、正常断开、异常失联和客户端重启。

## 两端职责

| 组件 | 主要职责 |
|---|---|
| `ServerGuardian` | 监听 endpoint、限制客户端数量、完成环境握手、维护连接 ID、检测客户端、按策略重启客户端 |
| `ClientGuardian` | 连接服务端、完成环境握手、公开 `Channel`、检测服务端、按策略终止本进程 |
| `ObjectChannel` | 读取帧、分发 RPC/回调/事件、处理 Ping/Pong、引用操作和环境描述 |
| `GuardianEventDispatcher` | 在后台调度 Guardian 事件，隔离用户 handler 异常 |

## 标准服务端生命周期

```csharp
await using var server = TaskForker.CreateServer()
    .LoadConfig(config)
    .UseEndpoint(endpoint)
    .RegisterService<IMyService>("my.service", service)
    .Build();

server.ClientConnected += (_, clientId) =>
    Console.WriteLine($"Connected: {clientId}");

server.ClientDisconnected += (_, details) =>
    Console.WriteLine($"Disconnected: {details.ClientId}, {details.Reason}");

await server.StartAsync(cancellationToken);

try
{
    await Task.Delay(Timeout.Infinite, cancellationToken);
}
catch (OperationCanceledException)
{
}
finally
{
    await server.StopAsync();
}
```

`StartAsync` 启动 accept loop 后返回，但当前没有单独的“listener 已绑定”ready task。独立启动的客户端应使用外部就绪信号，或做有界连接重试。

## 标准客户端生命周期

```csharp
await using var client = TaskForker.CreateClient()
    .LoadConfig(config)
    .Build();

client.AutoTerminateOnLost = false;
client.Connected += (_, _) =>
    Console.WriteLine("Connected and environment-ready");
client.PeerLost += (_, reason) =>
    Console.Error.WriteLine($"Server lost: {reason}");

await client.ConnectAsync(endpoint, cancellationToken);

try
{
    await RunApplicationAsync(client, cancellationToken);
}
finally
{
    await client.StopAsync();
}
```

若调用 `client.StartAsync()`，endpoint 来自 `client.server_endpoint`。

## Ready/Ack 环境握手

底层传输连接建立后，双方不会立即发布“已连接”。每个 `ObjectChannel` 都等待三个状态：

| 状态 | 含义 |
|---|---|
| `LocalEnvironmentDescriptionSent` | 本地环境描述已经写入连接 |
| `RemoteEnvironmentReady` | 已收到并解码对端环境描述 |
| `LocalEnvironmentAcknowledged` | 对端已确认收到本地环境描述 |

消息顺序可概括为：

```text
Client                                      Server
  | -------- EnvironmentDescribe ----------> |
  | <------- EnvironmentDescribe ------------ |
  | -------- EnvironmentDescribeAck --------> |
  | <------- EnvironmentDescribeAck ---------- |
  |                                             |
  |     双方三个状态全部完成后才发布连接       |
```

只有握手完成后：

- 客户端 `ConnectAsync` 才成功返回；
- 客户端才调度 `Connected`；
- 服务端才把连接加入 `ConnectedClients`；
- 服务端才调度 `ClientConnected`；
- `RemoteRuntimePaths` 和 `GetPathConverter(clientId)` 才包含完整信息；
- 心跳监控才开始。

`guardian.environment_handshake_timeout_ms` 默认为 5000 ms。静默、无效或握手中关闭的半连接会被清理，不会作为已连接客户端发布；服务端会继续接受后续客户端。

## 心跳模型

双方都按 `HeartbeatInterval` 发送 `Ping`。`ObjectChannel` 收到 `Ping` 后发送 `Pong`；Guardian 记录最后一次 `Pong` 时间。

```text
每隔 heartbeat_interval_ms:
    发送 Ping
    检查 now - lastPong

若超过 dead_threshold_ms:
    PeerLostReason.HeartbeatTimeout
```

默认值：

```text
heartbeat_interval_ms = 1000
dead_threshold_ms      = 3000
```

也可以在 Guardian 启动前直接设置：

```csharp
server.HeartbeatInterval = TimeSpan.FromSeconds(2);
server.DeadThreshold = TimeSpan.FromSeconds(6);

client.HeartbeatInterval = TimeSpan.FromSeconds(2);
client.DeadThreshold = TimeSpan.FromSeconds(6);
```

建议保持：

```text
dead_threshold_ms > heartbeat_interval_ms
dead_threshold_ms >= 3 * heartbeat_interval_ms
```

当前实现不会为 heartbeat 和 dead threshold 自动做正值校验。不要配置为 0 或负数。

## 丢失检测矩阵

不同 transport 对“对端消失”的第一信号不同，不能把所有崩溃或强制终止都描述成固定时间内立即检测：

| 场景 | 首要检测路径 | 结果和边界 |
|---|---|---|
| 应用正常调用 `StopAsync` | `Disconnect` / `DisconnectAck` | 分类为 `GracefulDisconnect`；确认等待有界 |
| Named Pipe、UDS、TCP 连接被异常关闭 | 读结束、`Disconnected` 或 transport 异常 | 通常较快得到 `ConnectionClosed`/`TransportError`，具体时机由 OS 和 transport 决定 |
| Reliable UDP 对端消失 | 重传、会话关闭超时和 Guardian 心跳 | 无底层流 EOF，不能承诺“立即”发现 |
| Shared Memory 对端消失 | 共享区 peer 状态、ACK 等待和 Guardian 心跳 | 检测时间受 lease/ACK 和心跳配置影响 |
| 进程暂停、机器休眠、线程池长期耗尽 | `Pong` 超过 `DeadThreshold` | 通常报告 `HeartbeatTimeout` |
| 单个同步业务方法执行很久 | 读取循环仍处理 Ping/Pong | 本身不应触发心跳超时，除非同时造成全局资源枯竭 |

## 为什么单线程业务不会阻塞心跳

`ObjectChannel` 的读取循环只负责解帧。以下消息会离开读取循环，在后台任务中处理：

- `Ping`；
- `EnvironmentDescribe`；
- `Disconnect`；
- `MethodInvoke`；
- `DelegateInvoke`；
- `ServiceLookup`；
- `EventBind` / `EventUnbind`；
- `EventFire`。

因此远端正在执行一个同步、耗时的用户方法时，读取循环仍可继续接收帧和调度 Ping/Pong。嵌套双向 RPC 也不会因为“读循环正等待当前用户方法返回”而形成同一个串行等待链。

这项保证有明确边界：

- 用户代码若耗尽整个 ThreadPool，后台任务仍可能被延迟；
- 传输严重背压或操作系统挂起会影响所有消息；
- 所有写帧通过同一个发送锁保持完整和有序；
- 心跳不能修复进程级暂停、机器休眠或内核资源耗尽。

所以它避免的是通信读循环与同步业务方法的结构性死锁，不是对任意资源枯竭的绝对实时保证。

## 嵌套 RPC

典型嵌套调用：

```text
Client calls Server.Register(peer)
    Server handler reads peer.ClientName
        Server calls Client peer getter
            Client returns name
    Server returns registration result
```

方法和 delegate 调用在后台执行，因此客户端仍能处理服务端发起的嵌套调用。业务代码不应在持有自身不可重入锁时发起可能回调自己的远程调用：

```csharp
lock (_gate)
{
    // 风险：远端可能同步回调并尝试获取同一个 _gate。
    remote.Process(localPeer);
}
```

更安全的方式是先复制锁内状态，释放锁后再调用远端。

## 事件和消息顺序

事件绑定具有额外顺序保证：

- 同一个通道上的 EventBind/EventUnbind 按发送顺序排队；
- 后续 MethodInvoke/DelegateInvoke 等待此前事件绑定处理完成；
- 远端 add/remove accessor 执行后返回 `MethodResult` 或 `MethodError`；
- EventFire 按通道事件队列顺序调度。

因此刚执行 `+=` 后立即调用触发事件的方法，不会让触发调用越过订阅确认。

事件 handler 和 RPC callback 默认运行在线程池线程，不是 Avalonia、WPF、WinForms 或 MAUI 的 UI 线程。UI 应显式切回 dispatcher：

```csharp
remote.Changed += value =>
{
    Dispatcher.UIThread.Post(() =>
    {
        ViewModel.Value = value;
    });
};
```

## 同步 RPC 与 GUI

强类型代理会保留契约的同步签名：

```csharp
int sum = calculator.Add(1, 2);
```

调用本身可以正确工作，但会阻塞当前调用线程直到远端返回。GUI 应优先把契约设计为 `Task<T>` / `ValueTask<T>`。无法修改同步契约时，在后台调度：

```csharp
int sum = await Task.Run(() => calculator.Add(1, 2));
```

这不是为了让 Guardian 心跳存活，而是避免界面线程失去响应。

## PeerLostReason

| 值 | 含义 |
|---|---|
| `ConnectionClosed` | 连接意外关闭或发送失败 |
| `HeartbeatTimeout` | 连接仍未立即报错，但 Pong 超时 |
| `GracefulDisconnect` | 对端发送正常 Disconnect |
| `TransportError` | 为传输错误保留的原因值 |

服务端的 `ClientDisconnected` 同时提供 `ClientId` 和原因。`ConnectedClients` 中的 ID 是连接级标识，重连后会变化；业务身份应由自己的注册协议维护。

## 客户端失去服务端

默认：

```text
client.auto_terminate_on_lost = true
```

检测到服务端异常后，客户端：

1. 只触发一次丢失处理；
2. 取消本地 Guardian token；
3. 在独立后台线程调用 `Environment.Exit(-1)`；
4. 后台调度 `PeerLost` 事件。

因为进程终止和事件都异步排队，`AutoTerminateOnLost=true` 时不要依赖 `PeerLost` handler 完成持久化或 UI 提示。

桌面应用、测试宿主或外部 supervisor 管理的进程通常应关闭自动终止：

```csharp
client.AutoTerminateOnLost = false;
client.PeerLost += (_, reason) =>
{
    // 更新状态、取消业务任务、显示断线信息。
};
```

当前 `client.reconnect_enabled`、`client.reconnect_interval_ms`、`client.reconnect_max_attempts` 和 `guardian.enable_reconnect` 没有接入客户端重连循环。需要重连时，由应用在旧 Guardian 完全释放后创建新的 Client Guardian，并使用有界退避。

## 正常断开

客户端 `StopAsync`：

1. 停止发布连接；
2. 取消心跳；
3. 发送 `Disconnect`；
4. 最多等待 1 秒 `DisconnectAck`；
5. 清理 ObjectChannel 和连接。

服务端把它识别为 `GracefulDisconnect`，不会触发异常重启策略。

```csharp
await client.StopAsync();
```

直接杀死进程、断电或死锁无法发送 Disconnect，服务端会按 `ConnectionClosed` 或 `HeartbeatTimeout` 处理。

## 服务端重启客户端

默认：

```text
guardian.restart_client_on_loss = true
```

只有非 `GracefulDisconnect` 才进入重启流程。默认策略依赖 Launcher 配置：

```json
{
  "launcher": {
    "client_executable": "dotnet",
    "client_args": "MyProduct.Client.dll"
  },
  "guardian": {
    "restart_client_on_loss": true,
    "restart_max_attempts": 5,
    "restart_initial_delay_ms": 250,
    "restart_max_delay_ms": 5000,
    "restart_backoff_factor": 2.0,
    "restart_startup_grace_ms": 500
  }
}
```

若 `client_executable` 为空或最外层 runtime 找不到，服务端产生 `ClientRestartFailed`，不会假装重启成功。

每次尝试的延迟近似为：

```text
min(restart_max_delay_ms,
    restart_initial_delay_ms * backoff_factor^(attempt - 1))
```

替代进程启动不等于重启成功。服务端只有在满足以下条件时才发布 `ClientRestarted`：

- 出现比旧连接更新的 connection generation；
- 新连接完成环境握手；
- 新连接回答至少一次 Pong。

等待健康客户端的实际上限至少为：

```text
max(restart_startup_grace_ms,
    2 * heartbeat_interval_ms,
    dead_threshold_ms)
```

失败进程若仍在运行会被终止，然后按有界次数继续。多个重启流程通过 gate 串行化。

## 自定义重启器

容器编排器、服务管理器或自定义宿主可以覆盖进程创建：

```csharp
server.ClientRestartHandler = async (attempt, cancellationToken) =>
{
    await supervisor.StartClientAsync(attempt, cancellationToken);
    return true; // 只表示已发起启动；仍需新客户端连接并回答 Pong。
};
```

返回 `false` 表示本次未能启动替代客户端。

观察事件：

```csharp
server.ClientRestarting += (_, item) =>
    Console.WriteLine(
        $"Restart attempt {item.Attempt}, delay {item.Delay}");

server.ClientRestarted += (_, item) =>
    Console.WriteLine($"Restarted on attempt {item.Attempt}");

server.ClientRestartFailed += (_, item) =>
    Console.Error.WriteLine(
        $"Restart failed: {item.Error}, retry={item.WillRetry}");
```

若客户端完全由 systemd、Windows Service Manager、Kubernetes 或其他 supervisor 管理，应避免两套重启器竞争：

```csharp
config.Guardian.RestartClientOnLoss = false;
```

## 重启配置预检

```csharp
string? error = server.GetClientRestartConfigurationError();

if (error != null)
    Console.Error.WriteLine(error);
```

设置了 `ClientRestartHandler` 时，预检认为自定义重启已配置。否则它会创建 `ProcessSpawner` 启动计划并验证最外层可执行文件。

## Guardian 事件线程模型

Guardian 事件不是在 accept loop、心跳循环或协议读取循环中直接执行。`GuardianEventDispatcher`：

- 为每个订阅 delegate 维护自己的任务尾；
- 同一个 handler 的多次通知保持顺序；
- 不同 handler 可以并行；
- handler 异常写入标准错误，不会终止 Guardian；
- 事件调度是异步的，调用方不能假设事件在触发 API 返回前已经执行。

不要在 handler 中执行长时间阻塞工作。把事件转换为应用自己的 channel、消息队列或 UI dispatcher。

```csharp
server.ClientDisconnected += (_, details) =>
{
    _ = cleanupQueue.Writer.WriteAsync(details);
};
```

## 连接启动重试

因为服务端当前没有独立 listener-ready 信号，两个刚启动的独立进程可使用有界重试：

```csharp
static async Task ConnectWithRetryAsync(
    ClientGuardian client,
    string endpoint,
    TimeSpan timeout,
    CancellationToken cancellationToken)
{
    DateTime deadline = DateTime.UtcNow + timeout;

    while (true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            return;
        }
        catch when (DateTime.UtcNow < deadline)
        {
            // ConnectAsync 失败后会清理未发布连接；再次尝试前短暂退避。
            await Task.Delay(100, cancellationToken);
        }
    }
}
```

如果某个 transport 实例在失败后不适合再次使用，更稳妥的应用策略是每次尝试创建并释放一个新的 Client Guardian。自动客户端重连尚不是配置驱动的内置功能。

## 多客户端和连接发布

服务端以 `server.max_clients` 限制当前已发布连接数量。达到上限后 accept loop 等待已有客户端离开。

```csharp
Console.WriteLine(server.ConnectedClients.Count);
```

`max_clients` 小于 1 时运行期 accept 上限会按 1 处理；配置应始终写正整数。它还影响 Auto transport profile，详见[传输选择](14-transports.md)。

`ClientConnected` 被调度时环境描述已经完整。但事件通过后台 dispatcher 异步执行，handler 真正开始前客户端仍可能断开；调用 `GetPathConverter` 时应处理这个竞态：

```csharp
server.ClientConnected += (_, clientId) =>
{
    try
    {
        PathConverter converter = server.GetPathConverter(clientId);
        Console.WriteLine(converter.Environment.Kind);
    }
    catch (KeyNotFoundException)
    {
        // 连接在事件排队后、handler 执行前已经离开。
    }
};
```

## 停止和释放

推荐让 Guardian 拥有并释放 transport：

```csharp
await using var client = TaskForker.CreateClient().Build();
await client.ConnectAsync(endpoint);

// await using 离开作用域时调用 DisposeAsync。
```

`DisposeAsync` 会调用 `StopAsync`，再释放 transport。不要在 Guardian 仍运行时单独释放传入的 transport。

服务端停止会关闭所有当前通道。客户端会把服务端关闭视为连接丢失；若客户端不应退出，应提前设置 `AutoTerminateOnLost=false` 并由应用协调关闭顺序。

## 配置建议

开发环境：

```json
{
  "client": {
    "auto_terminate_on_lost": false
  },
  "guardian": {
    "environment_handshake_timeout_ms": 5000,
    "heartbeat_interval_ms": 1000,
    "dead_threshold_ms": 5000,
    "restart_client_on_loss": false
  }
}
```

由服务端管理客户端的生产环境：

```json
{
  "client": {
    "auto_terminate_on_lost": true
  },
  "launcher": {
    "client_executable": "dotnet",
    "client_args": "MyProduct.Client.dll"
  },
  "guardian": {
    "environment_handshake_timeout_ms": 10000,
    "heartbeat_interval_ms": 1000,
    "dead_threshold_ms": 5000,
    "restart_client_on_loss": true,
    "restart_max_attempts": 5,
    "restart_initial_delay_ms": 500,
    "restart_max_delay_ms": 10000,
    "restart_backoff_factor": 2.0,
    "restart_startup_grace_ms": 5000
  }
}
```

实际阈值应根据目标机器启动耗时、模拟器开销、系统休眠策略和负载测试调整。

## 线程与故障检查清单

- 同步远程调用是否发生在 UI 线程？
- 是否在持有不可重入本地锁时发起可能反向回调的 RPC？
- callback/event handler 是否切换到正确的线程上下文？
- 是否有代码长期占满 ThreadPool？
- `dead_threshold_ms` 是否显著大于 heartbeat interval？
- 环境握手 timeout 是否覆盖 Wine/WSL 下的启动和调度抖动？
- `AutoTerminateOnLost=true` 时是否错误依赖 PeerLost handler 完成清理？
- 服务端重启是否与外部 supervisor 冲突？
- `client_executable` 和虚拟 runtime 是否在重启前可验证？
- 正常退出是否调用 `StopAsync`，而不是直接杀进程？
- 是否误以为 reconnect 配置已经实现客户端重连？

## 实现与测试参考

- [`ServerGuardian`](../src/TaskForkerLib.Guardian/ServerGuardian.cs)
- [`ClientGuardian`](../src/TaskForkerLib.Guardian/ClientGuardian.cs)
- [`GuardianEventDispatcher`](../src/TaskForkerLib.Guardian/GuardianEventDispatcher.cs)
- [`ObjectChannel`](../src/TaskForkerLib.Remoting/ObjectChannel.cs)
- [`EnvironmentHandshakeScenarios`](../tests/TaskForkerLib.Tests/EnvironmentHandshakeScenarios.cs)
- [`GuardianRestartScenarios`](../tests/TaskForkerLib.Tests/GuardianRestartScenarios.cs)
