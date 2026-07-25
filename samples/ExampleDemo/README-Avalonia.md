# TaskForkerLib Avalonia 双端示例

该示例由三个 `net8.0` 项目组成：

- `ExampleDemo.Avalonia.Contracts`：双向 RPC 契约、attribute 和远程反射目标类型。
- `ExampleDemo.Avalonia.Server`：独立 Avalonia 服务端程序。
- `ExampleDemo.Avalonia.Client`：独立 Avalonia 客户端程序。

默认使用 TCP loopback 端点 `taskforker://127.0.0.1:45831/avalonia-demo`。服务端和客户端是两个独立进程，所有反射操作均通过真实 `ObjectChannel` 完成；只有“same-side fast path”检查会有意在客户端本地句柄上调用 `RemoteInvoker`。

## 启动 GUI

先启动服务端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server
```

再启动客户端：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client
```

在服务端点击 `Start`，然后在客户端点击 `Connect`。两个窗口中的端点必须一致。

## 客户端页面

| 页面 | 操作 |
|---|---|
| `Bidirectional RPC` | Echo、Add、注册客户端对象、服务端反向调用和嵌套 round-trip |
| `Remote reflection` | 选择服务对象、远程构造、方法、字段、属性、事件和 Keep/Release |
| `Advanced reflection` | 索引器、精确重载、泛型、`ref/out`、远程 delegate、反向 callback 和完整验收 |
| `Type and members` | 类型、基类、接口、程序集、模块、metadata token、参数和 attributes 描述符 |

`Run complete reflection verification` 会执行并显示八组 PASS：

1. 类型身份、基类和 `GetTypes`/TypeOf 判断。
2. 字段、属性和索引器读写。
3. 精确重载、泛型方法及 `ref/out` 原地回写。
4. 从远程方法创建强类型 delegate，以及服务端调用客户端 callback。
5. 远程事件添加、回调和移除。
6. 类型/成员 attributes、程序集、模块、参数和泛型 metadata。
7. 对本地同侧句柄使用 `RemoteInvoker` 的直调路径。
8. 远程构造、Keep、释放原引用、最终 Release、服务端 `Dispose` 和释放后异常。

服务端窗口显示公开反射对象的名称、字段、实例 ID 和生命周期状态，并保留连接、RPC、callback、事件及生命周期查询日志。

## 无 GUI 跨进程验收

终端 1：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server -- --smoke-server
```

终端 2：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client -- --smoke-client
```

smoke 客户端先验证普通 RPC 和双向 callback，再调用与 GUI 相同的完整反射验证流程。成功输出：

```text
SMOKE_CLIENT_REFLECTION_PASS_COUNT 8
SMOKE_CLIENT_PASS
```

客户端最后通知服务端结束。服务端会检查 callback 注册和远程对象的 `alive -> disposed` 生命周期证据；缺少任一证据都会拒绝完成。成功输出：

```text
SMOKE_SERVER_PASS
```

两端都支持以下端点参数：

```powershell
--endpoint taskforker://127.0.0.1:45832/avalonia-demo-2
--endpoint=taskforker://127.0.0.1:45832/avalonia-demo-2
```

服务端 smoke 最长等待三分钟，客户端连接最多重试十五秒。自动化环境应同时检查两个进程的退出码和 PASS 标记。
