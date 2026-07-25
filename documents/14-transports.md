# 传输选择、平台与性能

[上一章：生命周期](13-lifetime.md) | [返回目录](README.md) | [下一章：配置与虚拟化](15-configuration-and-virtualization.md)

TaskForkerLib 的 RPC 语义不依赖某一种底层协议。服务端和客户端通过 `ITransport` 建立双向 `IConnection`，`ObjectChannel` 再在连接上承载方法、返回值、事件、委托、引用计数和 Guardian 消息。

## 内置传输总览

| `TransportType` | 平台 | 优先级 | 多客户端 | 本机 IPC | 网络栈 | 帧租约 |
|---|---|---:|---|---|---|---|
| `SharedMemory` | Windows、Linux、macOS | 120 | 否 | 是 | 否 | 是 |
| `NamedPipe` | Windows | 100 | 是 | 是 | 否 | 否 |
| `UnixDomainSocket` | Linux、macOS | 100 | 是 | 是 | 否 | 否 |
| `ReliableUdp` / `Udp` | Windows、Linux、macOS | 40 | 是 | 否 | loopback UDP | 否 |
| `TcpLoopback` | Windows、Linux、macOS | 30 | 是 | 否 | loopback TCP | 否 |

`Udp` 是 `ReliableUdp` 的枚举别名。它不是把不可靠 datagram 直接交给 RPC，而是在 loopback UDP 上实现握手、分片、确认、重传、去重和有序交付。

配置中的 transport 名称按枚举名进行大小写不敏感解析。可使用：

```text
auto
NamedPipe
UnixDomainSocket
SharedMemory
ReliableUdp
Udp
TcpLoopback
```

不要写 `tcp`、`named_pipe` 或其他未定义别名。

## 显式选择传输

服务端和客户端应选择兼容的传输，并使用完全相同的 endpoint：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint =
    "taskforker://127.0.0.1:45840/my-product";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<IMyService>("my.service", new MyService())
    .Build();

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

await server.StartAsync();
await client.ConnectAsync(endpoint);
```

显式传输适合以下情况：

- 首次排查连接问题时固定为 `TcpLoopback`；
- 必须使用指定 IPC 安全边界；
- 双方运行环境已知，且不需要协议回退；
- 需要传入自定义 `SharedMemoryOptions` 或 `ReliableUdpOptions`。

`UseTransport(ITransport)` 接受自定义实例：

```csharp
var transport = new ReliableUdpTransport(new ReliableUdpOptions
{
    MaxDatagramSize = 1200,
    RetransmitInterval = TimeSpan.FromMilliseconds(40),
    HandshakeTimeout = TimeSpan.FromSeconds(3),
});

var client = TaskForker.CreateClient()
    .UseTransport(transport)
    .Build();
```

一个 transport 实例由一个 Guardian 拥有。不要把同一个实例同时交给服务端和客户端。

## Auto 的准确行为

`TransportType.Auto` 不是在 `Build()` 时只选出一个固定协议。它创建 `AutoNegotiatingTransport`：

- 服务端为所有符合能力要求的候选同时启动 listener；
- 客户端按优先级逐个尝试；
- 单次连接尝试默认最多等待 500 ms；
- 失败候选会先释放，再尝试下一候选；
- 服务端只接受已经确认对端存在的连接；
- 多客户端 profile 会继续保留其他协议的 listener。

### 默认多客户端服务端

`server.max_clients` 默认为 64。只要它大于 1，服务端 builder 就要求候选具备 `MultiClient` 能力，因此排除单连接共享内存。

默认顺序为：

| 服务端平台 | Auto 候选顺序 |
|---|---|
| Windows | Named Pipe -> Reliable UDP -> TCP loopback |
| Linux | UDS -> Reliable UDP -> TCP loopback |
| macOS | UDS -> Reliable UDP -> TCP loopback |

这意味着“默认 Auto”不会因为共享内存优先级最高而误选一个不能并发接入多个客户端的连接。

### 单客户端服务端

把 `server.max_clients` 设为 1 后，Auto 不再要求 `MultiClient`，候选顺序变为：

| 服务端平台 | Auto 候选顺序 |
|---|---|
| Windows | Shared Memory -> Named Pipe -> Reliable UDP -> TCP loopback |
| Linux/macOS | Shared Memory -> UDS -> Reliable UDP -> TCP loopback |

```csharp
var config = new GuardConfig();
config.Server.MaxClients = 1;
config.Server.Transport = "auto";
config.Client.Transport = "auto";

