# 示例场景、运行命令与验收基线

[上一章：公共 API 速查](19-api-reference.md) | [返回目录](README.md)

本章说明仓库中每个示例的用途、实际运行方式和通过标准。使用示例前先阅读对应主题章节；部分早期 Scenario 是功能展示代码，不应直接复制其中省略的释放和宿主关闭逻辑。

## 1. 准备环境

在仓库根目录执行：

```powershell
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln -c Release --no-restore --nologo
```

解决方案包含库、控制台示例、Avalonia GUI 示例和自执行验收程序。首次还原需要能够访问项目配置的 NuGet 源。

并行运行多组双进程示例时，为每组使用不同端口。两个进程必须选择相同 transport 和完全相同的 endpoint。

## 2. 仓库级验收程序

`tests/TaskForkerLib.Tests` 是控制台验收程序，不是 `Microsoft.NET.Test.Sdk` 测试项目。运行方式：

```powershell
dotnet run --project tests/TaskForkerLib.Tests/TaskForkerLib.Tests.csproj -c Release
```

已经完成 Release 构建时也可以直接执行程序集：

```powershell
dotnet exec --roll-forward LatestMajor tests/TaskForkerLib.Tests/bin/Release/net8.0/TaskForkerLib.Tests.dll
```

程序会覆盖 transport、Guardian、双向 RPC、远程反射、生命周期、配置、路径转换和环境握手。正常输出形态为：

```text
RUN  <scenario name>
PASS <scenario name>
```

全部项目均打印 `PASS` 且进程退出码为 `0`，才表示此基线通过。可以只运行名称包含指定文本的场景：

```powershell
dotnet run --project tests/TaskForkerLib.Tests/TaskForkerLib.Tests.csproj -c Release -- --test=remoting
dotnet run --project tests/TaskForkerLib.Tests/TaskForkerLib.Tests.csproj -c Release -- --test=guardian
dotnet run --project tests/TaskForkerLib.Tests/TaskForkerLib.Tests.csproj -c Release -- --test=environment
```

过滤条件按不区分大小写的名称子串匹配，可以重复传入多个 `--test=...`。

## 3. 示例与主题映射

| 项目 | 主要能力 | 推荐用途 |
|---|---|---|
| `ExampleDemo.Scenario1_BasicRpc` | 普通 RPC、显式按值快照 | 阅读基础契约；独立双进程需先修正服务端 endpoint |
| `ExampleDemo.Scenario2_RemoteObjParam` | 本地对象参数、服务端反向调用、远程返回对象 | 可直接运行的双进程对象传递演示 |
| `ExampleDemo.Scenario3_ServerReturnsObj` | 服务端返回接口对象、属性和事件 | 阅读远程对象；独立双进程需先修正 endpoint |
| `ExampleDemo.Scenario4_BidirectionalEvent` | 双向事件 | 阅读事件桥；独立运行还需触发 `monitor.Ping()` |
| `ExampleDemo.Scenario5_DelegatePassthrough` | `Action`、`Func`、异步 delegate | 阅读回调；独立双进程需先修正 endpoint |
| `ExampleDemo.Scenario6_StoredHandler` | 保存 callback 后稍后触发 | 阅读长生命周期回调；独立双进程需先修正 endpoint |
| `ExampleDemo.Scenario7_ComplexMixed` | 对象、回调、事件和异步组合 | 阅读综合模式；独立双进程需先修正 endpoint |
| `ExampleDemo.Scenario8_WineBox64Launcher` | 虚拟环境解析和启动 | 检查启动计划；实际启动依赖外部 runtime |
| `ExampleDemo.Scenario9_DummyReflection` | 完整远程反射和句柄生命周期 | 单进程内存连接的确定性反射验收 |
| `ExampleDemo.Unified` | Scenario 1-8 的统一展示 | 一条命令浏览主要能力 |
| `ExampleDemo.Launcher` | 独立 Launcher | 检查配置、runtime 探测和启动命令 |
| `ExampleDemo.Avalonia.Server/Client` | 独立 GUI 两端、RPC、回调和反射 | GUI 操作与无界面双进程 smoke 基线 |

Scenario 1、3、4、5、6、7、8 的早期独立服务端没有显式设置与其客户端 URI 相同的 endpoint，因此它们不是当前独立双进程验收基线。需要改造时，在服务端 builder 上添加与客户端完全相同的 `UseEndpoint(...)`；生产代码还应补齐代理释放、事件解绑和正常停止逻辑。`ExampleDemo.Unified` 已在一个进程内统一配对两端，可用于快速浏览这些主题。

