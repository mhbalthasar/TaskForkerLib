# 异常、诊断、测试与故障排除

[上一章：Guardian、心跳、重启与线程模型](16-guardian-and-threading.md) | [返回目录](README.md) | [下一章：常见任务速查](18-recipes.md)

本章以当前实现为基线，说明常见故障的实际表现、诊断顺序和恢复方式。排查跨进程问题时，应同时保留服务端与客户端日志，并记录双方使用的 TaskForkerLib 版本、transport、endpoint、进程架构和虚拟环境信息。

## 建议的最小诊断信息

一次可复现的故障至少应记录：

```text
TaskForkerLib version:
Server OS / architecture:
Client OS / architecture:
Transport:
Endpoint:
Service name:
Remote handle:
Method or event:
VirtualEnvironmentKind:
Exception.ToString():
InnerException:
```

不要只记录 `Exception.Message`。本地包装异常、超时异常和序列化异常经常把真正原因放在 `InnerException` 中。

## `RemoteException` 表示什么

远端方法抛出异常时，当前协议主要返回远端异常的错误消息。调用端收到 `RemoteException`，但通常拿不到原始远端异常的 CLR 类型和完整远端堆栈。

```csharp
try
{
    await remote.ProcessAsync();
}
catch (RemoteException ex)
{
    Console.Error.WriteLine(ex.ToString());
    Console.Error.WriteLine($"Inner: {ex.InnerException}");
    Console.Error.WriteLine($"Handle: {((IRemoteProxy)remote).HandleId}");
    throw;
}
```

常见来源包括：

- 远端目标方法本身抛出异常；
- 方法、字段、属性、事件或构造函数没有匹配项；
- 参数无法反序列化或无法赋给目标参数类型；
- 远端句柄已经注销；
- 调用发送失败，外层 `RemoteException` 的 `InnerException` 保存本地传输错误或超时。

生产系统若需要结构化错误码，应在业务契约中定义明确的结果 DTO 或业务异常信息，不要依赖远端 CLR 异常类型穿越进程边界。

## 服务查找返回 `null`

`LookupServiceAsync` 的返回类型是 `RemoteHandleId?`。服务不存在时返回 `null`，这不是异常。

```csharp
var handle = await channel.LookupServiceAsync("orders");
if (handle is null)
{
    Console.Error.WriteLine("Service 'orders' is not registered on the peer.");
    return;
}
```

依次检查：

1. 服务端是否在 `Build()` 前调用了 `RegisterService<T>(name, instance)`；
2. 两端服务名是否完全一致，包括大小写；
3. 客户端是否已完成 `ConnectAsync` 和环境握手；
4. 是否连接到了预期的服务端实例和 endpoint；
5. 服务是否被应用代码显式注销或被同名注册替换。

## 程序集或类型无法加载

双方必须引用兼容的契约程序集。接口的完全限定名、方法名、参数顺序、泛型参数和返回类型都属于 RPC 契约。

远程创建对象时还有额外要求：

```csharp
await using var remote = await RemoteInvoker.CreateAsync(
    channel,
    typeof(MyProduct.Worker),
    new[] { typeof(string) },
    new object?[] { "job-42" });
```

`MyProduct.Worker` 的实现程序集必须能在对象实际创建的一端加载。调用端拥有该 `Type` 只用于生成程序集限定类型名，并不等于对端已经部署了实现程序集。

建议检查：

- 两端输出目录是否包含相同版本的契约 DLL；
- 被远程创建的实现 DLL 是否位于创建端的应用基目录或可解析路径；
- 发布裁剪、单文件发布或 AOT 是否移除了仅通过反射访问的类型或成员；
- 类型是否为开放泛型，或构造函数签名是否与传入的 `Type[]` 完全一致。

## “具体类无法接收远程句柄”

非快照的具体 `class` 不会被透明地复制，也不能像接口一样由 `DispatchProxy` 代理。若远端返回的是句柄，而契约要求赋给具体 CLR 类，调用会抛出 `RemoteContractNotSupportedException` 或相关 `RemoteException`。

错误契约：