await using var server = TaskForker.CreateServer()
    .LoadConfig(config)
    .RegisterService<IMyService>("my.service", service)
    .Build();

await using var client = TaskForker.CreateClient()
    .LoadConfig(config)
    .Build();
```

单客户端 Auto 在首个已确认连接选中某个协议后会关闭其他 listener。多客户端 Auto 则保留所有候选 listener，所以后续客户端即使只能使用 Reliable UDP 或 TCP，也仍可接入。

### 客户端候选

客户端 builder 的 Auto profile 不要求 `MultiClient`，会从当前平台的完整候选列表开始尝试。若服务端是默认多客户端 profile，客户端最初的 Shared Memory 尝试可能超时，然后回退到服务端实际监听的 Named Pipe、UDS、Reliable UDP 或 TCP。

在 Wine、WSL 或容器边界中，两端看到的操作系统和 IPC 命名空间可能不同。Auto 的 loopback 回退正是为了让这类组合仍有公共候选。

## 直接使用传输工厂

```csharp
using TaskForkerLib.Abstractions;
using TaskForkerLib.Transport;

var factory = TransportFactory.CreateDefault();

await using ITransport multiClient =
    factory.CreateBest();

await using ITransport singleClient =
    factory.CreateBestForSingleClient();

await using ITransport zeroCopy =
    factory.CreateBestZeroCopy();
```

三个入口含义不同：

| API | 返回语义 |
|---|---|
| `CreateBest()` | 多客户端 `AutoNegotiatingTransport` |
| `CreateBestForMultiClient()` | 与 `CreateBest()` 相同 |
| `CreateBestForSingleClient()` | 当前平台优先级最高的具体传输，通常是 Shared Memory |
| `CreateBestZeroCopy()` | 具备 `ZeroCopyLeases` 的具体传输，当前为 Shared Memory |

`factory.Create(TransportType.Auto)` 走多客户端 profile。客户端 builder 对 `Auto` 有单独处理，不等同于直接调用这个工厂入口。

### 限定候选和能力

```csharp
var options = new TransportSelectionOptions
{
    RequiredCapabilities =
        TransportCapabilities.Bidirectional |
        TransportCapabilities.Reliable |
        TransportCapabilities.Ordered,
    RequireMultiClient = true,
    AllowedTransports =
    [
        TransportType.NamedPipe,
        TransportType.UnixDomainSocket,
        TransportType.ReliableUdp,
        TransportType.TcpLoopback,
    ],
    ConnectionAttemptTimeout = TimeSpan.FromSeconds(1),
};

ITransport auto = factory.CreateAuto(options);
```

把自定义 Auto 交给 builder：

```csharp
var server = TaskForker.CreateServer()
    .UseTransport(factory.CreateAuto(options))
    .UseEndpoint(endpoint)
    .Build();
```

服务端和客户端仍需要各自创建一个 transport 实例。`AllowedTransports` 是 allow-list，不会改变候选优先级。

只需要客户端按顺序回退、而不需要 Auto listener 时，可使用：

```csharp
await using TransportConnection selected =
    await factory.ConnectBestAsync(endpoint, options, cancellationToken);

Console.WriteLine(selected.TransportType);
IConnection connection = selected.Connection;
```

释放 `TransportConnection` 会同时释放连接和拥有它的 transport。

## Endpoint 规则

Auto 模式推荐使用稳定的绝对 URI：

```text
taskforker://localhost/product-name
taskforker://127.0.0.1:45840/product-name
```

两端必须使用完全相同的字符串。不同 endpoint 会导出不同的管道名、socket 文件、共享内存文件或默认端口。

### Named Pipe

`taskforker://localhost/my/service` 映射为类似：

```text
localhost.my.service
```

Named Pipe 仅在 Windows 工厂中可用。

### Unix Domain Socket

显式选择 UDS 时可指定绝对 socket 路径：

```text
unix:///tmp/my-product.sock
```

其他 URI 会根据完整 endpoint 的稳定哈希，在临时目录生成：

```text
taskforker-<stable-id>.sock
```

进程用户必须对临时目录或显式路径具有创建、连接和删除权限。

