# ExampleDemo 示例索引

所有示例均以 `net8.0` 为目标框架，并已包含在仓库根目录的 `TaskForkerLib.sln` 中。首次运行前，在仓库根目录还原依赖：

```powershell
dotnet restore TaskForkerLib.sln
```

## 控制台示例

| 项目 | 演示内容 |
|---|---|
| `ExampleDemo.Scenario1_BasicRpc` | 基本参数、返回值和显式 `[RemoteByValue]` 快照 |
| `ExampleDemo.Scenario2_RemoteObjParam` | 客户端对象作为远程句柄参数，服务端反向调用；二进制数据使用显式不可变快照 |
| `ExampleDemo.Scenario3_ServerReturnsObj` | 服务端返回远程对象，客户端操作属性和事件 |
| `ExampleDemo.Scenario4_BidirectionalEvent` | 双向事件订阅、触发和解绑 |
| `ExampleDemo.Scenario5_DelegatePassthrough` | `Action`/`Func` 委托跨端调用 |
| `ExampleDemo.Scenario6_StoredHandler` | 对端长期保持回调并稍后触发 |
| `ExampleDemo.Scenario7_ComplexMixed` | 远程对象、回调、事件和异步调用组合 |
| `ExampleDemo.Scenario8_WineBox64Launcher` | Wine、WSL、Box64、Box86 解析与启动命令 |
| `ExampleDemo.Scenario9_DummyReflection` | 完整 `DummyObject`/`RemoteInvoker` 反射与句柄生命周期验收 |
| `ExampleDemo.Unified` | Scenario 1-8 的统一入口 |
| `ExampleDemo.Launcher` | 独立虚拟环境检测和启动器演示 |

运行示例：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario1_BasicRpc
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario2_RemoteObjParam -- --server
# 在另一个终端运行客户端（Scenario 2）
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario2_RemoteObjParam
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection
dotnet run --project samples/ExampleDemo/ExampleDemo.Unified
```

Scenario9 会实际断言以下能力：远程构造、最终 Release 触发 `Dispose`、Keep/Release、字段、属性、索引器、精确重载、泛型、`ref/out` 回写、远程 delegate、反向 callback、事件、attributes、类型和成员 metadata、本地同侧 `RemoteInvoker` 直调，以及已释放 `DummyObject` 的异常保护。全部通过时输出：

```text
SCENARIO9_PASS
```

Scenario8 和 Launcher 会读取各自配置并检查外部运行时。实际启动虚拟化客户端时，目标机器必须安装或配置相应的 Wine、WSL、Box64 或 Box86 可执行文件。

## RPC 值与句柄契约

示例遵循库的默认边界：字符串、数值等内置不可变值直接传输；接口、普通对象及可变数组默认通过远程句柄传输。Scenario 2 和 Unified 不会将 `byte[]` 隐式注册为按值类型，而是使用 `BinarySnapshot`。该 DTO 以不可变 Base64 字符串保存内容，并通过 `[MemoryPackable]` 与 `[RemoteByValue]` 显式声明一次性值快照；`CopyFrom` 和 `ToArray` 在 RPC 边界两侧分别创建本地副本。

只有确实不可变、双方序列化器均支持且允许复制语义的 DTO 才应使用 `[RemoteByValue]`。可变对象仍应使用远程句柄，不能为了方便全局调用 `AddSnapshotType(typeof(byte[]))` 改变默认语义。

## Avalonia 双端示例

| 项目 | 用途 |
|---|---|
| `ExampleDemo.Avalonia.Contracts` | 双向 RPC 契约、远程反射目标及可验证生命周期状态 |
| `ExampleDemo.Avalonia.Server` | 独立服务端 GUI、连接列表、服务端主动回调和对象状态 |
| `ExampleDemo.Avalonia.Client` | 独立客户端 GUI、双向 RPC、完整远程反射和句柄生命周期操作 |

启动 GUI：

```powershell
# 终端 1
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server

# 终端 2
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client
```

先在服务端点击 `Start`，再在客户端点击 `Connect`。客户端的 `Advanced reflection` 页可以单独执行索引器、重载、泛型、`ref/out`、delegate 和 callback，也可以通过 `Run complete reflection verification` 执行完整验收。

## 无 GUI 跨进程验收

```powershell
# 终端 1
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server -- --smoke-server

# 终端 2
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client -- --smoke-client
```

客户端成功时输出 `SMOKE_CLIENT_REFLECTION_PASS_COUNT 8` 和 `SMOKE_CLIENT_PASS`。服务端只有在确认 callback 已注册，并且远程构造对象先处于 `alive`、最终 Release 后处于 `disposed` 时，才输出 `SMOKE_SERVER_PASS`。

默认端点为 `taskforker://127.0.0.1:45831/avalonia-demo`。两端均可通过 `--endpoint <URI>` 或 `--endpoint=<URI>` 覆盖；并行运行多组 smoke 时应为每组指定不同端点。详细说明见 [README-Avalonia.md](README-Avalonia.md)。