```csharp
public interface IFactory
{
    MutableWorker CreateWorker();
}
```

可选修复：

```csharp
public interface IFactory
{
    IWorker CreateWorker();
}

public interface IWorker
{
    Task RunAsync();
}
```

无法预先共享接口时，普通业务契约可把返回类型改为 `object`，调用端会把复杂结果物化为 `DummyObject`。`DummyObject` 和 `RemoteObjectReference` 本身是调用端句柄包装；需要显式选择它们时，通过反射入口指定期望返回类型，不要要求普通服务实现自行构造包装对象。

## 不受支持的 RPC 契约

以下类型不能跨 TaskForkerLib RPC 边界：

- 指针类型；
- 函数指针；
- `ref struct` 和其他 by-ref-like 类型，例如 `Span<T>`；
- 包含未绑定泛型参数的开放泛型类型。

数组，包括 `byte[]`，默认也不是按值快照。它们会遵循对象句柄规则，除非应用在双方进程的 `TypeClassifier.Default` 中显式注册该精确数组类型，并确保 MemoryPack 能在两端正确序列化。

`CancellationToken` 不是内置快照类型。不要直接把它放入远程接口；跨进程取消应设计为显式操作，例如：

```csharp
public interface IRemoteJob
{
    Task StartAsync(string jobId);
    Task CancelAsync(string jobId);
}
```

`[RemoteByValue]` 或 `AddSnapshotType` 只是按值传输的显式许可，不会自动让任意类型变成可序列化类型。双方必须使用一致的分类器规则和兼容的序列化实现。

## 调用在约 30 秒后失败

当前 `ObjectChannel` 内部为以下操作使用固定 30 秒等待：

| 操作 | 当前等待 |
|---|---:|
| 普通方法 RPC | 30 秒 |
| 远程 delegate 调用 | 30 秒 |
| 服务查找 | 30 秒 |
| 事件绑定 | 30 秒 |
| 事件解绑 | 30 秒 |

当前没有公共配置入口修改这些等待时间。超时只结束调用端的等待，不会取消已经在远端开始执行的业务工作。因此：

- 不要把无限期任务设计成一次 RPC；
- 长任务应返回任务 ID，再提供查询、完成事件和显式取消方法；
- 超时后不要假设远端操作已回滚；
- 若操作可能重复执行，应设计幂等键或业务去重。

普通 RPC 超时时，调用端通常收到由 `RemoteException` 包装的本地超时或取消异常。delegate、服务查找和事件操作可能直接暴露 `TimeoutException` 或取消异常，调用方应按具体 API 处理。

## 打开协议帧跟踪

设置 `TASKFORKER_TRACE_PROTOCOL=1` 后，`ObjectChannel` 会把每个协议帧的阶段写入标准错误流。

当前库没有 `Microsoft.Extensions.Logging`/`ILogger` 注入点。协议跟踪直接写入 `Console.Error`；业务级日志应由应用在 Guardian 事件、RPC 边界和 `RemoteException` 处理处自行记录。

PowerShell：

```powershell
$env:TASKFORKER_TRACE_PROTOCOL = "1"
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario1_BasicRpc
Remove-Item Env:TASKFORKER_TRACE_PROTOCOL
```

典型输出：

```text
[ObjectChannel:<connection-id>] RECV MethodInvoke #12 (128 bytes)
[ObjectChannel:<connection-id>] SEND-WAIT MethodResult #12 (32 bytes)
[ObjectChannel:<connection-id>] SEND MethodResult #12 (32 bytes)
[ObjectChannel:<connection-id>] SENT MethodResult #12 (32 bytes)
```

各阶段含义：

| 标记 | 含义 |
|---|---|
| `RECV` | 已读取并解出完整帧 |
| `SEND-WAIT` | 等待通道发送锁 |
| `SEND` | 已取得发送锁，开始写帧 |
| `SENT` | 帧已写入并 flush 完成 |

若长期停在 `SEND-WAIT`，检查是否有单次大帧、传输背压或底层写入没有完成。日志包含句柄关联的业务元数据时，应按生产日志的敏感级别保存。

## endpoint 或 transport 不匹配

