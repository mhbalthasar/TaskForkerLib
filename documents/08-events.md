# 事件监听、触发与解除订阅

[上一章：回调](07-callbacks.md) | [返回目录](README.md) | [下一章：远程对象](09-remote-objects.md)

## 强类型远程事件

共享接口：

```csharp
public interface ICounter
{
    int Value { get; }
    void Increment();
    event Action<int> ValueChanged;
}
```

客户端订阅服务端对象：

```csharp
Action<int> handler = value =>
    Console.WriteLine($"Remote value: {value}");

counter.ValueChanged += handler;
try
{
    counter.Increment();
}
finally
{
    counter.ValueChanged -= handler;
}
```

必须保存并在 `-=` 时使用同一个 delegate 实例。下面的代码不能正确解除原 lambda：

```csharp
counter.ValueChanged += value => Console.WriteLine(value);
counter.ValueChanged -= value => Console.WriteLine(value); // 新 delegate，不是原实例
```

## 强类型事件的确认语义

接口代理的 `+=` 和 `-=` 是同步 CLR 事件访问器，内部启动异步绑定或解绑；它们不会把远端 accessor 错误直接抛回当前语句。通道会保持事件绑定与后续 RPC 的线序，因此同一通道上紧接着触发事件的方法不会越过已发送的绑定。

需要确定知道远端 add/remove accessor 已经执行，或需要获得绑定错误时，使用 `DummyObject` 的异步 API。

## 使用 DummyObject 确认绑定

```csharp
await using var target = new DummyObject(channel, handle);

var received = new TaskCompletionSource<int>(
    TaskCreationOptions.RunContinuationsAsynchronously);

Action<int> handler = value => received.TrySetResult(value);

await target.AddEventHandlerAsync("Changed", handler);
try
{
    await target.InvokeAsync("SetValue", typeof(void), 42);
    int value = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
}
finally
{
    await target.RemoveEventHandlerAsync("Changed", handler);
}
```

`AddEventHandlerAsync` 和 `RemoveEventHandlerAsync` 会等待远端返回绑定确认或错误。

## 非公开事件

```csharp
using System.Reflection;

BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

await target.AddEventHandlerAsync("Hidden", handler, flags);
try
{
    await target.InvokeAsync("RaiseHidden", typeof(void), 10);
}
finally
{
    await target.RemoveEventHandlerAsync("Hidden", handler, flags);
}
```

## 服务端监听客户端事件

先把客户端对象传给服务端：

```csharp
public interface IClientMonitor
{
    event Action<string> Activity;
    void Ping();
}

public interface IMonitorService
{
    void Attach(IClientMonitor monitor);
    void Detach();
}
```

服务端收到代理后订阅：

```csharp
private IClientMonitor? _monitor;
private Action<string>? _handler;

public void Attach(IClientMonitor monitor)
{
    Detach();
    _monitor = monitor;
    _handler = message => Console.WriteLine($"Client activity: {message}");
    _monitor.Activity += _handler;
}

public void Detach()
{
    if (_monitor != null && _handler != null)
        _monitor.Activity -= _handler;

    if (_monitor is IRemoteProxy proxy)
        proxy.Dispose();

    _monitor = null;
    _handler = null;
}
```

客户端本地触发 `Activity` 后，处理器在服务端执行。

## 不要重复订阅同一个 delegate 实例

当前事件 callback-handle 映射对同一 `对象句柄 + 事件名 + delegate 实例` 只保存一个值。重复执行：

```csharp
counter.ValueChanged += handler;
counter.ValueChanged += handler;
```

会让精确解绑只能定位最后一次映射，之前的重复订阅可能保留到连接清理。应用层应防止同一实例重复订阅。

## 事件参数中的对象

复杂事件参数同样按句柄传输：

```csharp
event Action<string, IJob> JobCreated;
```

处理器收到的 `IJob` 是远程代理。若处理器要长期保存它，应明确拥有并最终释放；若只临时检查，也应根据契约所有权约定处理其 lease。

## 事件的执行模型

- 远端事件触发是单向异步消息，没有业务返回值确认。
- 同一通道的事件按顺序调度；慢处理器会延迟后续事件。
- 普通 RPC 和 callback 可能与事件并发执行。
- 事件源侧发送失败不会作为原事件调用的异常可靠返回。
- UI 处理器需要切换到 UI Dispatcher。
- 避免 `async void`；需要等待结果的操作应使用异步 RPC callback，而不是事件。

## 自动清理

- `DummyObject.DisposeAsync()` 会先解绑它跟踪的事件，再释放句柄。
- 异侧接口代理转换为 `IRemoteProxy` 后调用 `DisposeAsync()`，会解绑该代理已经跟踪的远程事件。
- 同侧接口代理走本地反射快路径，`+=` 不进入代理的远程事件跟踪表；因此释放同侧代理不会替应用执行对应的 `-=`。
- 连接关闭会移除源对象上的事件桥并清理本地 callback 表。

显式 `-=` 始终是首选，尤其是通过同侧命名服务取得代理时。它确定表达业务订阅结束，并避免处理器长期引用 UI 或其他大对象图。
