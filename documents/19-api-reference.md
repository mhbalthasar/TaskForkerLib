# 公共 API 速查

[上一章：常见任务速查](18-recipes.md) | [返回目录](README.md) | [下一章：示例场景与验收](20-example-scenarios.md)

本章按命名空间汇总当前源码中的主要公共 API、默认值和使用约束。它用于查找入口和确认所有权，不替代前面章节中的完整工作流。签名中的可选参数和泛型约束以当前 `net8.0` 实现为准。

## 命名空间总览

| 命名空间 | 用途 |
|---|---|
| `TaskForkerLib` | 服务端、客户端和 Launcher 的顶层创建入口 |
| `TaskForkerLib.Abstractions` | 句柄、Guardian、连接、transport 和序列化抽象 |
| `TaskForkerLib.Configuration` | JSON/XML 配置对象与发现加载 |
| `TaskForkerLib.Guardian` | 服务端和客户端连接生命周期、心跳和重启 |
| `TaskForkerLib.Remoting` | ObjectChannel、接口代理、远程句柄、DummyObject 和 RemoteInvoker |
| `TaskForkerLib.Protocol` | 快照分类、MemoryPack 序列化和协议帧 |
| `TaskForkerLib.Launcher` | Wine、WSL、Box64、Box86 启动与路径转换 |
| `TaskForkerLib.Transport` | 自动协商及具体通信 transport |

应用通常只需要引用顶层库，并使用以下命名空间：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;
```

虚拟化、配置或自定义传输场景再增加对应命名空间。

## `TaskForkerLib`

### `TaskForker`

```csharp
public static TaskForkerServerBuilder CreateServer();
public static TaskForkerClientBuilder CreateClient();
public static LauncherHost CreateLauncher(string? configPath = null);
public static LauncherHost CreateLauncher(GuardConfig config);
```

`CreateLauncher(null)` 使用 `ConfigLoader.LoadOrDefault()` 的发现规则。显式传入 `GuardConfig` 时直接使用该对象。

### `TaskForkerServerBuilder`

| 成员 | 作用与约束 |
|---|---|
| `UseTransport(ITransport transport)` | 使用调用方创建的实例；构建出的 Guardian 最终拥有并释放它 |
| `UseTransport(TransportType type)` | 由默认 `TransportFactory` 创建；`Auto` 延迟到 `Build()` 选择 |
| `LoadConfig(string path)` | 读取 JSON 或 XML 配置 |
| `LoadConfig(GuardConfig config)` | 使用内存配置对象 |
| `UseEndpoint(string endpoint)` | 覆盖 `server.endpoint` |
| `WithSerializer(FastSerializer serializer)` | 指定协议序列化器；额外快照类型仍须注册到双方进程的 `TypeClassifier.Default`，见下方说明 |
| `RegisterService<T>(string name, T instance) where T : class` | 在本地对象管理器注册命名服务 |
| `ServerGuardian Build()` | 创建但不启动服务端 Guardian |

最小生命周期：

```csharp
await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<ICalculator>("calculator", implementation)
    .Build();

await server.StartAsync();
```

### `TaskForkerClientBuilder`

| 成员 | 作用与约束 |
|---|---|
| `UseTransport(ITransport transport)` | 使用并转移 transport 所有权给 Guardian |
| `UseTransport(TransportType type)` | 由默认工厂创建；支持 `Auto` |
| `LoadConfig(string path)` | 读取配置文件 |
| `LoadConfig(GuardConfig config)` | 使用内存配置 |
| `WithSerializer(FastSerializer serializer)` | 指定协议序列化器；不会把 serializer 内部 classifier 独立注入 `ObjectChannel` |
| `ClientGuardian Build()` | 创建但不连接客户端 Guardian |

客户端 builder 没有 `UseEndpoint`。可调用 `client.ConnectAsync(endpoint)` 显式连接，或调用 `StartAsync()` 使用 `client.server_endpoint`。

两个 builder 当前都只把 `FastSerializer` 传给 Guardian；Guardian 创建 `ObjectChannel` 时没有另传自定义 `TypeClassifier`。因此仅使用 `new FastSerializer(customClassifier)` 不能完整改变通道分类规则。额外 `AddSnapshotType` 应在双方创建 Guardian 前注册到各自的 `TypeClassifier.Default`；需要真正独立 classifier 的高级宿主应手工构造 `new ObjectChannel(connection, manager, new FastSerializer(classifier), classifier)`，确保两处使用同一实例。

## `TaskForkerLib.Abstractions`

### 远程句柄和代理

| 类型 | 主要成员 | 关键约束 |
|---|---|---|
| `RemoteHandleId` | `Value`、`None`、`Registry`、`IsNone`、`IsRegistry`、`New()` | `None` 为 0；`Registry` 为 1，供协议级远程构造使用；普通对象句柄由 `New()` 创建 |
| `RemoteByValueAttribute` | 无成员 | 显式声明不可变快照契约；类型仍必须被双方序列化器支持 |
| `IRemoteProxy` | `HandleId`、`InterfaceType`、`IsDisposed`、`Dispose()`、`DisposeAsync()` | 接口代理、`DummyObject` 和 `RemoteObjectReference` 均可通过它检查和释放 |

`RemoteHandleId` 是值类型，可以比较和作为字典键。句柄只在所属连接和对象管理生命周期内有意义，不应持久化后跨会话复用。

### `IRemoteObjectManager`

```csharp
RemoteHandleId Register(object instance);
RemoteHandleId Register(string name, object instance);
bool TryGetHandle(object instance, out RemoteHandleId handle);
object? Resolve(RemoteHandleId handle);
T Resolve<T>(RemoteHandleId handle) where T : class;
bool Unregister(RemoteHandleId handle);
bool Unregister(object instance);
RemoteHandleId RegisterService<T>(string name, T instance) where T : class;
T? GetService<T>(string name) where T : class;
bool TryGetServiceHandle(string name, out RemoteHandleId handle);
```

具体 `RemoteObjectManager` 还公开引用计数和诊断 API，见本章 Remoting 部分。

### Guardian 抽象

`IGuardian : IAsyncDisposable`：

```csharp
bool IsRunning { get; }
TimeSpan HeartbeatInterval { get; set; }
TimeSpan DeadThreshold { get; set; }
event EventHandler<PeerLostReason>? PeerLost;
ValueTask StartAsync(CancellationToken ct = default);
ValueTask StopAsync();
```

`IServerGuardian` 增加：

```csharp
string Endpoint { get; }
IReadOnlyCollection<string> ConnectedClients { get; }
bool RestartClientOnLoss { get; set; }
event EventHandler<string>? ClientConnected;
event EventHandler<(string ClientId, PeerLostReason Reason)>? ClientDisconnected;
event EventHandler<(string Name, RemoteHandleId Handle)>? ServiceRegistered;
event EventHandler<ClientRestartEvent>? ClientRestarting;
event EventHandler<ClientRestartEvent>? ClientRestarted;
event EventHandler<ClientRestartEvent>? ClientRestartFailed;
```

`IClientGuardian` 增加：

```csharp
string ServerEndpoint { get; }
bool AutoTerminateOnLost { get; set; }
event EventHandler? Connected;
ValueTask ConnectAsync(string endpoint, CancellationToken ct = default);
```

| 类型 | 值或字段 |
|---|---|
| `PeerLostReason` | `ConnectionClosed`、`HeartbeatTimeout`、`GracefulDisconnect`、`TransportError` |
| `ClientRestartEvent` | `ClientId`、`Attempt`、`Delay`、`WillRetry`、`Error` |

### Transport 和连接抽象

`ITransport : IAsyncDisposable`：

```csharp
string Name { get; }
TransportType TransportType { get; }
bool IsSupported { get; }
ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default);
ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default);
```

`ITransportFactory`：

```csharp
TransportType TransportType { get; }
int Priority { get; }
bool IsSupportedOnCurrentPlatform { get; }
TransportCapabilities Capabilities { get; }
ITransport Create();
```

`IConnection : IAsyncDisposable`：

```csharp
string ConnectionId { get; }
PipeReader Input { get; }
PipeWriter Output { get; }
bool IsConnected { get; }
event EventHandler<string>? Disconnected;
ValueTask FlushAsync(CancellationToken ct = default);
```

可选能力：

| 接口 | 用途 |
|---|---|
| `IPeerPresenceConnection` | listener 可先创建连接，再等待真实 peer 出现；共享内存使用它 |
| `IFrameLeaseConnection` | 直接租用完整协议帧内存，绕过兼容 Pipe 拷贝 |
| `IFrameWriteLease` | `Memory` 和 `CommitAsync()`；提交或释放后内存失效 |
| `IFrameReadLease` | `Memory`、`Sequence`；释放后内存失效 |

完整 frame lease 契约：

```csharp
interface IFrameLeaseConnection
{
    int MaximumFrameLength { get; }
    ValueTask<IFrameWriteLease> AcquireFrameWriteLeaseAsync(
        int length,
        CancellationToken cancellationToken = default);
    ValueTask<IFrameReadLease> AcquireFrameReadLeaseAsync(
        CancellationToken cancellationToken = default);
}