双方显式选择 transport 时，类型必须相同；endpoint 字符串也必须完全相同。不同 transport 对 endpoint 的解释不同，不能假设相似 URI 会自动互通。

首次排查建议固定 TCP loopback 和显式端口：

```csharp
const string endpoint = "taskforker://127.0.0.1:45990/diagnostic";

var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .Build();

var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();
```

确认基础 RPC 正常后，再切换 `Auto`、Named Pipe、UDS、共享内存或 Reliable UDP。

`Auto` 会按候选顺序逐个尝试。所有候选失败时会抛出 `AggregateException`，应检查每个 `InnerExceptions`：

```csharp
catch (AggregateException ex)
{
    foreach (var failure in ex.InnerExceptions)
        Console.Error.WriteLine(failure.ToString());
}
```

其他常见问题：

- Named Pipe 仅支持 Windows；
- Unix Domain Socket 仅支持 Linux 和 macOS；
- UDS 临时目录无写权限或存在残留 socket 文件；
- TCP/Reliable UDP 端口被占用；
- Shared Memory 同一 endpoint 只适合一个活动客户端，不具备 `MultiClient` 能力；
- 服务端和客户端错误地共享了同一个 `ITransport` 实例。Guardian 会拥有并释放传入的 transport，每一端应创建自己的实例。

## 虚拟运行时启动失败

先只生成计划，不要立即启动进程：

```csharp
var launcher = TaskForker.CreateLauncher("taskforker.config");
var info = launcher.GetInfo();
var plan = launcher.CreateLaunchPlan();

Console.WriteLine(info.VirtualEnv.Kind);
Console.WriteLine(plan.DisplayCommandLine);
foreach (var item in plan.Environment)
    Console.WriteLine($"{item.Key}={item.Value}");
```

重点检查：

- `Kind` 是否包含预期的 `Wine`、`Wsl`、`Box64` 或 `Box86`；
- `WinePath`、`WslPath`、`Box64Path`、`Box86Path` 是否指向可执行文件；
- `DisplayCommandLine` 中模拟器组合顺序是否正确；
- `TASKFORKER_VIRTUAL_ENV`、`WINEPREFIX`、`WINEARCH` 和自定义环境变量是否存在；
- `ClientExecutable` 是否能由最外层宿主运行时找到。

需要区分“配置解析错误”和“本机没有安装运行时”时，可以直接运行低层探测器：

```csharp
using TaskForkerLib.Launcher;

WineDetectionResult wine = new WineDetector().Detect();
Console.WriteLine($"wine.installed={wine.IsInstalled}");
Console.WriteLine($"wine.executable={wine.Executable ?? "(not found)"}");
Console.WriteLine($"wine.prefix={wine.Prefix ?? "(not found)"}");
Console.WriteLine($"wine.arch={wine.Architecture ?? "(unknown)"}");

Box64DetectionResult box64 = new Box64Detector().Detect();
Console.WriteLine($"box64.installed={box64.IsInstalled}");
Console.WriteLine($"box64.executable={box64.Executable ?? "(not found)"}");
Console.WriteLine($"box64.binfmt={box64.IsBinfmtConfigured}");
```

`WineDetector` 和 `Box64Detector` 只在 Linux/macOS 上查找对应可执行文件。WSL 与 Box86 由统一 `RuntimeLocator` 根据配置、服务端路径、环境变量、`PATH` 和常见目录解析，没有独立 detector 类型。

运行时路径优先级为：

```text
server.runtime_paths
    > launcher.server_runtime_paths
    > launcher.wine_path / wsl_path / box64_path / box86_path
    > 对应环境变量、探测器、PATH 和常见安装目录
```

无效组合会在创建启动计划时直接失败：

- 同时要求 Windows 和 Linux 客体环境；
- 同时要求 x64 和 x86 架构模拟；
- Windows 宿主上直接要求 Box64/Box86，却没有同时进入 WSL Linux 环境。

`PathConverter` 只转换路径字符串，不复制文件，也不检查目标文件存在。转换结果错误时，应检查环境握手中的 `HostRoot`、`GuestRoot`、Wine prefix 和 WSL distribution。