## 4. Scenario 1-8 逐场景说明

### Scenario 1：普通 RPC 与显式快照

`ExampleDemo.Scenario1_BasicRpc` 演示 `Add`、`Subtract`、`Multiply`、`Divide` 等同步 RPC。数值走内置按值路径；`ComplexNumber` 同时使用 `[MemoryPackable]` 和 `[RemoteByValue]`，因此返回一次性不可变快照。

```text
ICalculator 代理
  -> 发送 int/double 参数
  -> 服务端 DemoCalculator 执行
  -> 返回数值或 ComplexNumber 快照
```

独立运行前需要为服务端设置客户端使用的 `taskforker://localhost/demo-s1`。只标记 `[MemoryPackable]` 而不标记 `[RemoteByValue]` 不会获得相同语义。

### Scenario 2：客户端对象参数

`ExampleDemo.Scenario2_RemoteObjParam` 是可直接运行的双进程基线，完整命令见下一节。客户端把 `ClientDataProvider` 注册为句柄；服务端收到 `IDataProvider` 代理后，调用会返回客户端进程执行。二进制结果使用 `BinarySnapshot`，不是默认按值的 `byte[]`。

### Scenario 3：服务端返回远程对象

`ExampleDemo.Scenario3_ServerReturnsObj` 的工厂在服务端创建 `ICounter` 和 `IGreeter`。客户端通过代理执行方法、属性 getter/setter，并订阅服务端 `ValueChanged` 事件。返回值是远程接口代理，不是服务端对象的本地副本。

独立运行前需要统一 `demo-s3` endpoint。生产代码还必须保存事件 handler、执行 `-=`，并将代理转换为 `IRemoteProxy` 后确定释放。

### Scenario 4：双向事件

`ExampleDemo.Scenario4_BidirectionalEvent` 的设计包含两个方向：

```text
服务端 IChatService 事件 -> 客户端 handler
客户端 IChatMonitor 事件 -> 服务端 handler
```

当前独立源码能够触发服务端到客户端的事件。服务端也订阅了 `IChatMonitor.OnActivity`，但客户端只打印准备触发的信息，没有实际调用 `monitor.Ping()`，因此独立项目不会观察到反向事件。完整行为以 Unified 为准；修正独立项目时还要统一 `demo-s4` endpoint。

### Scenario 5：同步、返回值和异步 delegate

`ExampleDemo.Scenario5_DelegatePassthrough` 依次传递并调用：

- `Action<string>`；
- `Func<string, int>`；
- `Func<string, Task<string>>`；
- 服务端保存后再触发的同步、返回值和异步 handler。

委托代码在创建它的客户端执行。独立运行前需要统一 `demo-s5` endpoint；长连接业务还应提供明确的注销协议，避免不断保留临时 lambda。

### Scenario 6：保存 callback 后稍后触发

`ExampleDemo.Scenario6_StoredHandler` 让客户端调用 `RegisterNotificationHandler`，服务端保存远程 delegate，再通过 `TriggerNotification` 多次触发。它不是 CLR 事件：触发动作是显式 RPC 方法。

独立运行前需要统一 `demo-s6` endpoint。业务契约应增加 `UnregisterNotificationHandler` 或 session dispose；断线清理不是正常注销的替代品。

### Scenario 7：对象、事件与回调组合

`ExampleDemo.Scenario7_ComplexMixed` 组合服务端返回 `IWorkflowSession`、客户端传入 `IWorkflowTask`、远程事件、异步 validator 和嵌套远程对象。

当前独立源码不是完整验收基线：服务端未设置 `demo-s7` endpoint，而且客户端先调用 `SubmitStep`，随后才订阅 `OnStepSubmitted`，会错过第一次事件。修正时应先订阅，再提交步骤；完整组合路径以 Unified 为准。

### Scenario 8：虚拟环境解析与启动

`ExampleDemo.Scenario8_WineBox64Launcher` 有三种模式：

```powershell
# Launcher：读取 s8-config.json、显示运行时和启动计划
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario8_WineBox64Launcher -c Release

# 原生服务端
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario8_WineBox64Launcher -c Release -- --server

# 目标客户端，通常由 Launcher 启动
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario8_WineBox64Launcher -c Release -- --client
```