### Shared Memory

共享内存使用临时目录中的文件后备 MMF：

```text
taskforker-<stable-id>.shm
```

两端必须看到同一个文件系统路径和内容。容器、Wine 或 WSL 的临时目录不一定指向同一宿主位置，因此不能假定跨环境共享内存一定可见。

### Reliable UDP 和 TCP

指定端口时使用 URI 中的端口。未指定端口时，两者都根据 endpoint 稳定导出 `40000` 到 `59999` 范围内的 loopback 端口。

Reliable UDP 只接受 `localhost` 或 loopback IP。TCP listener 也只绑定 loopback；这些实现不是远程主机网络传输。

并行启动多个应用实例或测试时，为每组分配不同 endpoint，避免共享文件、socket 或端口冲突。

## 安全边界

所有内置传输都定位为本机通信，但“本机”不等于“已认证”：

- 没有内置客户端身份认证或方法级授权；
- 没有 TLS、payload 加密或完整性密钥；
- endpoint、管道名、socket 路径和稳定端口都不是密码；
- RemoteInvoker 的构造和非公开反射能力只适合互信进程；
- 不应通过端口转发、代理或容器暴露把 loopback 传输当作安全的远程网络协议。

需要隔离时，应使用操作系统账号和目录/IPC 权限限制可连接进程，在业务契约中完成身份与能力校验，或实现带认证和加密的自定义 `ITransport`。只注册调用方确实需要的服务，不要把任意对象句柄或任意类型构造入口暴露给不可信对端。

## Shared Memory 语义

共享内存由两个固定的单向区域组成，每个区域 1 MiB。它不声明 `MultiClient`，同一 endpoint 同一时刻只适合一对进程。

默认参数：

```csharp
var options = new SharedMemoryOptions
{
    PollInterval = TimeSpan.FromMilliseconds(1),
    HandshakeTimeout = TimeSpan.FromSeconds(5),
    AcknowledgementTimeout = TimeSpan.FromSeconds(5),
    HeartbeatInterval = TimeSpan.FromMilliseconds(100),
    PeerTimeout = TimeSpan.FromSeconds(2),
    LeaseDisposeTimeout = TimeSpan.FromMilliseconds(250),
};
```

约束：

- `PeerTimeout` 必须大于 `HeartbeatInterval`；
- 单个租约或完整帧不能超过区域数据容量；
- 写端在发布下一帧前等待上一帧 ACK；
- 读租约在 `DisposeAsync()` 时确认消费；
- 泄漏租约、对端退出和 ACK 超时都采用有界等待；
- 同一连接的 Pipe 兼容模式和 lease 模式互斥。

## 零拷贝的准确边界

Shared Memory 连接实现 `IFrameLeaseConnection`。`ObjectChannel` 检测到该能力后：

1. 在映射内存中直接取得完整帧写租约；
2. 把协议头和 payload 写入租约；
3. `CommitAsync()` 后发布；
4. 对端直接在完整帧读租约上解析；
5. 释放读租约时发送 ACK。

因此省去了“共享映射区 -> 通用 Pipe 缓冲区”的中间帧复制。但以下部分仍可能复制或分配：

- MemoryPack 或其他对象序列化；
- 为后台并发处理保存 payload；
- 代理参数和返回对象的物化；
- 应用代码把 `Memory<T>` 转成数组；
- 加密、压缩或业务转换。

正确表述是“共享内存 frame lease 路径避免额外帧复制”，不是“所有 RPC 全链路绝对零拷贝”。

### 原始租约 API

不使用 Guardian/ObjectChannel、只传原始数据时，可以直接操作 `ISharedMemoryLeaseConnection`：

```csharp
await using var serverTransport = new SharedMemoryTransport();
await using var clientTransport = new SharedMemoryTransport();

const string endpoint = "taskforker://localhost/raw-lease";
var accept = serverTransport.ListenAsync(endpoint).AsTask();

await using IConnection clientConnection =
    await clientTransport.ConnectAsync(endpoint);
await using IConnection serverConnection = await accept;

var writer = (ISharedMemoryLeaseConnection)clientConnection;
var reader = (ISharedMemoryLeaseConnection)serverConnection;

byte[] payload = [1, 2, 3, 4];

await using (SharedMemoryWriteLease lease =
    await writer.AcquireWriteLeaseAsync(payload.Length))
{
    payload.AsSpan().CopyTo(lease.Memory.Span);
    await lease.CommitAsync();
}

await using (SharedMemoryReadLease lease =
    await reader.AcquireReadLeaseAsync())
{
    Console.WriteLine(string.Join(",", lease.Memory.ToArray()));
}
```