## 句柄或对象生命周期泄漏

接口代理本身实现了 `IRemoteProxy`：

```csharp
var service = channel.ProxyGenerator.CreateProxy<IService>(handle);
try
{
    await service.RunAsync();
}
finally
{
    await ((IRemoteProxy)service).DisposeAsync();
}
```

需要牢记：

- 每次 `DummyObject.Keep()` / `KeepAsync()` 都创建独立租约，必须单独释放；
- 每次 `DummyObject.As<T>()` 都创建独立接口代理和独立租约；
- `RemoteObjectReference.Dummy` 与该 reference 共用同一个底层 `DummyObject`，不要把它们当作两份租约分别释放；
- `RemoteDelegate<TDelegate>` 应在远端不再保存或调用它之后释放；
- 普通方法参数中的临时 delegate 通常由连接级清理回收，但远端长期保存回调时仍应提供显式注销流程；
- 命名服务被固定，最终引用释放不会自动移除服务，需在对象管理器上显式 `Unregister`；
- 不要依赖 finalizer 作为正常释放机制。

本地诊断可查看：

```csharp
RemoteObjectManager manager = client.LocalManager;

foreach (var localHandle in manager.AllLocalHandles)
    Console.WriteLine($"{localHandle}: refs={manager.GetReferenceCount(localHandle)}");

foreach (var service in manager.RegisteredServices)
    Console.WriteLine($"{service.Key}: {service.Value}");
```

若连接已经断开，释放 API 可能无法把最后的引用变更送到对端；此时通道关闭清理负责回收连接拥有的临时导出对象。

## 重复事件订阅或无法解除订阅

事件身份由对象句柄、事件名和 delegate 实例共同确定。始终保存 handler，并一一配对：

```csharp
EventHandler<ProgressEventArgs> handler = (_, item) =>
    Console.WriteLine(item.Percent);

remote.ProgressChanged += handler;
try
{
    await remote.RunAsync();
}
finally
{
    remote.ProgressChanged -= handler;
}
```

不要：

- 对同一 `(对象, 事件, delegate)` 重复 `+=`；
- 使用两个外观相同但实例不同的 lambda 分别订阅和退订；
- 在本地状态不确定时盲目重复 `-=`。

当前协议在 callback handle 缺失等异常状态下，远端解绑清理可能移除该事件上剩余的 wrapper。若订阅状态已经无法确认，最稳妥的恢复方式是释放代理和通道，重新建立连接并重新订阅。

释放 `DummyObject` 或接口代理前应先解除事件。`DummyObject` 和异侧接口代理的释放逻辑会尝试清理其已跟踪订阅，但同侧接口代理的本地事件订阅不在该跟踪表中。显式、成对的业务解绑才适用于全部路径，也更容易诊断。

## 心跳误判与无响应

正常 RPC、delegate、事件和环境消息会离开读循环在后台处理，因此单个同步业务方法不会结构性阻塞 Ping/Pong。仍可能出现超时的情况包括：

- 业务代码耗尽整个线程池；
- 进程被调试器、操作系统或虚拟机整体暂停；
- 传输严重背压；
- 机器休眠；
- `heartbeat_interval_ms` 或 `dead_threshold_ms` 配置为不合理的 0、负数或过小值。

建议保持：

```text
dead_threshold_ms > heartbeat_interval_ms
dead_threshold_ms >= 3 * heartbeat_interval_ms
```

GUI 中的同步 RPC 会阻塞 UI 线程，但不会直接阻塞 `ObjectChannel` 读循环。界面仍应优先使用 `Task<T>` / `ValueTask<T>` 契约，回调和事件 handler 则应切回 Avalonia `Dispatcher.UIThread`。

## 服务端重启客户端失败

先运行配置预检：

```csharp
var error = server.GetClientRestartConfigurationError();
if (error != null)
    Console.Error.WriteLine(error);
```

默认重启流程需要有效的 `launcher.client_executable` 和 `launcher.client_args`，或者设置 `ClientRestartHandler`。进程成功创建并不等于重启成功；新的连接必须完成环境握手并至少响应一次 Pong。

