# TaskForkerLib 完整使用指南

本目录是一套面向实际开发的 TaskForkerLib 多文件指南。内容以当前 `net8.0` 源码、集成测试和 `samples/ExampleDemo` 为基线，示例中的 API 名称与行为均对应当前工程实现。

## 推荐阅读路线

第一次接入库时，按以下顺序阅读：

1. [基线、支持范围与术语](00-baseline.md)
2. [安装、引用与项目组织](01-setup.md)
3. [核心模型：值、句柄、代理与通道](02-core-model.md)
4. [第一个服务端和客户端](03-first-rpc.md)
5. [契约设计与数据传输规则](04-contracts-and-data.md)
6. [双向 RPC 与跨进程互调用](05-bidirectional-rpc.md)

需要实现对象、回调和事件时，继续阅读：

7. [把本地对象发送给对方函数](06-pass-local-objects.md)
8. [回调、委托与异步回调](07-callbacks.md)
9. [事件监听、触发与解除订阅](08-events.md)
10. [接收和使用远程对象](09-remote-objects.md)
11. [在远端创建新对象并在本地使用](10-remote-construction.md)

需要完整远程反射或生产部署时，阅读：

12. [DummyObject 远程反射](11-dummyobject.md)
13. [RemoteInvoker 统一反射入口](12-remote-invoker.md)
14. [远程句柄、引用计数与生命周期](13-lifetime.md)
15. [传输选择、平台与性能](14-transports.md)
16. [配置、Wine、WSL、Box64、Box86 与路径转换](15-configuration-and-virtualization.md)
17. [守护、心跳、重启与线程模型](16-guardian-and-threading.md)
18. [异常、诊断、测试与故障排除](17-troubleshooting.md)
19. [常见任务速查](18-recipes.md)
20. [公共 API 速查](19-api-reference.md)
21. [示例场景、运行命令与验收基线](20-example-scenarios.md)

## 最常用的能力入口

| 目标 | 首选入口 |
|---|---|
| 启动服务端 | `TaskForker.CreateServer()` |
| 启动客户端 | `TaskForker.CreateClient()` |
| 查找远端服务 | `client.Channel.LookupServiceAsync(name)` |
| 创建强类型远程代理 | `client.Channel.ProxyGenerator.CreateProxy<T>(handle)` |
| 传递本地对象 | 直接把实现了接口的本地对象作为 RPC 参数传入 |
| 传递回调 | 在契约中使用 `Action`、`Func`、`Func<..., Task<T>>` |
| 监听远程事件 | 强类型代理的 `+=`/`-=`，或 `DummyObject.AddEventHandlerAsync` |
| 操作未知远程类型 | `DummyObject` |
| 在远端构造对象 | `RemoteInvoker.CreateAsync` |
| 本地/远端统一反射 | `RemoteInvoker` |
| 保持第二份远程引用 | `DummyObject.KeepAsync()` |
| 释放远程对象 | `DisposeAsync()`，接口代理可转换为 `IRemoteProxy` |
| 虚拟化启动客户端 | `TaskForker.CreateLauncher(config)` |
| 路径互转 | `PathConverter.ToHost` / `ToGuest` |

## 对应的仓库示例

仓库示例位于 [`samples/ExampleDemo`](../samples/ExampleDemo/README.md)：

| 示例 | 对应主题 |
|---|---|
| Scenario 1 | 基本 RPC 与按值快照 |
| Scenario 2 | 本地对象作为参数、服务端反向调用 |
| Scenario 3 | 服务端返回远程对象、属性和事件 |
| Scenario 4 / Unified | 双向事件 |
| Scenario 5 | 同步、异步委托回调 |
| Scenario 6 | 对端保存回调后稍后触发 |
| Scenario 7 | 对象、委托、事件的组合调用 |
| Scenario 8 / Launcher | Wine、WSL、Box64、Box86 启动 |
| Scenario 9 | `DummyObject`、`RemoteInvoker` 和生命周期 |
| Avalonia Client/Server | GUI 双进程 RPC、回调和远程反射 |

可直接作为运行基线的是 Scenario 2、Scenario 9、Unified 和 Avalonia Client/Server。部分早期独立 Scenario 1、3、4、5、6、7、8 的服务端未显式设置与客户端相同的 endpoint；独立双进程运行前，应在服务端 builder 中加入匹配的 `UseEndpoint(...)`。Scenario 4 还需实际调用 `monitor.Ping()` 才会触发客户端到服务端的反向事件；Scenario 7 应在 `SubmitStep` 前订阅事件，才能观察第一次 `OnStepSubmitted`。指南正文中的双端代码均已显式使用完全相同的 endpoint。

各场景的调用流程、准确命令、成功标记和当前限制见[示例场景、GUI 与运行验收](20-example-scenarios.md)。

## 文档约定

- “本地”指对象真正存在并由当前进程管理的一侧。
- “远端”指通过 RPC 通道访问对象的另一侧。
- “按值”表示传输一次不可变快照；后续修改不会自动同步。
- “按句柄”表示只传输对象标识，操作仍在对象拥有端执行。
- 所有示例默认两端使用相同契约程序集和兼容的 TaskForkerLib 版本。
