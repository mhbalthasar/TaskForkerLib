# 远程句柄、引用计数与生命周期

[上一章：RemoteInvoker](12-remote-invoker.md) | [返回目录](README.md) | [下一章：传输](14-transports.md)

远程对象系统的正确性很大程度取决于释放责任。不要依赖 GC 在某个确定时刻回收远程对象。

## 句柄和对象的关系

在对象拥有端，`RemoteObjectManager` 维护：

```text
RemoteHandleId -> managed object
managed object -> RemoteHandleId
RemoteHandleId -> reference count
service name -> RemoteHandleId
```

同一个对象重复 `Register` 会得到同一个句柄。瞬态对象的最终引用归零后会从管理器注销。

## 哪些类型持有 lease

| 类型 | 释放方式 |
|---|---|
| 强类型接口代理 | 转换为 `IRemoteProxy` 后 `DisposeAsync()` |
| `DummyObject` | `DisposeAsync()` |
| `RemoteObjectReference` | `DisposeAsync()` |
| `RemoteDelegate<T>` | `DisposeAsync()` |
| `RemoteHandleLease` | `DisposeAsync()` |
| 手工 `RetainAsync` | 对应 `ReleaseAsync()` |

## 释放接口代理

业务接口通常不继承 `IDisposable`，但生成的代理实现 `IRemoteProxy`：

```csharp
IWorker worker = factory.CreateWorker();
await using var lease = (IRemoteProxy)worker;

await worker.RunAsync();
```

或者：

```csharp
try
{
    await worker.RunAsync();
}
finally
{
    await ((IRemoteProxy)worker).DisposeAsync();
}
```

释放后再次调用代理会抛 `ObjectDisposedException`。

## Keep 创建独立引用

```csharp
var original = await RemoteInvoker.CreateAsync(
    channel, typeof(RemoteWidget), "demo");

var kept = await original.KeepAsync();

await original.DisposeAsync();

try
{
    await kept.InvokeAsync("Run", typeof(void));
}
finally
{
    await kept.DisposeAsync();
}
```

`Keep`/`KeepAsync` 不是返回同一个 wrapper，而是创建持有同一 handle 的新 lease。

## As<T> 也创建独立引用

```csharp
await using var dummy = new DummyObject(channel, handle);
IWorker worker = dummy.As<IWorker>();

try
{
    await worker.RunAsync();
}
finally
{
    await ((IRemoteProxy)worker).DisposeAsync();
}
```

必须同时释放 `dummy` 和 `worker`。

## 最终释放时的对象处置

默认 `RemoteObjectDisposalPolicy.DisposeOnFinalRelease`：

1. 远端最后一个 lease 发送 `ObjectDestroy`。
2. 拥有端引用计数归零。
3. 瞬态对象从 manager 注销。
4. 若实现 `IAsyncDisposable`，调用 `DisposeAsync`。
5. 否则若实现 `IDisposable`，调用 `Dispose`。

如果同时实现两者，当前实现优先 `IAsyncDisposable.DisposeAsync`。

默认策略也适用于作为参数导出的本地对象。对端最后一份代理释放后，manager 可以处置该对象，即使对象拥有端的应用代码仍保存普通 CLR 引用。导出 disposable 对象等于把“最终远程引用归零时的处置权”交给 manager；应用自有资源应使用非 disposable adapter、额外本地 `RemoteHandleLease`，或手工创建 `RemoteObjectDisposalPolicy.Never` 的 manager。

远程代理的 `DisposeAsync()` 只等待 `ObjectDestroy` 帧按顺序发送完成；当前协议没有对应的销毁确认帧，因此它不保证对象拥有端的 `DisposeAsync()` 已经完成。若业务必须确认清理结果，应定义显式的 `CloseAsync`/`ShutdownAsync` RPC，等待它成功后再释放代理。

对象拥有端在处理 `ObjectDestroy` 时会直接执行最终 `DisposeAsync`/`Dispose`。导出对象的清理逻辑必须幂等、快速且不抛异常：耗时清理会阻塞该通道继续读帧，清理异常可能结束读循环并关闭连接。较重的收尾工作应由对象自行排入后台队列，并通过显式业务 API 提供完成确认。

## 命名服务被固定

通过 `RegisterService` 注册的命名服务不会因为客户端释放所有代理而删除。它保持可查找，直到拥有端显式 unregister 或应用宿主结束。

使用 builder 时，本地 manager 不直接暴露给 `ServerGuardian` 的使用者，因此应用仍应保存自己创建的服务实例，并在宿主关闭时按自身生命周期处置：