独立服务端同样没有设置客户端使用的 `demo-s8` endpoint。要连接三种模式，必须统一 endpoint，并让 `launcher.client_executable`/`client_args` 指向实际发布产物。外部 Wine、WSL、Box64、Box86 必须已安装或显式配置；Windows 上的 Box64/Box86 需要与 WSL 组合。

## 5. 可直接运行的本地对象传递示例

Scenario 2 使用固定 endpoint：

```text
taskforker://127.0.0.1:45902/demo-s2
```

终端 1 启动服务端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario2_RemoteObjParam/ExampleDemo.Scenario2_RemoteObjParam.csproj -c Release -- --server
```

终端 2 启动客户端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario2_RemoteObjParam/ExampleDemo.Scenario2_RemoteObjParam.csproj -c Release
```

这个示例展示：

1. 客户端创建 `ClientDataProvider`。
2. 客户端把对象注册为句柄并传给服务端。
3. 服务端调用 `IDataProvider.FetchData`，代码实际回到客户端执行。
4. 服务端创建 `IResultCollector`，客户端收到并使用远程接口代理。
5. `BinarySnapshot` 作为显式不可变快照传输二进制数据。

示例完成后在服务端终端按 `Ctrl+C`。把此模式用于业务代码时，采用[发送本地对象](06-pass-local-objects.md)和[生命周期](13-lifetime.md)中的确定释放写法。

## 6. 完整远程反射验收

Scenario 9 在一个进程中创建成对的内存连接，因此不依赖端口或外部服务：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection/ExampleDemo.Scenario9_DummyReflection.csproj -c Release
```

它实际断言：

- 远程类型身份、基类和接口查询；
- 字段、属性和索引器；
- 精确重载和泛型方法；
- `ref`/`out` 参数回写；
- 本地 delegate 回调和远程方法 delegate；
- 事件添加、触发和移除；
- 类型、程序集、模块、接口映射、成员和 attribute descriptor；
- 同侧 `RemoteInvoker` 直接反射路径；
- `CreateAsync`、`KeepAsync`、最终释放和 `Dispose`；
- 已释放 `DummyObject` 的异常保护。

成功标记：

```text
SCENARIO9_PASS
```

缺少此标记、出现 `FAILED:` 或退出码非 `0` 都表示验收失败。

## 7. Unified 控制台展示

一条命令启动同进程中的统一服务端和客户端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Unified/ExampleDemo.Unified.csproj -c Release
```

它适合观察 Scenario 1-8 的主要调用路径，不替代真实双进程 smoke test。若终端可交互，程序结束时会等待按键；重定向输入时不会等待。

## 8. Avalonia GUI 双进程示例

GUI 示例使用三个项目：

| 项目 | 职责 |
|---|---|
| `ExampleDemo.Avalonia.Contracts` | 共享服务、peer、远程对象和反射目标契约 |
| `ExampleDemo.Avalonia.Server` | 启动服务、显示连接、主动调用客户端和展示对象状态 |
| `ExampleDemo.Avalonia.Client` | 连接服务、普通 RPC、回调、事件和完整远程反射 |

终端 1：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server/ExampleDemo.Avalonia.Server.csproj -c Release
```

终端 2：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client/ExampleDemo.Avalonia.Client.csproj -c Release
```

操作顺序：

1. 服务端保持默认 endpoint，点击 `Start`。
2. 客户端保持相同 endpoint，点击 `Connect`。
3. 在普通 RPC 页面执行调用并观察服务端日志。
4. 注册客户端 peer，再从服务端主动发送消息，验证反向 RPC。
5. 订阅事件并触发，确认客户端 UI 经 Dispatcher 更新。
6. 打开 `Advanced reflection`，分别验证索引器、重载、泛型、`ref/out`、delegate 和 callback。
7. 执行 `Run complete reflection verification`，检查所有项目通过。
8. 客户端先断开，再停止服务端。

默认 endpoint：

```text
taskforker://127.0.0.1:45831/avalonia-demo
```

GUI callback 和事件不在 Avalonia UI 线程执行。示例 host/session 会切换 Dispatcher；自己的 GUI 代码也必须遵守[双向 RPC](05-bidirectional-rpc.md)和[事件](08-events.md)中的线程规则。

## 9. 无 GUI 双进程 smoke