interface IFrameWriteLease : IAsyncDisposable
{
    Memory<byte> Memory { get; }
    ValueTask CommitAsync();
}

interface IFrameReadLease : IAsyncDisposable
{
    ReadOnlyMemory<byte> Memory { get; }
    int Sequence { get; }
}
```

写入内存在 `CommitAsync()` 或 lease 释放前有效；读取内存在 read lease 释放前有效。`MaximumFrameLength` 是包含协议 header 和 payload 的完整帧上限。

`TransportType`：

```text
Auto, NamedPipe, UnixDomainSocket, TcpLoopback,
SharedMemory, ReliableUdp, Udp
```

`Udp` 是 `ReliableUdp` 的枚举别名。

`TransportCapabilities` 是 flags 枚举：

```text
Bidirectional, Reliable, Ordered, LocalMachine, MultiClient,
InterProcessCommunication, SharedMemory, ZeroCopyLeases,
Datagram, Network
```

### 序列化和低层消息抽象

| 类型 | 主要用途 |
|---|---|
| `IMessageSerializer` | `Serialize<T>`、`Deserialize<T>`、运行时类型反序列化、简单类型判断和直接序列化尝试 |
| `MessageType` | Ping/Pong、断开、对象、方法、字段、事件、delegate、服务和环境握手消息编号 |
| `MessageHeader` | `Type`、`MessageId`、`PayloadLength` |

这些是协议扩展入口。普通应用不应自行发送内部 `MessageType`，除非同时维护与当前 `ObjectChannel` 一致的状态机。

## `TaskForkerLib.Configuration`

### `GuardConfig`

```csharp
ServerConfig Server { get; set; }
ClientConfig Client { get; set; }
LauncherConfig Launcher { get; set; }
GuardianConfig Guardian { get; set; }
RemotingConfig Remoting { get; set; }

static GuardConfig Load(string jsonPath);
void Save(string jsonPath);
```

`Save` 始终写 JSON。`Load` 会根据文件第一个非空白字符判断 XML 或 JSON。

### 配置字段和默认值

`ServerConfig`：

| JSON 字段 | CLR 属性 | 默认值 |
|---|---|---|
| `endpoint` | `Endpoint` | `taskforker://localhost/default` |
| `transport` | `Transport` | `auto` |
| `max_clients` | `MaxClients` | `64` |
| `runtime_paths` | `RuntimePaths` | 空字典，键不区分大小写 |

`ClientConfig`：

| JSON 字段 | CLR 属性 | 默认值 |
|---|---|---|
| `server_endpoint` | `ServerEndpoint` | `taskforker://localhost/default` |
| `transport` | `Transport` | `auto` |
| `needs_windows_vm` | `NeedsWindowsVm` | `false` |
| `needs_linux_vm` | `NeedsLinuxVm` | `false` |
| `needs_x64_vm` | `NeedsX64Vm` | `false` |
| `needs_x86_vm` | `NeedsX86Vm` | `false` |
| `auto_terminate_on_lost` | `AutoTerminateOnLost` | `true` |
| `reconnect_enabled` | `ReconnectEnabled` | `false` |
| `reconnect_interval_ms` | `ReconnectIntervalMs` | `3000` |
| `reconnect_max_attempts` | `ReconnectMaxAttempts` | `5` |

`LauncherConfig`：

