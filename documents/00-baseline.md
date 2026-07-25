# 基线、支持范围与术语

[返回目录](README.md)

## 当前文档基线

本指南基于当前仓库中的 TaskForkerLib 源码，目标框架为 `net8.0`。工程由以下层组成：

| 层 | 主要职责 |
|---|---|
| `TaskForkerLib` | 面向应用的 facade 与 builder |
| `TaskForkerLib.Abstractions` | 传输、Guardian、远程代理等公共接口 |
| `TaskForkerLib.Transport` | Named Pipe、UDS、共享内存、可靠 UDP、TCP loopback |
| `TaskForkerLib.Protocol` | 消息帧、类型分类与 MemoryPack 序列化 |
| `TaskForkerLib.Remoting` | 双向 RPC、代理、句柄、反射、事件与委托 |
| `TaskForkerLib.Guardian` | 心跳、断线检测、退出和客户端重启 |
| `TaskForkerLib.Launcher` | Wine、WSL、Box64、Box86 检测与启动 |
| `TaskForkerLib.Configuration` | JSON、XML 和 `.config` 发现与加载 |

当前仓库没有定义 NuGet 包版本或发布包元数据，因此本指南以源码 `ProjectReference` 为标准接入方式。若后续发布 NuGet 包，只需替换项目引用，运行模型不变。

## 运行基线

- SDK 与运行时：.NET 8。
- 语言与空值检查：项目启用 nullable reference types。
- 序列化：MemoryPack `1.21.1`。
- 完整本地验收环境：Windows。
- CI 构建和集成测试矩阵：Windows、Ubuntu、macOS。
- Wine、WSL、Box64、Box86 是外部运行时，目标机器必须安装它们，或在配置中提供可执行文件位置。

“可以在 Windows、Linux、macOS 编译运行”不等于每一种外部模拟器组合都已经在当前物理主机实测。部署前仍应在目标 OS、CPU 架构和运行时组合上执行 smoke test。

## 适用场景

TaskForkerLib 面向本机、互相信任进程之间的低延迟双向 RPC，典型用途包括：

- 把 CPU 密集型、易崩溃或需要独立生命周期的工作隔离到子进程；
- 服务端调用客户端注册的 peer、回调对象或 delegate；
- 在两个进程之间共享远程对象能力，而不是复制可变对象图；
- 跨 Wine、WSL、Box64、Box86 组合启动客户端，并在宿主与 guest 之间转换路径；
- 通过心跳、退出检测和重启策略守护长期运行的客户端任务；
- 使用 `DummyObject` 或 `RemoteInvoker` 操作只在对端加载的类型。

它不是面向不可信公网的通用分布式 RPC 框架，也不替代身份认证、授权、TLS、持久化消息、跨节点服务发现或业务级故障恢复。

## 能力边界

### 跨进程反射

库支持跨进程可表达的 CLR 反射，包括：

- 对象构造；
- 方法、精确重载、泛型方法；
- `ref`/`out` 回写；
- 字段、属性、索引器；
- 委托、反向回调和事件；
- 类型、基类、接口、程序集、模块、成员和特性描述；
- 引用保持、释放以及最终 `Dispose`。

以下内容不能作为普通 RPC 数据跨进程传输：指针、函数指针、`ref struct`、开放泛型值、进程私有 runtime handle，以及直接携带当前进程状态的 `MemberInfo`/`Type` 对象。反射元数据使用稳定的 descriptor DTO 传输。

### 零拷贝

共享内存连接实现 `IFrameLeaseConnection`，`ObjectChannel` 可以直接在共享映射区读写完整协议帧。序列化、后台分发以及应用对象处理仍可能分配或复制，因此应把它理解为“帧租约路径可避免额外帧复制”，而不是所有 RPC 全链路绝对零拷贝。

### `const` 与按值传输

CLR 无法通用证明任意对象是 `const`。TaskForkerLib 使用明确契约代替猜测：

- 内置不可变值类型按值传输；
- 标记 `[RemoteByValue]` 且可由双方序列化器处理的类型按值传输；
- 其他复杂对象默认传远程句柄。

仅仅添加 `[MemoryPackable]` 不会让类型自动按值传输。

### 安全边界

当前内置传输面向互相信任的本机进程。库没有内置身份认证、调用授权、TLS 或 payload 加密；endpoint 名称也不是凭据。远程句柄允许调用对象成员，`DummyObject`/`RemoteInvoker` 还可访问非公开成员并在对端构造可加载类型，因此它们不构成不受信任插件的沙箱边界。

生产部署应让两端运行在受控账号和受控 IPC/loopback 环境中，只向可信对端注册必要服务。若同机存在不可信进程，应在应用协议中增加身份和权限检查，或提供带认证与加密的自定义 `ITransport`，并限制允许远程构造和反射的类型。

## 核心术语

| 术语 | 含义 |
|---|---|
| 对象拥有端 | 真正保存托管对象实例的进程 |
| 调用端 | 当前发起方法、属性、事件或反射操作的进程 |
| `RemoteHandleId` | 跨进程识别托管对象的句柄 |
| 接口代理 | `DispatchProxy` 生成的强类型接口对象 |
| `DummyObject` | 不要求预先知道接口的远程对象容器和反射入口 |
| `RemoteObjectReference` | 对一个远程句柄的轻量包装，可再投影为接口 |
| `RemoteHandleLease` | 一份句柄引用的保持和释放凭证 |
| 快照 | 一次性按值副本，传输后两侧互不自动同步 |
| Guardian | 负责环境握手、心跳、断线和重启策略的两端宿主 |
| `ObjectChannel` | 双向对象 RPC、事件、委托和引用操作的核心通道 |