检查 `ClientRestarting`、`ClientRestarted`、`ClientRestartFailed` 事件中的尝试次数、延迟、`WillRetry` 和 `Error`。由 systemd、Windows Service Manager、容器平台或其他 supervisor 管理客户端时，应关闭 `RestartClientOnLoss`，避免两个重启器竞争。

## 当前配置中容易误解的字段

以下字段能被配置加载器读取并通过对象模型访问，但当前 Guardian/ObjectChannel 不会自动消费它们：

| 字段 | 当前状态 |
|---|---|
| `client.reconnect_enabled` | 未接入自动重连循环 |
| `client.reconnect_interval_ms` | 未接入自动重连循环 |
| `client.reconnect_max_attempts` | 未接入自动重连循环 |
| `guardian.enable_reconnect` | 未接入自动重连循环 |
| `remoting.known_simple_types` | 未自动注册到 `TypeClassifier` |
| `remoting.proxy_cache_enabled` | 未控制当前代理缓存行为 |
| `remoting.max_in_flight_calls` | 未限制当前通道并发调用数 |

需要自动重连时，应用应在旧 `ClientGuardian` 完全停止和释放后创建新实例，并实现有界次数、退避和取消。需要额外快照类型时，应在双方创建 Guardian 前对各自进程的 `TypeClassifier.Default` 执行相同注册；当前 builder 没有独立 classifier 注入口。

## 构建、测试与烟测

在仓库根目录执行 Release 基线：

```powershell
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln --configuration Release --no-restore --nologo
dotnet exec --roll-forward LatestMajor tests/TaskForkerLib.Tests/bin/Release/net8.0/TaskForkerLib.Tests.dll
```

完整远程反射场景：

```powershell
dotnet exec --roll-forward LatestMajor samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection/bin/Release/net8.0/ExampleDemo.Scenario9_DummyReflection.dll
```

成功标记：

```text
SCENARIO9_PASS
```

Avalonia 双进程烟测需要同时运行服务端和客户端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server -- --smoke-server
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client -- --smoke-client
```

检查双方退出码均为 0，并检查：

```text
SMOKE_CLIENT_REFLECTION_PASS_COUNT 8
SMOKE_CLIENT_PASS
SMOKE_SERVER_PASS
```

若默认 `bin`/`obj` 正被 IDE、测试宿主或仍在运行的示例进程占用，可先结束相关进程，或使用隔离的 `BaseOutputPath`/`BaseIntermediateOutputPath` 构建。不要把“文件被占用”误判为源码编译失败。

## 故障排查顺序

建议按以下顺序缩小范围：

1. 固定两端相同的 `TcpLoopback` 和显式端口；
2. 确认服务端已启动，客户端完成 `ConnectAsync`；
3. 确认 `LookupServiceAsync` 返回非 `null`；
4. 只调用一个全部由内置快照类型组成的简单方法；
5. 打开协议跟踪，确认请求和结果帧成对出现；
6. 检查契约程序集和实现程序集；
7. 再逐步加入本地对象参数、回调、事件、远程构造和自定义快照；
8. 最后恢复 `Auto` transport 和虚拟运行时组合。

这样可以区分连接、服务发现、契约、序列化、句柄、反射和虚拟环境问题，避免一次排查多个变量。

## 实现与测试参考

- [`ObjectChannel`](../src/TaskForkerLib.Remoting/ObjectChannel.cs)
- [`RemoteContract`](../src/TaskForkerLib.Remoting/RemoteContract.cs)
- [`RemoteObjectManager`](../src/TaskForkerLib.Remoting/RemoteObjectManager.cs)
- [`VirtualEnvironmentResolver`](../src/TaskForkerLib.Launcher/VirtualEnvironmentResolver.cs)
- [`GuardianTransportCompletionScenarios`](../tests/TaskForkerLib.Tests/GuardianTransportCompletionScenarios.cs)
- [`RemotingCompletionScenarios`](../tests/TaskForkerLib.Tests/RemotingCompletionScenarios.cs)
- [`ExampleDemo`](../samples/ExampleDemo/README.md)
