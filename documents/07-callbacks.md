# 回调、委托与异步回调

[上一章：发送本地对象](06-pass-local-objects.md) | [返回目录](README.md) | [下一章：事件](08-events.md)

## 委托也是远程句柄

`Action`、`Func` 和自定义 delegate 默认不按值序列化。发送端保存真实委托，对端得到一个 delegate proxy。对端调用 proxy 时，请求返回委托拥有端执行。

## 定义回调契约

```csharp
public interface ICallbackService
{
    void Execute(Action<string> callback, string value);
    int Evaluate(Func<string, int> callback, string value);
    Task<string> ExecuteAsync(
        Func<string, Task<string>> callback,
        string value);

    void RegisterHandler(Action<string> handler);
    void TriggerHandler(string message);
}
```

## 一次性同步回调

客户端：

```csharp
callbackService.Execute(
    message => Console.WriteLine($"Callback in client: {message}"),
    "hello");

int length = callbackService.Evaluate(
    value => value.Length,
    "TaskForker");
```

服务端：

```csharp
public void Execute(Action<string> callback, string value)
{
    callback($"server:{value}");
}

public int Evaluate(Func<string, int> callback, string value)
{
    return callback(value);
}
```

`Func` 返回值会沿嵌套 RPC 返回服务端，再返回最初客户端。

## 异步回调

客户端：

```csharp
string result = await callbackService.ExecuteAsync(
    async value =>
    {
        await Task.Delay(50);
        return value.ToUpperInvariant();
    },
    "hello");
```

服务端：

```csharp
public async Task<string> ExecuteAsync(
    Func<string, Task<string>> callback,
    string value)
{
    return await callback(value);
}
```

通道会等待 `Task`、`Task<T>`、`ValueTask` 和 `ValueTask<T>` 完成，再发送结果。

## 对端保存并稍后触发

```csharp
private Action<string>? _handler;

public void RegisterHandler(Action<string> handler)
{
    _handler = handler;
}

public void TriggerHandler(string message)
{
    _handler?.Invoke(message);
}
```

客户端必须保持连接。服务端随后从定时器、GUI 操作或其他请求调用 `_handler` 时，客户端代码会执行。

## 当前委托参数的生命周期边界

普通 RPC 参数中的 delegate proxy 当前没有独立公开 lease。发送端为委托保留的句柄通常在连接关闭时统一清理，而不是在一次调用结束或服务端把字段设为 `null` 时立即回收。

因此长连接应遵守：

1. 复用少量稳定的 callback 实例。
2. 不要在高频调用中不断创建临时 lambda。
3. 需要频繁注册和注销时，改用一个可显式释放的回调对象接口。

推荐的可控替代：

```csharp
public interface INotificationSink
{
    void Notify(string message);
}

public interface INotificationService
{
    void Attach(INotificationSink sink);
    void Detach();
}
```

服务端收到的 `INotificationSink` 是 `IRemoteProxy`，可以在 `Detach` 时显式 `DisposeAsync`。

## 从远程方法创建强类型 delegate

这与“把本地 callback 传给对方”方向相反：它把远端对象的方法包装成本地可调用的 delegate。

```csharp
await using var remoteDelegate =
    await target.CreateDelegateAsync<Func<int, int>>(
        "Double",
        [typeof(int)]);

int result = remoteDelegate.Value(21);
```

`RemoteDelegate<TDelegate>` 有独立句柄租约，必须释放。泛型方法可额外传 `genericTypeArguments`。

## 回调参数也可以是远程对象

```csharp
public interface ICallbackService
{
    Task<bool> ValidateAsync(
        IJob job,
        Func<IJob, Task<bool>> validator);
}
```

回调收到的 `IJob` 可能是另一个远程代理。若只在本次 callback 中使用且不保存，应根据所有权设计释放它；不要无条件释放一个仍由其他代码使用的共享代理。

## 异常和超时

- callback 抛出的异常会以远程错误返回调用方，调用方收到 `RemoteException`。
- 当前只保留错误消息，不重建原异常类型和远端堆栈。
- 委托调用等待上限为 30 秒。
- 调用超时不会自动取消已经在委托拥有端运行的用户代码。

需要业务取消时，把 cancellation 表达成你自己的契约，例如 `Cancel(operationId)` 或可远程调用的 cancellation object；不要传 `CancellationToken` 并假设其进程内状态可以共享。

## UI 回调

回调运行在通道后台任务上，不带 Avalonia、WPF、WinForms 或 MAUI 的 UI synchronization context：

```csharp
Action<string> handler = message =>
    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        _status.Text = message);
```

避免 `async void` callback。需要等待完成和传播异常时使用 `Func<..., Task>`。