| JSON 字段 | CLR 属性 | 默认值 |
|---|---|---|
| `wine_path` | `WinePath` | 空字符串 |
| `wine_arch` | `WineArch` | `win64` |
| `wine_prefix` | `WinePrefix` | 空字符串 |
| `wsl_path` | `WslPath` | 空字符串 |
| `wsl_distribution` | `WslDistribution` | 空字符串 |
| `box64_path` | `Box64Path` | 空字符串 |
| `box86_path` | `Box86Path` | 空字符串 |
| `box64_args` | `Box64Args` | 空字符串 |
| `host_root` | `HostRoot` | 空字符串 |
| `guest_root` | `GuestRoot` | 空字符串 |
| `client_executable` | `ClientExecutable` | 空字符串 |
| `client_args` | `ClientArgs` | 空字符串 |
| `env_vars` | `EnvVars` | 包含 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` |
| `server_runtime_paths` | `ServerRuntimePaths` | 空字典，键不区分大小写 |

`GuardianConfig`：

| JSON 字段 | CLR 属性 | 默认值 |
|---|---|---:|
| `environment_handshake_timeout_ms` | `EnvironmentHandshakeTimeoutMs` | 5000 |
| `heartbeat_interval_ms` | `HeartbeatIntervalMs` | 1000 |
| `dead_threshold_ms` | `DeadThresholdMs` | 3000 |
| `enable_reconnect` | `EnableReconnect` | false |
| `restart_client_on_loss` | `RestartClientOnLoss` | true |
| `restart_max_attempts` | `RestartMaxAttempts` | 5 |
| `restart_initial_delay_ms` | `RestartInitialDelayMs` | 250 |
| `restart_max_delay_ms` | `RestartMaxDelayMs` | 5000 |
| `restart_backoff_factor` | `RestartBackoffFactor` | 2.0 |
| `restart_startup_grace_ms` | `RestartStartupGraceMs` | 500 |

`RemotingConfig`：

| JSON 字段 | CLR 属性 | 默认值 |
|---|---|---|
| `known_simple_types` | `KnownSimpleTypes` | 空列表 |
| `proxy_cache_enabled` | `ProxyCacheEnabled` | `true` |
| `max_in_flight_calls` | `MaxInFlightCalls` | `1024` |

当前实现注意事项：

- `ClientConfig.ReconnectEnabled`、`ReconnectIntervalMs`、`ReconnectMaxAttempts` 和 `GuardianConfig.EnableReconnect` 尚未接入自动重连；
- `RemotingConfig` 三个字段会被 JSON 加载和公开，但尚未被 builder、Guardian 或 ObjectChannel 自动消费；
- 当前 XML 映射覆盖 server、client、launcher 和 guardian，未映射 `remoting`；需要这些字段时使用 JSON 或在代码中显式配置。

### `ConfigLoader`

```csharp
GuardConfig Load(string? path = null);
static GuardConfig LoadFile(string path);
static GuardConfig LoadOrDefault(string? path = null);
```

发现候选包括工作目录和应用基目录中的 `.config`、`taskforker.config`、`TaskForkerLib.config`、`taskforker.json`、`config.json`，以及入口程序集名称对应的 `.config`。同一目录的其他 `*.config` 也会按名称排序后尝试。

## `TaskForkerLib.Guardian`

### `ClientGuardian`

构造函数：

```csharp
ClientGuardian(
    ITransport transport,
    RemoteObjectManager localManager,
    FastSerializer? serializer = null,
    GuardConfig? config = null)
```

| 成员 | 含义 |
|---|---|
| `ServerEndpoint` | 当前连接目标；`ConnectAsync` 时设置 |
| `IsRunning` | Guardian token 尚未取消 |
| `AutoTerminateOnLost` | 默认由配置决定，默认 `true` |
| `ProcessTerminator` | 默认 `Environment.Exit`；测试宿主可替换 |
| `HeartbeatInterval` / `DeadThreshold` | 心跳周期和失联阈值 |
| `EnvironmentHandshakeTimeout` | 必须大于 0；默认 5 秒 |
| `Channel` | 连接成功后提供 `ObjectChannel`，未连接时为 `null` |
| `LocalManager` | 当前客户端导出本地对象的管理器 |
| `PathConverter` | 当前客户端进程自身虚拟环境的路径转换器 |
| `RemoteRuntimePaths` | 服务端在环境握手中发布的运行时路径 |
| `Connected` | 环境握手完成后异步调度 |
| `PeerLost` | 服务端失联后异步调度 |

生命周期方法：

```csharp
ValueTask ConnectAsync(string endpoint, CancellationToken ct = default);
ValueTask StartAsync(CancellationToken ct = default);
ValueTask StopAsync();
ValueTask DisposeAsync();
```

`StartAsync` 使用配置中的 `Client.ServerEndpoint`。`DisposeAsync` 会停止通道并释放传入的 transport。

### `ServerGuardian`

构造函数：

```csharp
ServerGuardian(
    ITransport transport,
    RemoteObjectManager localManager,
    FastSerializer? serializer = null,
    GuardConfig? config = null)
```

| 成员 | 含义 |
|---|---|
| `Endpoint { get; set; }` | 具体类允许设置；`IServerGuardian` 只暴露 getter |
| `ConnectedClients` | 已完成环境握手的连接 ID 快照 |
| `HeartbeatInterval` / `DeadThreshold` | 心跳设置 |
| `EnvironmentHandshakeTimeout` | 必须大于 0 |
| `RestartClientOnLoss` | 非正常断开时是否启动重启流程 |
| `ClientRestartHandler` | 自定义替代进程启动器；返回值仅表示已发起启动 |
| `RemoteManager` | 当前实现公开的简化管理器，未连接到各客户端 `ObjectChannel`；不能用它主动调用客户端 |
| `GetPathConverter(string clientId)` | 获取指定客户端环境的路径转换器；未知 ID 抛 `KeyNotFoundException` |
| `GetClientRestartConfigurationError()` | 返回 `null` 表示重启配置可创建启动计划 |

事件：

```text
PeerLost
ClientConnected
ClientDisconnected
ServiceRegistered
ClientRestarting
ClientRestarted
ClientRestartFailed
```

生命周期方法为 `StartAsync`、`StopAsync` 和 `DisposeAsync`。`StartAsync` 启动 accept loop 后返回；`DisposeAsync` 最终释放 transport。

### `GuardianBase`

`GuardianBase` 是基于单个 `IConnection` 的抽象基类，提供 `IsRunning`、心跳属性、`PeerLost`、`StartAsync`、`StopAsync` 和 `DisposeAsync`。顶层 builder 创建的是 `ClientGuardian` / `ServerGuardian`，普通应用通常不直接继承它。

## `TaskForkerLib.Remoting`

### `ObjectChannel`

构造函数：

```csharp
ObjectChannel(
    IConnection connection,
    RemoteObjectManager localManager,
    FastSerializer? serializer = null,
    TypeClassifier? classifier = null)
