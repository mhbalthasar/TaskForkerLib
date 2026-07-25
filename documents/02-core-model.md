# 核心模型：值、句柄、代理与通道

[上一章：安装与项目组织](01-setup.md) | [返回目录](README.md) | [下一章：第一个 RPC](03-first-rpc.md)

## 分层架构

TaskForkerLib 的运行路径由应用契约一直落到具体传输。配置和 Launcher 负责创建运行环境，不会替代 RPC 通道本身：

```text
应用代码与共享契约
  IService.Method() / property / event / callback
                         |
TaskForker facade 与 builder
  TaskForkerServerBuilder / TaskForkerClientBuilder
                         |
Remoting
  interface proxy / DummyObject / RemoteInvoker
  RemoteObjectManager / RemoteHandleLease / ObjectChannel
                         |
Guardian
  环境 Ready/Ack / 心跳 / 正常断开 / 丢失检测 / 客户端重启
                         |
Protocol
  消息帧 / TypeClassifier / FastSerializer(MemoryPack)
                         |
TransportFactory 与具体连接
  Named Pipe | UDS | Shared Memory | Reliable UDP | TCP loopback

Configuration --------------------> builders / Guardian / Launcher
Launcher -------------------------> 原生、Wine、WSL、Box64、Box86 进程
```

各层的职责边界如下：

| 层 | 负责 | 不负责 |
|---|---|---|
| Facade/builder | 组合配置、传输、服务和 Guardian | 业务权限与契约版本协商 |
| Remoting | 双向调用、句柄物化、引用和反射 | 不可信进程隔离 |
| Guardian | 握手、心跳、断线分类和重启策略 | 任意业务任务的事务恢复 |
| Protocol | 帧、参数分类和序列化 | 证明普通可变对象是 `const` |
| Transport | 建立双向字节/帧连接 | 业务级认证、授权和 TLS |
| Launcher | 解析外部运行时并启动客户端 | 安装 Wine、WSL、Box64 或 Box86 |

## 一次调用中发生什么

假设客户端调用服务端的 `service.Process(input)`：

```text
客户端代码
  -> 强类型接口代理或 DummyObject
  -> ObjectChannel 对参数分类
     -> 快照类型：序列化值
     -> 复杂对象：注册本地对象并发送 RemoteHandleId
  -> 传输层发送请求
  -> 服务端 ObjectChannel 并发分发
  -> 在服务端对象上执行方法
  -> 返回快照或远程句柄
  -> 客户端物化为值、接口代理或 DummyObject
```

同一条 `ObjectChannel` 是双向的。服务端正在处理客户端请求时，可以通过收到的远程对象或委托再次调用客户端；读取循环不会等待用户方法结束后才处理下一条消息。

## 值快照

字符串、数值等明确的不可变值会直接序列化。例如：

```csharp
public interface ICalculator
{
    int Add(int left, int right);
    string Echo(string value);
}
```

`left`、`right`、返回的 `int` 和 `string` 都是副本。服务端无法通过修改它们改变客户端已有变量。

## 远程句柄

普通类、接口对象、委托和可变数组默认不复制对象内容，而是在对象拥有端注册：

```text
客户端对象 instance
  <-> Client RemoteObjectManager
  <-> RemoteHandleId
  <-> Server interface proxy / DummyObject
```

对端调用代理时，请求回到对象拥有端执行。因此“把本地对象传给服务端”并不是把整个对象图搬到服务端，而是把访问能力交给服务端。

## 接口代理

已知共享接口时，使用强类型代理：

```csharp
RemoteHandleId handle = ...;
ICalculator calculator = channel.ProxyGenerator.CreateProxy<ICalculator>(handle);
int result = calculator.Add(20, 22);
```

接口代理支持：

- 普通同步方法；
- `Task`、`Task<T>`、`ValueTask`、`ValueTask<T>`；
- 属性访问；
- 事件 `+=`/`-=`；
- `ref`/`out` 参数；
- 接口类型的参数和返回值；
- 同侧句柄直接调用。

`ProxyGenerator.CreateProxy<T>` 要求 `T` 是接口。它不能为具体 class 生成透明代理。

## DummyObject

不知道接口，或需要字段、非公开成员、精确重载和完整元数据时使用 `DummyObject`：

```csharp
await using var target = new DummyObject(channel, handle);

var value = await target.InvokeAsync("Add", typeof(int), 20, 22);
var type = await target.GetRemoteTypeInfoAsync();
```

`DummyObject` 仍然持有同一个远程句柄。它不是对远程对象的本地副本。

## RemoteInvoker

`RemoteInvoker` 接受 `ObjectChannel + RemoteHandleId`。它先检查句柄是否属于当前进程：

- 本地句柄：直接使用本地反射执行；
- 远端句柄：发送反射 RPC。

这使业务层可以用同一套调用代码处理本地对象和远程对象。

## 同侧返回的快速路径

句柄可能经过对端后再次返回对象拥有端。`ObjectChannel` 会先查询本地管理器；若句柄在本地存在，会返回原本的托管对象或直接调用，而不是再走一次 RPC。

## 服务与瞬态对象

| 对象类型 | 注册方式 | 生命周期 |
|---|---|---|
| 命名服务 | `RegisterService(name, instance)` | 固定在管理器中，远端释放代理不会删除服务 |
| 瞬态对象 | 方法返回普通复杂对象，或手工 `Register(instance)` | 最终远端引用释放后注销，并按策略调用 `Dispose` |
| 回调对象 | 作为接口参数传入 | 对端持有代理期间保留；连接关闭会清理剩余引用 |
| 委托参数 | 作为 `Action`/`Func` 参数传入 | 当前实现通常保留到连接清理，长连接应复用实例 |

## 选择哪种表示

| 已知条件 | 推荐表示 |
|---|---|
| 数据是小型不可变 DTO | `[RemoteByValue]` 快照 |
| 两端共享业务接口 | 强类型接口代理 |
| 不知道具体接口 | `DummyObject` |
| API 明确只需句柄包装 | `RemoteObjectReference` |
| 要把远端方法变成委托 | `RemoteDelegate<TDelegate>` |
| 需要本地/远端统一反射 | `RemoteInvoker` |

## 最重要的设计规则

1. 业务对象跨边界时优先暴露接口，不要把具体可变 class 当作 RPC 参数或返回类型。
2. 只有真正不可变且允许复制语义的数据才标记 `[RemoteByValue]`。
3. 每一个代理、`DummyObject`、远程委托或手工 lease 都要有明确释放点。
4. 不要在持有应用锁时进行可能反向回调的同步 RPC，以免形成应用级锁循环。
5. UI 应用必须把回调和事件切换到 UI Dispatcher；通道不承诺在 UI 线程执行处理器。