不要在一个已经由 `ObjectChannel` 使用的连接上插入自定义原始租约；协议帧和业务原始帧没有额外复用标记。

## Reliable UDP 语义

默认参数：

```csharp
var options = new ReliableUdpOptions
{
    MaxDatagramSize = 1200,
    MaxMessageSize = 16 * 1024 * 1024,
    AcceptBacklog = 128,
    MaxPendingHandshakes = 256,
    MaxPendingReassemblies = 128,
    MaxBufferedReceiveBytes = 32 * 1024 * 1024,
    RetransmitInterval = TimeSpan.FromMilliseconds(50),
    HandshakeTimeout = TimeSpan.FromSeconds(5),
    SendTimeout = TimeSpan.FromSeconds(5),
    CloseTimeout = TimeSpan.FromMilliseconds(500),
};
```

它提供给上层的是可靠、有序的字节流语义。大消息会按保守 MTU 分片；丢包会重传；重复包不会重复交付。缓冲区和握手数量都有上限，避免无界增长。

若应用只在同一机器通信，Reliable UDP 通常是 IPC 不可用时比 TCP 优先的回退项。它仍经过内核网络栈，不是共享内存。

## 跨 Wine、WSL 和容器

固定 IPC 是否可用取决于两端是否共享同一命名空间：

- 原生 Windows 服务端与 Wine 客户端不应假定 Named Pipe 一定互通；
- Windows 服务端与 WSL 客户端通常不共享 UDS 路径；
- 两侧临时目录不同会使共享内存文件不可见；
- loopback 是否跨容器可见取决于容器网络配置；
- Wine/WSL 的常见本机组合可让 Auto 最终回退到 Reliable UDP 或 TCP。

生产部署应在目标组合上运行真实双进程 smoke test，不要只根据 `IsSupportedOnCurrentPlatform` 判断命名空间一定互通。

## 性能选择建议

| 需求 | 建议 |
|---|---|
| 多客户端 Windows 本机服务 | Auto 或 Named Pipe |
| 多客户端 Linux/macOS 本机服务 | Auto 或 UDS |
| 单客户端、大量高频帧 | `max_clients=1` 的 Auto，或显式 Shared Memory |
| 跨 Wine/WSL 边界 | Auto；必要时固定 TCP loopback |
| 需要确定端口和易诊断性 | TCP loopback |
| IPC 不可用但希望 UDP 回退 | Reliable UDP |
| 需要原始共享内存租约 | 直接使用 `ISharedMemoryLeaseConnection` |

不要只按单次微基准选协议。还要同时验证：

- 客户端数量；
- payload 大小分布；
- 回调和事件频率；
- 外部模拟器或容器边界；
- 故障恢复和资源释放；
- 目标机器的权限和临时目录策略。

## 释放和诊断

Guardian 的 `DisposeAsync()` 会释放其 transport。直接使用工厂时，也必须释放 transport 和 connection：

```csharp
await using ITransport transport =
    TransportFactory.CreateDefault().Create(TransportType.TcpLoopback);

await using IConnection connection =
    await transport.ConnectAsync(endpoint);
```

设置以下环境变量可输出 `ObjectChannel` 每个协议帧的发送和接收记录：

```text
TASKFORKER_TRACE_PROTOCOL=1
```

该日志可能很密集，只应在诊断期间开启。

## 实现与测试参考

- [`TransportFactory`](../src/TaskForkerLib.Transport/TransportFactory.cs)
- [`AutoNegotiatingTransport`](../src/TaskForkerLib.Transport/AutoNegotiatingTransport.cs)
- [`SharedMemoryTransport`](../src/TaskForkerLib.Transport/Transports/SharedMemoryTransport.cs)
- [`ReliableUdpTransport`](../src/TaskForkerLib.Transport/Transports/ReliableUdpTransport.cs)
- [`GuardianTransportCompletionScenarios`](../tests/TaskForkerLib.Tests/GuardianTransportCompletionScenarios.cs)