```

核心属性和事件：

| 成员 | 含义 |
|---|---|
| `LocalManager` | 当前进程拥有的对象和服务 |
| `RemoteManager` | 当前公开但未被通道逻辑用作对端目录的独立 manager；不要用它解析或调用对端对象 |
| `ProxyGenerator` | 接口代理创建入口 |
| `RemoteEnvironment` | 环境握手得到的对端环境 |
| `RemotePathConverter` | 基于 `RemoteEnvironment` 的路径转换器 |
| `RemoteRequestedDisconnect` | 对端是否发送过正常 Disconnect |
| `RemoteEnvironmentReady` | 对端环境已接收任务 |
| `LocalEnvironmentDescriptionSent` | 本地环境描述已发送任务 |
| `LocalEnvironmentAcknowledged` | 对端确认本地环境任务 |
| `LocalEventFired` | 收到事件帧后的通用通知 |
| `PongReceived` | 收到 Pong |
| `Closed` | 读循环结束；参数为可能的异常 |

常用方法：

```csharp
void StartReading();

ValueTask<VirtualEnvironmentInfo> WaitRemoteEnvironmentAsync(
    CancellationToken cancellationToken = default);

void SetLocalEnvironment(VirtualEnvironmentInfo environment);

ValueTask<RemoteHandleId?> LookupServiceAsync(string name);
ValueTask RetainRemoteAsync(RemoteHandleId handle);
ValueTask ReleaseRemoteAsync(RemoteHandleId handle);

ValueTask BindEventAsync(
    RemoteHandleId handleId,
    string eventName,
    Delegate handler,
    BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags);

ValueTask UnbindEventAsync(
    RemoteHandleId handleId,
    string eventName,
    Delegate handler,
    BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags);

ValueTask<bool> DisconnectAsync(
    TimeSpan timeout,
    CancellationToken cancellationToken = default);

ValueTask<bool> DisconnectAsync(
    CancellationToken cancellationToken = default);

ValueTask DisposeAsync();
```

`DisconnectAsync` 返回 `true` 表示在等待期限内收到对端 `DisconnectAck`，返回 `false` 表示确认超时；不带 `TimeSpan` 的重载默认等待 1 秒。无论返回值如何，调用方之后仍应停止并释放 channel 或其所属 Guardian。

Guardian 会自动调用 `StartReading()`。直接构造 `ObjectChannel` 时必须在等待响应或环境握手前调用一次；重复调用无效。

高级方法：

```csharp
ValueTask<object?> InvokeRemoteMethodAsync(...);
object? InvokeRemoteDelegateForReturn(...);
void BindEvent(...);
void UnbindEvent(...);
void BindDelegate(...);
ValueTask SendAsync(MessageType type, uint msgId, byte[] payload, CancellationToken ct);
```

这些成员服务于代理和反射层。普通应用优先使用接口代理、`DummyObject` 或 `RemoteInvoker`。`BindEvent` / `UnbindEvent` 是 fire-and-forget 包装，要求确认结果时使用异步版本。

### `ProxyGenerator`

```csharp
ProxyGenerator(
    RemoteObjectManager objectManager,
    ObjectChannel objectChannel,
    FastSerializer? serializer = null,
    TypeClassifier? classifier = null);

T CreateProxy<T>(RemoteHandleId handle) where T : class;
T CreateProxy<T>(RemoteHandleId handle, bool retain) where T : class;
void BindEvent(RemoteHandleId handleId, string eventName, Delegate handler);
void UnbindEvent(RemoteHandleId handleId, string eventName, Delegate handler);
object? RemoteFieldAccess(
    RemoteHandleId handleId,
    string fieldName,
    bool isGet,
    object? value,
    Type fieldType);
ValueTask<object?> InvokeRemoteMethodAsync(
    RemoteHandleId handleId,
    string methodName,
    RemoteCallArgument[] args,
    Type returnType,
    Type[]? parameterTypes = null,
    object?[]? argumentValues = null,
    Type[]? genericTypeArguments = null);
bool IsProxyType(Type type);
static void ClearCache();
```

`T` 必须是接口。默认重载会为句柄取得一份远程引用；使用后把代理转换为 `IRemoteProxy` 并释放。

`retain: false` 只用于协议已经把一份引用所有权转移给当前调用方的内部或高级场景。普通应用不要用它绕过 retain，否则容易提前释放或重复释放。

`RemoteFieldAccess` 和 `InvokeRemoteMethodAsync` 是供自定义代理或协议扩展使用的低层入口；调用方需要自行准备字段类型或已经编码的 `RemoteCallArgument[]`。普通业务使用 `RemoteInvoker` 的字段、属性和方法 API，可以获得参数序列化、重载选择及本地/远程路径适配。

### `RemoteObjectManager`

构造函数：

```csharp
RemoteObjectManager(
    FastSerializer? serializer = null,
    RemoteObjectDisposalPolicy disposalPolicy =
        RemoteObjectDisposalPolicy.DisposeOnFinalRelease)
```

`RemoteObjectDisposalPolicy`：

| 值 | 行为 |
|---|---|
| `Never` | 注销对象时不调用其 `Dispose` / `DisposeAsync` |
| `DisposeOnFinalRelease` | 最终释放或注销后处置对象，默认值 |

主要成员：

```csharp
RemoteObjectDisposalPolicy DisposalPolicy { get; }

RemoteHandleId Register(object instance);
RemoteHandleId Register(string name, object instance);
RemoteHandleId RegisterService<T>(string name, T instance) where T : class;

bool TryGetHandle(object instance, out RemoteHandleId handle);
object? Resolve(RemoteHandleId handle);
T Resolve<T>(RemoteHandleId handle) where T : class;

bool Unregister(RemoteHandleId handle);
ValueTask<bool> UnregisterAsync(RemoteHandleId handle);
bool Unregister(object instance);

T? GetService<T>(string name) where T : class;
bool TryGetServiceHandle(string name, out RemoteHandleId handle);

void TrackRemoteProxy(RemoteHandleId handle, Type interfaceType);
Type? GetRemoteProxyType(RemoteHandleId handle);
bool IsLocalObject(RemoteHandleId handle);

int Retain(RemoteHandleId handle);
int Release(RemoteHandleId handle);
ValueTask<int> ReleaseAsync(RemoteHandleId handle);
int GetReferenceCount(RemoteHandleId handle);

void Clear();
IReadOnlyCollection<RemoteHandleId> AllLocalHandles { get; }
IReadOnlyDictionary<string, RemoteHandleId> RegisteredServices { get; }
```

同一个对象按引用身份复用句柄。瞬态对象引用计数归零时注销；命名服务不会因引用计数归零自动注销。`Clear()` 会清除包括服务在内的全部注册，并按处置策略处理对象。

### `DummyObject`

构造和所有权：

```csharp
DummyObject(ObjectChannel channel, RemoteHandleId handleId);