```csharp
var service = new MyService();
await using var server = TaskForker.CreateServer()
    .RegisterService<IMyService>("my.service", service)
    .Build();

try
{
    await server.StartAsync();
    await RunHostAsync();
}
finally
{
    await server.StopAsync();
    await service.DisposeAsync();
}
```

## 需要拥有 manager 的高级宿主

```csharp
var manager = new RemoteObjectManager();
RemoteHandleId serviceHandle =
    manager.RegisterService<IMyService>("my.service", service);

var transport = TransportFactory.CreateDefault()
    .Create(TransportType.TcpLoopback);

await using var server = new ServerGuardian(
    transport,
    manager,
    serializer: null,
    config: config);

server.Endpoint = endpoint;
try
{
    await server.StartAsync();
    await RunHostAsync();
}
finally
{
    // 应用自定义：拒绝新业务调用，并等待自己的 in-flight 计数归零。
    await StopAcceptingAndDrainAsync(service);

    // 再关闭客户端通道，最后注销和处置服务。
    await server.StopAsync();
    await manager.UnregisterAsync(serviceHandle);
}
```

实际代码应保存 `RegisterService` 返回的 `serviceHandle`。`StopAcceptingAndDrainAsync` 代表应用自己的静默协议或 in-flight 计数；库不提供这个通用业务方法。`ServerGuardian.StopAsync()` 会关闭通道，但不会作为任意后台用户方法已经结束的通用 quiescence barrier。不要在服务仍接收调用、在途调用未排空或远端仍在使用对象时强制 unregister。

## 禁止自动 Dispose

某些对象由外部容器拥有，可选择：

```csharp
var manager = new RemoteObjectManager(
    disposalPolicy: RemoteObjectDisposalPolicy.Never);
```

此策略只禁止 manager 调用对象的 dispose；句柄仍会注销。资源处置完全由应用负责。

顶层 server/client builder 当前不公开 disposal policy 设置。要使用 `Never`，需手工创建 `RemoteObjectManager`，再传给 `ServerGuardian`、`ClientGuardian` 或直接构造 `ObjectChannel`。

## Finalizer 只是兜底

`RemoteHandleLease` 有 finalizer，但它只能尽力排队释放：

- 无法保证执行时间；
- 进程退出时不保证消息发出；
- 通道可能已经关闭；
- 网络错误可能让释放无法到达。

生产代码必须以 `using`、`await using` 或 `finally` 做确定释放。

## 连接断开清理

底层连接读循环结束时会：

- 归还该连接尚保留的本地对象引用；
- 清空 delegate 表；
- 移除远程事件桥；
- 清空远程 delegate lease 跟踪。

`ObjectChannel.DisposeAsync()` 还会取消尚未完成的调用。普通断线本身不立即取消 pending RPC；尤其当客户端设置 `AutoTerminateOnLost = false` 时，调用可能继续等待内部调用超时，直到应用执行 `StopAsync()`/`DisposeAsync()`。这类清理可以避免异常断线永久保留对象，但不能替代正常业务注销。

## 委托参数的特殊边界

普通 RPC 参数中的 delegate proxy 当前没有独立可见 lease；源端 callback 句柄通常到连接清理时回收。长连接中反复传临时 lambda 会增加保留对象数量。

需要大量动态订阅时使用接口回调对象，并让接收端在 `Detach` 时释放 `IRemoteProxy`。

## 事件生命周期

- 事件绑定会强引用 handler，必须显式解除。
- `DummyObject` 和异侧接口代理会在自身 dispose 时尝试解除已经跟踪的远程事件。
- 同侧接口代理的事件访问走本地反射快路径，不进入远程事件跟踪表；dispose 不会替应用执行本地 `-=`。
- 断线会从事件源对象移除该连接安装的 wrapper。
- 不要重复订阅同一个 delegate 实例。

## 循环引用

远程循环不会被 CLR 跨进程 GC 自动识别：

```text
Client object A -> remote proxy B
Server object B -> remote proxy A
```

这类循环必须由业务协议打断，例如 `Close`、`Detach`、`DisposeSession`。连接断开会最终清理，但长连接上循环可以永久存活。

## 生命周期检查清单

- 谁创建代理？
- 谁负责最终 `DisposeAsync`？
- 参数代理只用一次，接收端是否在 `finally` 释放？
- 保存的客户端 peer 是否有 `Unregister`？
- 事件是否保存 handler 并执行 `-=`？
- `KeepAsync` 创建的额外引用是否有对应释放？
- `As<T>()` 创建的接口视图是否独立释放？
- 应用关闭时命名服务由谁处置？
- 异常断线后业务字典是否移除失效代理？