Avalonia 两端在进入 UI 初始化前处理 smoke 参数，因此可在无桌面环境中运行。

终端 1：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server/ExampleDemo.Avalonia.Server.csproj -c Release -- --smoke-server
```

终端 2：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client/ExampleDemo.Avalonia.Client.csproj -c Release -- --smoke-client
```

客户端应输出：

```text
SMOKE_CLIENT_REFLECTION_PASS_COUNT 8
SMOKE_CLIENT_PASS
```

服务端应输出：

```text
SMOKE_SERVER_PASS
```

服务端只有在 callback 已注册，并确认远程构造对象从 `alive` 进入最终释放后的 `disposed` 状态时才报告通过。

并行运行时覆盖 endpoint：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server/ExampleDemo.Avalonia.Server.csproj -c Release -- --smoke-server --endpoint taskforker://127.0.0.1:45851/ci-a
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client/ExampleDemo.Avalonia.Client.csproj -c Release -- --smoke-client --endpoint taskforker://127.0.0.1:45851/ci-a
```

也支持 `--endpoint=<URI>` 形式。

## 10. Launcher 和虚拟运行时示例

仅检查解析结果和启动计划时：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Launcher/ExampleDemo.Launcher.csproj -c Release
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario8_WineBox64Launcher/ExampleDemo.Scenario8_WineBox64Launcher.csproj -c Release
```

实际启动前必须确认：

1. 配置中的 `launcher.client_executable` 指向已发布的客户端入口。
2. Wine、WSL、Box64、Box86 可从显式路径、服务端下发路径、环境变量或 PATH 中解析。
3. 客户端 RID 与 guest OS 和目标 CPU 架构匹配。
4. 启动计划中的最外层 executable、参数顺序和环境变量正确。
5. 虚拟环境能够访问 RPC endpoint；UDS、Named Pipe 和共享内存通常不能透明跨越环境边界。

完整规则见[配置与虚拟化](15-configuration-and-virtualization.md)。没有安装外部 runtime 的主机只能验证 native 分支和诊断信息，不能据此宣称 Wine/WSL/Box 组合已实测通过。

## 11. 建议的 CI 基线

每个支持的 Windows、Linux、macOS runner 至少执行：

```powershell
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln -c Release --no-restore --nologo
dotnet exec --roll-forward LatestMajor tests/TaskForkerLib.Tests/bin/Release/net8.0/TaskForkerLib.Tests.dll
dotnet exec --roll-forward LatestMajor samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection/bin/Release/net8.0/ExampleDemo.Scenario9_DummyReflection.dll
```

再启动一组唯一 endpoint 的 Avalonia smoke server/client，并检查双方退出码和三个 smoke 标记。外部虚拟化组合应在具有相应 runtime 和架构的专用 runner 上单独验收。

## 12. 从示例迁移到业务项目

复制调用模式时保留以下生产约束：

- 契约放在双方引用的独立程序集；
- 两端显式使用相同 endpoint，部署后再按需切换 `Auto` transport；
- 查找服务失败时立即给出清晰错误，不直接解引用 nullable handle；
- 接口代理转换为 `IRemoteProxy` 并确定释放；
- 保存的 peer、callback 和事件订阅必须有 `Detach`、`Unregister` 或 `-=` 路径；
- 不跨远程调用持有应用锁，不在 UI 线程执行同步长调用；
- 先执行简单值 RPC，再逐步加入对象参数、回调、事件、远程构造和虚拟化；
- 把成功输出和退出码纳入自动验收，不只观察“进程没有崩溃”。

## 13. 进一步阅读

- 示例仓库说明：[`samples/ExampleDemo/README.md`](../samples/ExampleDemo/README.md)
- Avalonia 说明：[`samples/ExampleDemo/README-Avalonia.md`](../samples/ExampleDemo/README-Avalonia.md)
- 本地对象参数：[把本地对象发送给对方函数](06-pass-local-objects.md)
- 回调：[回调、委托与异步回调](07-callbacks.md)
- 事件：[事件监听、触发与解除订阅](08-events.md)
- 远程对象和构造：[接收远程对象](09-remote-objects.md)、[远程构造](10-remote-construction.md)
- 反射：[DummyObject](11-dummyobject.md)、[RemoteInvoker](12-remote-invoker.md)
- 释放：[远程句柄、引用计数与生命周期](13-lifetime.md)