RemoteHandleId HandleId { get; }
Type InterfaceType { get; }
bool IsDisposed { get; }

DummyObject Keep();
ValueTask<DummyObject> KeepAsync();
T As<T>() where T : class;
void Dispose();
ValueTask DisposeAsync();
```

每个构造、`Keep` 和 `As<T>` 都代表独立租约，分别释放。`As<T>` 的 `T` 必须是接口。

调用：

```csharp
ValueTask<object?> InvokeAsync(
    string methodName, Type returnType, params object?[] args);

ValueTask<object?> InvokeAsync(
    string methodName,
    Type returnType,
    Type[] parameterTypes,
    Type[]? genericTypeArguments,
    params object?[] args);

object? Invoke(...); // 与以上两个异步重载对应
```

成员访问：

```text
GetFieldAsync / SetFieldAsync
GetPropertyAsync / SetPropertyAsync
GetIndexedPropertyAsync / SetIndexedPropertyAsync
```

事件和 delegate：

```csharp
ValueTask AddEventHandlerAsync(
    string eventName,
    Delegate handler,
    BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags);

ValueTask RemoveEventHandlerAsync(...);

ValueTask<RemoteDelegate<TDelegate>> CreateDelegateAsync<TDelegate>(
    string methodName,
    Type[] parameterTypes,
    Type[]? genericTypeArguments = null)
    where TDelegate : Delegate;
```

类型和反射元数据：

```text
GetRemoteTypeNameAsync
GetRemoteTypesAsync
GetRemoteTypeInfoAsync
GetRemoteAssemblyInfoAsync
GetRemoteModuleInfoAsync
GetRemoteInterfaceMapsAsync
GetRemoteMembersAsync
GetRemoteCustomAttributesAsync
GetRemoteMemberCustomAttributesAsync
IsAsync<T>
IsAsync(Type)
```

`IsAsync` 按 `GetRemoteTypesAsync` 返回的具体类型、基类和实际接口的程序集限定名进行匹配，不提供完整的 `Type.IsAssignableFrom` 语义。泛型协变、逆变等间接可赋值关系可能返回 `false`。

`DummyObject` 继承 `DynamicObject`，支持 `dynamic` 方法、字段和属性语法，但显式异步 API 能指定精确返回类型、参数类型、泛型实参和 `BindingFlags`，更适合生产代码。

### `RemoteInvoker`

默认 flags：

```csharp
DefaultInstanceFlags =
    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

DefaultMemberFlags =
    BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public;
```

统一调用和构造：

```csharp
ValueTask<object?> InvokeAsync(
    ObjectChannel channel,
    RemoteHandleId handle,
    string methodName,
    Type returnType,
    params object?[] args);

ValueTask<object?> InvokeAsync(
    ObjectChannel channel,
    RemoteHandleId handle,
    string methodName,
    Type returnType,
    Type[] parameterTypes,
    Type[]? genericTypeArguments,
    params object?[] args);

object? Invoke(...); // 两个同步对应重载

ValueTask<DummyObject> CreateAsync(
    ObjectChannel channel,
    Type type,
    params object?[] constructorArgs);

ValueTask<DummyObject> CreateAsync(
    ObjectChannel channel,
    Type type,
    Type[] constructorParameterTypes,
    object?[] constructorArgs,
    BindingFlags bindingFlags = BindingFlags.Instance | BindingFlags.Public);
```

无类型数组的便捷重载按运行时参数推断签名；参数为 `null`、存在重载、泛型方法或需要非公开构造函数时，应使用精确重载。

字段、属性和索引器：

```text
GetFieldAsync / SetFieldAsync
GetPropertyAsync / SetPropertyAsync
GetIndexedPropertyAsync / SetIndexedPropertyAsync
```

事件和 delegate：

```text
AddEventHandlerAsync / RemoveEventHandlerAsync
CreateDelegateAsync<TDelegate>
```

反射元数据：

```text
GetTypeNameAsync
GetTypesAsync
GetTypeInfoAsync
GetAssemblyInfoAsync
GetModuleInfoAsync
GetInterfaceMapsAsync
GetMembersAsync
GetCustomAttributesAsync
GetMemberCustomAttributesAsync
```

引用操作：

```csharp
ValueTask RetainAsync(ObjectChannel channel, RemoteHandleId handle);
ValueTask ReleaseAsync(ObjectChannel channel, RemoteHandleId handle);
ValueTask DisposeAsync(ObjectChannel channel, RemoteHandleId handle);
```

`RemoteInvoker` 会先检查句柄是否属于 `channel.LocalManager`。同侧对象直接使用本地反射；异侧对象才发送 RPC。手工 `RetainAsync` 必须与 `ReleaseAsync` 成对，普通业务优先让 `DummyObject`、接口代理或 `RemoteHandleLease` 管理引用。

### 句柄包装类型

| 类型 | 主要成员 | 所有权 |
|---|---|---|
| `RemoteHandleLease` | `HandleId`、`IsRemote`、`IsReleased`、`ReadyAsync`、`Keep`、`KeepAsync` | 构造时拥有一份引用，释放时归还；finalizer 仅为尽力兜底 |
| `RemoteObjectReference` | `HandleId`、`InterfaceType`、`IsDisposed`、`Dummy`、`As<T>` | 内部持有一个 `DummyObject`；`Dummy` 是同一租约的视图 |
| `RemoteDelegate<TDelegate>` | `Value`、`Delegate`、`IsDisposed` | 包装 delegate proxy 和拥有其句柄的 `DummyObject` |

`RemoteHandleLease` 构造函数：

```csharp
RemoteHandleLease(
    ObjectChannel channel,
    RemoteHandleId handleId,
    bool referenceAlreadyRetained = false);
