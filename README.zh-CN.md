# TaskForkerLib

[English](README.md) | 简体中文

TaskForkerLib 是面向 .NET 8 的跨平台双向 RPC、远程对象/反射、环境虚拟化启动和进程守护工具库。服务端与客户端使用同一套对象通道，任一端都可以主动发起 RPC。

- 双向方法、属性、事件、委托、`ref/out` 原地回写与嵌套回调
- 复杂对象远程句柄、引用计数、`DummyObject` 与同侧直调/异侧 RPC 的 `RemoteInvoker`
- 构造器、索引器、泛型、程序集、模块、interface map、generic constraints 和 typed attributes 远程反射
- `AutoNegotiatingTransport` 按能力与优先级尝试 Named Pipe、UDS、共享内存、Reliable UDP 和 TCP loopback，并在失败后自动回退
- 共享内存 frame lease 直接承载完整 RPC 帧，同时保留显式原始租约 API
- Wine、WSL、Box64、Box86 的检测、组合、环境变量、Ready/Ack 环境握手和宿主/来宾路径转换
- 心跳、正常断开确认、客户端自动退出及服务端有限重试/指数退避重启
- 独立 Avalonia 服务端与客户端 GUI、`Advanced reflection` 完整验证，以及无 GUI 双进程 smoke 模式

## 文档

- [完整多文件使用指南](documents/README.md)
- [示例场景、GUI 与运行验收](documents/20-example-scenarios.md)
- [ExampleDemo 索引](samples/ExampleDemo/README.md)
- 上一级目录的 `exampledemo` 是指向 `Codes/samples/ExampleDemo` 的 junction；canonical source 只有这一份
- [Avalonia 双端示例](samples/ExampleDemo/README-Avalonia.md)
- [集成测试](tests/TaskForkerLib.Tests)
- [Windows/Linux/macOS CI 矩阵](.github/workflows/ci.yml)

## 构建与测试

```powershell
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln --no-restore --nologo
dotnet exec --roll-forward LatestMajor tests/TaskForkerLib.Tests/bin/Debug/net8.0/TaskForkerLib.Tests.dll
```

Release 验收还包括 `ExampleDemo.Scenario9_DummyReflection`、Unified 八场景、Scenario 2 双进程和 Avalonia 双进程 smoke；具体命令、成功标记和示例限制见[示例场景、GUI 与运行验收](documents/20-example-scenarios.md)。

单独运行远程反射示例：

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection --no-restore
```

成功标记为 `SCENARIO9_PASS`。

## Avalonia GUI

```powershell
# 终端 1
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server

# 终端 2
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client
```

无桌面环境可分别添加 `-- --smoke-server` 和 `-- --smoke-client`。客户端会复用 GUI 的八组高级反射验证，成功标记为 `SMOKE_CLIENT_REFLECTION_PASS_COUNT 8`、`SMOKE_CLIENT_PASS`；服务端确认同一远程实例经历 `alive -> disposed` 后输出 `SMOKE_SERVER_PASS`。

## 验收边界

- `IFrameLeaseConnection` 让 `ObjectChannel` 直接在共享映射区写入/读取完整帧；显式原始数据租约由 `ISharedMemoryLeaseConnection` 提供。后台并发分发和对象序列化仍可能复制或分配，因此不宣称所有 RPC 全链路绝对零拷贝。
- Wine、WSL、Box64、Box86 是外部运行时，目标机器必须安装它们，或在客户端/服务端配置中提供可执行文件位置。
- 当前工作区的可执行验收在 Windows 完成；Linux/macOS 由 CI 矩阵覆盖，不能替代对应物理主机上的运行时和桌面部署验收。

## 作者与许可证

TaskForkerLib 由 **Balthasar** 开发并维护。

本工程采用 [Apache License 2.0](LICENSE) 授权。版权与归属说明见 [NOTICE](NOTICE)。

## 环境测试声明

TaskForkerLib 设计用于在多种环境中完成复杂的跨平台进程间 RPC。请注意，截至目前它尚未在 macOS 平台上完成全面测试。