```

`referenceAlreadyRetained: true` 只用于协议已经转移引用的句柄。普通应用应保留默认值。

### 反射描述 DTO

远端不会直接传输 `Type`、`Assembly`、`Module`、`MemberInfo` 或 `CustomAttributeData`。对应的按值 DTO 为：

| 类型 | 用途 |
|---|---|
| `RemoteTypeDescriptor` | 名称、基类、接口、类型 flags、泛型、程序集、模块和 attributes |
| `RemoteAssemblyDescriptor` | 程序集名、版本、culture、公钥 token、动态标记和位置 |
| `RemoteModuleDescriptor` | 模块名、scope、完整名、MVID 和 metadata token |
| `RemoteInterfaceMapDescriptor` | 接口方法 ID 到实现方法 ID 的映射 |
| `RemoteMemberDescriptor` | 稳定成员 ID、种类、签名、flags、泛型和 attributes |
| `RemoteParameterDescriptor` | 参数名、类型、位置、out/optional/default 元数据 |
| `RemoteGenericParameterDescriptor` | 泛型参数位置、attributes 和约束 |
| `RemoteAttributeDescriptor` | attribute 类型、构造参数和命名参数 |
| `RemoteAttributeValueDescriptor` | attribute 值的名称、类型、种类和字符串表示 |

相关枚举：

```text
RemoteMemberKind:
Unknown, Constructor, Method, Field, Property, Event, NestedType

RemoteAttributeValueKind:
Null, Primitive, String, Type, Enum, Array, Other
```

所有 descriptor 均标记为 `[RemoteByValue]` 并由 MemoryPack 生成序列化支持。`RemoteMemberDescriptor.Id` 可传回成员 attribute 查询 API；不要自行解析该 ID。

### 异常

| 类型 | 含义 |
|---|---|
| `RemoteException` | 远端方法错误、远端错误响应或本地发送/等待失败的包装 |
| `RemoteContractNotSupportedException` | 契约含指针、函数指针、ref struct、开放泛型，或具体类无法接收句柄 |

`RemoteException` 提供 `(string message)` 和 `(string message, Exception inner)` 构造函数。远端错误响应当前通常只保存消息，不保留原异常类型和完整远端堆栈。

## `TaskForkerLib.Protocol`

### `FastSerializer`

```csharp
FastSerializer(TypeClassifier? classifier = null);

byte[] Serialize<T>(T value);
T Deserialize<T>(ReadOnlySpan<byte> data);
object? Deserialize(ReadOnlySpan<byte> data, Type targetType);
bool IsSimpleType(Type type);
bool TrySerializeDirect<T>(T value, out byte[] data);

byte[] SerializePayload(MessageType messageType, object? payload);
static byte[] SerializeObject(object? value);
static object? DeserializeObject(ReadOnlySpan<byte> data, Type type);
byte[] SerializeSnapshot(object value);
```

底层使用 MemoryPack。`SerializeSnapshot` 会同时检查快照契约和实际序列化能力；声明了 `[RemoteByValue]` 但 MemoryPack 无法编码时抛 `InvalidOperationException`。

### `TypeClassifier`

```csharp
TypeClassifier();
TypeClassifier(IEnumerable<Type> additionalSimpleTypes);

bool IsByValueType(Type type);
bool IsSnapshotType(Type type);
bool IsSimpleType(Type type);
bool IsRemoteCapable(Type type);

void AddSnapshotType(Type type);
void AddByValueType(Type type);
void AddByValueTypes(IEnumerable<Type> types);
void AddUserSimpleType(Type type);
void AddUserSimpleTypes(IEnumerable<Type> types);

static TypeClassifier Default { get; }
```

内置快照类型包括：

```text
bool, byte, sbyte, short, ushort, int, uint, long, ulong,
float, double, decimal, char, string,
Guid, DateTime, DateTimeOffset, TimeSpan, Uri, Version,
nint, nuint, BigInteger, Complex, enum, void,
Nullable<T> 和 KeyValuePair<TKey,TValue>（其组成类型也必须是快照）
```

数组默认不是快照。`AddSnapshotType` 允许显式加入一维数组，但两端必须做相同注册，并确认序列化器支持。`TypeClassifier.Default` 是进程内共享静态实例；修改它会影响同一进程中随后使用默认分类器的通道。使用 Guardian builder 时，额外类型应注册到这个默认实例，而不是只放进传给 `FastSerializer` 的独立 classifier。

### 低层协议类型

| 类型 | 用途 |
|---|---|
| `RemoteCallArgument` | 标记按值快照、远程句柄或协议内部快照，并携带类型名和引用转移标记 |
| `MethodInvokePacket` / `MethodResultPacket` | 方法请求、结果、错误和 ref/out 更新 |
| `EventBindPacket` / `EventFirePacket` | 事件绑定和触发 |
| `ObjectCreatePacket` | 旧式对象创建包 |
| `ServiceLookupPacket` / `ServiceLookupResultPacket` | 服务发现 |
| `MessageCodec` | `DecodePayload<T>` |
| `MessageFramer` | 完整帧编码、解析和 PipeReader 消息枚举 |

`MessageFramer.HeaderSize` 为 13 字节，`MaxFrameSize` 为 64 MiB。低层 packet 是公开协议模型，但应用层兼容性应以同版本库为边界，不建议业务代码直接构造内部控制消息。

## `TaskForkerLib.Launcher`

### `LauncherHost` 和 `LauncherInfo`

```csharp
LauncherHost();
LauncherHost(string configPath);
LauncherHost(GuardConfig config);

GuardConfig Config { get; }

static LauncherHost Discover(string? configPath = null);
static Process? LaunchConfiguredClient(
    string? configPath = null, string? exe = null, string? args = null);
static Task<int> LaunchConfiguredClientAndWaitAsync(
    string? configPath = null, string? exe = null, string? args = null);

LauncherInfo GetInfo();
Process? LaunchClient(string? exe = null, string? args = null);
ClientLaunchPlan CreateLaunchPlan(string? exe = null, string? args = null);
Task<int> LaunchAndWaitAsync(string? exe = null, string? args = null);
```

`LauncherInfo` 包含 `Config`、`Wine`、`Box64` 和 `VirtualEnv`。诊断时优先调用 `GetInfo()` 和 `CreateLaunchPlan()`，确认后再启动进程。

### `ProcessSpawner` 和 `ClientLaunchPlan`

```csharp
ProcessSpawner(GuardConfig config);
ProcessSpawner(GuardConfig config, VirtualEnvironmentResolver resolver);

Process? SpawnClient(string? customExe = null, string? customArgs = null);
Process SpawnClient(ClientLaunchPlan plan);
ClientLaunchPlan CreateClientLaunchPlan(
    string? customExe = null, string? customArgs = null);

static bool IsOnUnix();
```

`ClientLaunchPlan` 是 record：

```csharp
ClientLaunchPlan(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    VirtualEnvironmentInfo VirtualEnvironment);

string DisplayCommandLine { get; }
```

`SpawnClient` 使用 `ProcessStartInfo.ArgumentList`，重定向 stdout/stderr，并设置 `UseShellExecute=false` 和 `CreateNoWindow=true`。

### 虚拟环境

`VirtualEnvironmentKind` 是 flags 枚举：

```text
None = 0
Wine = 1
Wsl = 2
Box64 = 4
Box86 = 8
WineBox64 = Wine | Box64
```

`VirtualEnvironmentResolver`：

```csharp
VirtualEnvironmentResolver(GuardConfig config);
VirtualEnvironmentResolver(
    GuardConfig config,
    WineDetector wineDetector,
    Box64Detector box64Detector);

VirtualEnvironmentInfo Resolve();
```

`VirtualEnvironmentInfo` 公开：

```text
Kind
WinePath / WinePrefix / WineArch
WslPath / WslDistribution
Box64Path / Box64Version / Box64Args
Box86Path / Box86Version
HostRoot / GuestRoot
EnvVars / RuntimePaths
ClientExecutable / ClientArgs
IsVirtualized
```

方法：

```csharp
(string FileName, IReadOnlyList<string> Arguments)
    BuildInvocation(string clientExe, string? clientArgs = null);

string BuildCommandLine(string clientExe, string clientArgs);
Dictionary<string, string?> BuildEnvironment();
```

架构模拟和操作系统模拟可组合。Windows 宿主上的 Box64/Box86 必须结合 WSL；Windows/Linux 目标和 x64/x86 目标各自不能同时声明互斥需求。

### 环境检测和路径转换

`VirtualEnvironmentContext`：

```csharp
const string DescriptorVariable = "TASKFORKER_VIRTUAL_ENV";
static VirtualEnvironmentInfo Current { get; }
static string Encode(VirtualEnvironmentInfo info);
static VirtualEnvironmentInfo Decode(string descriptor);
static VirtualEnvironmentInfo Detect();
static VirtualEnvironmentInfo Refresh();
static VirtualEnvironmentInfo Detect(Func<string, string?> getEnvironmentVariable);
```

`PathConverter`：

```csharp
PathConverter();
PathConverter(VirtualEnvironmentInfo environment);

static PathConverter Current { get; }
VirtualEnvironmentInfo Environment { get; }
bool IsVirtualized { get; }

string ToHost(string path);
string ToGuest(string path);
```

没有虚拟环境时两个转换方法原样返回输入。在虚拟环境中，显式 `HostRoot`/`GuestRoot` 映射优先，其次使用 Wine 或 WSL 规则。

### Runtime 和探测器

| 类型 | 主要成员 |
|---|---|
| `RuntimeLocator` | `static string? Find(string runtimeName, string? configuredPath = null)` |
| `WineDetector` | `FindWineExecutable`、`FindWinePrefix`、`GetWineArchitecture`、`IsWineInstalled`、`Detect` |
| `WineDetectionResult` | `Executable`、`Prefix`、`IsInstalled`、`Architecture` |
| `Box64Detector` | `FindBox64Executable`、`IsBox64Installed`、`IsBinfmtConfigured`、`Detect` |
| `Box64DetectionResult` | `Executable`、`Version`、`IsInstalled`、`IsBinfmtConfigured` |

`RuntimeLocator.Find` 依次检查显式路径、对应环境变量、`PATH` 和常见安装目录。服务端提供的 runtime map 优先级在 `VirtualEnvironmentResolver` 中处理，位于本地查找之前。

## `TaskForkerLib.Transport`

### `TransportFactory`

```csharp
TransportFactory Register(ITransportFactory factory);

ITransport CreateBest();
ITransport CreateBestForMultiClient();
ITransport CreateBestForSingleClient();
ITransport CreateBestZeroCopy();
ITransport CreateBest(TransportCapabilities requiredCapabilities);
ITransport CreateAuto(TransportSelectionOptions? options = null);

IReadOnlyList<ITransportFactory> GetCandidates(
    TransportSelectionOptions? options = null);

ValueTask<TransportConnection> ConnectBestAsync(
    string endpoint,
    TransportSelectionOptions? options = null,
    CancellationToken cancellationToken = default);

ITransport Create(TransportType type);
ITransport Create(string transportName);

IReadOnlyList<ITransportFactory> Factories { get; }
static TransportFactory CreateDefault();
```

`CreateBest()` 等同于多客户端配置。默认优先级为 Shared Memory 120、Named Pipe/UDS 100、Reliable UDP 40、TCP loopback 30；能力过滤会先排除不满足条件的候选。由于 Shared Memory 不声明 `MultiClient`，默认服务端多客户端选择不会选它。

### `TransportSelectionOptions`

| 属性 | 默认值 |
|---|---|
| `RequiredCapabilities` | `Bidirectional | Reliable | Ordered` |
| `RequireMultiClient` | `false` |
| `AllowedTransports` | `null`，不额外限制 |
| `ConnectionAttemptTimeout` | 500 ms |

`TransportConnection` 同时拥有 `Transport` 和 `Connection`，并公开 `TransportType`。释放它会先释放连接，再释放 transport；两者都失败时抛 `AggregateException`。

### 自动协商

`AutoNegotiatingTransport`：

```csharp
AutoNegotiatingTransport(
    IReadOnlyList<ITransportFactory> candidateFactories,
    TransportSelectionOptions? options = null);

string Name { get; }
TransportType TransportType { get; }
bool IsSupported { get; }
TransportType? SelectedTransportType { get; }

ValueTask<IConnection> ConnectAsync(...);
ValueTask<IConnection> ListenAsync(...);
ValueTask DisposeAsync();
```

客户端按候选顺序回退；服务端为候选启动 listener。全部失败时通过 `AggregateException` 暴露每个候选错误。双方应使用相同 endpoint 和兼容候选集合。

`SelectedTransportType` 当前记录服务端选中的 listener；客户端侧的 Auto 实例不会通过该属性公布已连接候选，通常仍为 `null`。需要在客户端明确获得所选类型时，可直接使用 `TransportFactory.ConnectBestAsync` 返回的 `TransportConnection.TransportType`。

### 具体 transport

| 类型 | 平台 | 能力要点 |
|---|---|---|
| `NamedPipeTransport` | Windows | 本机、双向、可靠、有序、多客户端 IPC |
| `UnixDomainSocketTransport` | Linux/macOS | 本机、双向、可靠、有序、多客户端 IPC |
| `TcpLoopbackTransport` | 全平台 | loopback 网络、双向、可靠、有序、多客户端 |
| `SharedMemoryTransport` | 当前实现全平台可创建 | 本机共享内存、可靠、有序、零拷贝租约、单客户端 endpoint |
| `ReliableUdpTransport` | 全平台 | 可靠、有序、datagram 网络、多客户端 |

每种 transport 均实现：

```csharp
string Name { get; }
TransportType TransportType { get; }
bool IsSupported { get; }
ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default);
ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default);
ValueTask DisposeAsync();
```

每种 transport 还有对应 `ITransportFactory`，公开 `TransportType`、`Priority`、平台支持、`Capabilities` 和 `Create()`。

Guardian 拥有 builder 传入的 transport。不要把同一个实例同时交给服务端和客户端，也不要在 Guardian 仍运行时从外部释放它。

### Shared Memory

`SharedMemoryOptions`：

| 属性 | 默认值 |
|---|---:|
| `PollInterval` | 1 ms |
| `HandshakeTimeout` | 5 s |
| `AcknowledgementTimeout` | 5 s |
| `HeartbeatInterval` | 100 ms |
| `PeerTimeout` | 2 s |
| `LeaseDisposeTimeout` | 250 ms |

`ISharedMemoryLeaseConnection : IFrameLeaseConnection`：

```csharp
int MaximumLeaseLength { get; }
ValueTask<SharedMemoryWriteLease> AcquireWriteLeaseAsync(
    int length, CancellationToken cancellationToken = default);
ValueTask<SharedMemoryReadLease> AcquireReadLeaseAsync(
    CancellationToken cancellationToken = default);
```

`SharedMemoryWriteLease.Memory` 在 `CommitAsync` 或释放前有效；未提交直接释放会取消写入。`SharedMemoryReadLease.Memory` 在释放 lease 前稳定，并提供 `Sequence`。

零拷贝 lease 模式与 `PipeReader`/`PipeWriter` 兼容模式互斥。一个连接选定一种模式后不要混用。`ObjectChannel` 检测到 `IFrameLeaseConnection` 时会自动使用完整帧 lease。

### Reliable UDP

`ReliableUdpOptions`：

| 属性 | 默认值 |
|---|---:|
| `MaxDatagramSize` | 1200 bytes |
| `MaxMessageSize` | 16 MiB |
| `AcceptBacklog` | 128 |
| `MaxPendingHandshakes` | 256 |
| `MaxPendingReassemblies` | 128 |
| `MaxBufferedReceiveBytes` | 32 MiB |
| `RetransmitInterval` | 50 ms |
| `HandshakeTimeout` | 5 s |
| `SendTimeout` | 5 s |
| `CloseTimeout` | 500 ms |

该实现提供分片、重组、确认和重传，向上暴露可靠有序的 `IConnection`。它不是原始不可靠 UDP；配置名 `Udp` 只是 `ReliableUdp` 的别名。

### 平台信息和通用连接

`PlatformSupport`：

```text
IsWindows, IsLinux, IsMacOS, IsUnix
GetOSDescription()
GetArchitecture()
IsX64, IsArm64, IsArm
```

`PipeConnection` 把已有 `PipeReader`、`PipeWriter` 和可选底层资源包装成 `IConnection`。自定义 transport 可复用它，但必须保证底层读写双方共享同一双向会话，并正确实现断开和资源释放。

## 所有权速查

| 获得方式 | 谁释放 | 推荐方式 |
|---|---|---|
| `TaskForker.CreateServer().Build()` | 应用 | `await using` 或 `DisposeAsync()` |
| `TaskForker.CreateClient().Build()` | 应用 | `await using` 或 `DisposeAsync()` |
| builder 的 `UseTransport(instance)` | 构建出的 Guardian | 不要再由外部提前释放 |
| `TransportFactory.Create(...)` | 调用方 | `await using ITransport` |
| `transport.ConnectAsync/ListenAsync` | 调用方或接管它的 ObjectChannel/Guardian | 明确单一所有者 |
| `CreateProxy<T>` 返回值 | 调用方 | 转为 `IRemoteProxy` 后释放 |
| `DummyObject` / `RemoteObjectReference` | 调用方 | `await using` |
| `Keep` / `KeepAsync` 返回值 | 调用方 | 每份单独释放 |
| `As<T>` 返回值 | 调用方 | 每个代理单独释放 |
| `RemoteDelegate<T>` | 调用方 | 对端不再使用后释放 |
| `RemoteHandleLease` | 调用方 | `DisposeAsync()`，不依赖 finalizer |

## 契约速查

- 共享 RPC 契约优先使用接口；具体可变 class 默认按句柄，不能透明代理为具体 CLR 类型。
- 内置快照和显式 `[RemoteByValue]` 类型按值发送；值是一次性快照，不自动同步后续修改。
- 非快照对象、delegate 和接口实现按远程句柄发送，实际操作在对象拥有端执行。
- 指针、函数指针、`ref struct` 和开放泛型不能跨边界。
- 数组默认不是快照，包括 `byte[]`；自定义注册必须在两端保持一致。
- 接口代理方法可以是同步、`Task`、`Task<T>`、`ValueTask` 或 `ValueTask<T>`；GUI 优先异步契约。
- `RemoteInvoker` 对同侧句柄直接反射，对异侧句柄使用 RPC。
- 服务查找未命中返回 `null`；不要把它当成异常。
- 当前普通 RPC、delegate、服务查找和事件绑定等待约 30 秒，尚无公共超时配置入口。

## 实现与测试参考

- [`TaskForker` 和 builders](../src/TaskForkerLib/TaskForker.cs)
- [`Abstractions`](../src/TaskForkerLib.Abstractions)
- [`Configuration`](../src/TaskForkerLib.Configuration/GuardConfig.cs)
- [`ClientGuardian`](../src/TaskForkerLib.Guardian/ClientGuardian.cs)
- [`ServerGuardian`](../src/TaskForkerLib.Guardian/ServerGuardian.cs)
- [`ObjectChannel`](../src/TaskForkerLib.Remoting/ObjectChannel.cs)
- [`DummyObject`](../src/TaskForkerLib.Remoting/DummyObject.cs)
- [`RemoteInvoker`](../src/TaskForkerLib.Remoting/RemoteInvoker.cs)
- [`TypeClassifier`](../src/TaskForkerLib.Protocol/TypeClassifier.cs)
- [`Launcher`](../src/TaskForkerLib.Launcher/LauncherHost.cs)
- [`TransportFactory`](../src/TaskForkerLib.Transport/TransportFactory.cs)
- [`RemotingCompletionScenarios`](../tests/TaskForkerLib.Tests/RemotingCompletionScenarios.cs)
- [`GuardianTransportCompletionScenarios`](../tests/TaskForkerLib.Tests/GuardianTransportCompletionScenarios.cs)
