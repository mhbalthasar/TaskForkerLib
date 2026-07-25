# 常见任务速查

[上一章：异常、诊断、测试与故障排除](17-troubleshooting.md) | [返回目录](README.md) | [下一章：公共 API 速查](19-api-reference.md)

本章只给出可复制的最小配方。示例中的服务端和客户端都显式使用完全相同的 `endpoint`；共享接口应放在双方共同引用的契约项目中。

## 1. 普通 RPC

共享契约：

```csharp
namespace Recipes.Contracts;

public interface ICalculator
{
    int Add(int left, int right);
    Task<string> EchoAsync(string message);
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45910/recipe-basic-rpc";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<ICalculator>("calculator", new Calculator())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class Calculator : ICalculator
{
    public int Add(int left, int right) => left + right;

    public Task<string> EchoAsync(string message) =>
        Task.FromResult($"server:{message}");
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45910/recipe-basic-rpc";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel
    ?? throw new InvalidOperationException("Client channel is unavailable.");
var handle = await channel.LookupServiceAsync("calculator")
    ?? throw new InvalidOperationException("Service 'calculator' was not found.");
var calculator = channel.ProxyGenerator.CreateProxy<ICalculator>(handle);

try
{
    Console.WriteLine(calculator.Add(19, 23));
    Console.WriteLine(await calculator.EchoAsync("hello"));
}
finally
{
    await ((IRemoteProxy)calculator).DisposeAsync();
    await client.StopAsync();
}
```

## 2. 把本地接口对象传给对方函数

非快照对象会自动注册为本地句柄。形参应使用共享接口，不要使用具体 class。

共享契约：

```csharp
namespace Recipes.Contracts;

public interface IDataProvider
{
    string Read(string key);
}

public interface IDataConsumer
{
    string Consume(IDataProvider provider, string key);
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45911/recipe-local-object";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<IDataConsumer>("consumer", new DataConsumer())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class DataConsumer : IDataConsumer
{
    public string Consume(IDataProvider provider, string key)
    {
        try
        {
            // 这里会反向调用到 provider 真正存在的客户端进程。
            return $"server received: {provider.Read(key)}";
        }
        finally
        {
            // 本配方只使用一次，因此接收端立即释放收到的远程代理。
            if (provider is IRemoteProxy remote)
                remote.Dispose();
        }
    }
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45911/recipe-local-object";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("consumer")
    ?? throw new InvalidOperationException("Service 'consumer' was not found.");
var consumer = channel.ProxyGenerator.CreateProxy<IDataConsumer>(handle);

try
{
    // LocalDataProvider 自动导出为远程句柄，无需先手工 Register。
    Console.WriteLine(consumer.Consume(new LocalDataProvider(), "demo"));
}
finally
{
    await ((IRemoteProxy)consumer).DisposeAsync();
    await client.StopAsync();
}

sealed class LocalDataProvider : IDataProvider
{
    public string Read(string key) => $"client:{key}";
}
```

如果服务端需要长期保存 `provider`，不要在 `Consume` 中释放；应在契约中增加对应的注销方法，并在注销时释放 `IRemoteProxy`。

## 3. 服务端回调客户端对象

Guardian 模式下，服务端没有公开的“按客户端取 `ObjectChannel`”入口。标准做法是客户端先把本地 peer 注册给服务端，服务端保存代理后再主动调用。

共享契约：

```csharp
namespace Recipes.Contracts;

public interface IClientPeer
{
    void Receive(string message);
}

public interface IClientHub
{
    void RegisterClient(IClientPeer peer);
    void PushToClient(string message);
    void UnregisterClient();
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45912/recipe-client-peer";

var hub = new ClientHub();

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<IClientHub>("client-hub", hub)
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class ClientHub : IClientHub
{
    private readonly object _gate = new();
    private IClientPeer? _peer;

    public void RegisterClient(IClientPeer peer)
    {
        IClientPeer? previous;
        lock (_gate)
        {
            previous = _peer;
            _peer = peer;
        }
        Release(previous);
    }

    public void PushToClient(string message)
    {
        IClientPeer peer;
        lock (_gate)
            peer = _peer ?? throw new InvalidOperationException("No client is registered.");

        // 此方法也可以由服务端的定时器、GUI 命令或后台任务调用。
        peer.Receive(message);
    }

    public void UnregisterClient()
    {
        IClientPeer? previous;
        lock (_gate)
        {
            previous = _peer;
            _peer = null;
        }
        Release(previous);
    }

    private static void Release(IClientPeer? peer)
    {
        if (peer is IRemoteProxy remote)
            remote.Dispose();
    }
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45912/recipe-client-peer";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("client-hub")
    ?? throw new InvalidOperationException("Service 'client-hub' was not found.");
var hub = channel.ProxyGenerator.CreateProxy<IClientHub>(handle);

try
{
    hub.RegisterClient(new ClientPeer());
    hub.PushToClient("hello from server");
}
finally
{
    // 先让服务端释放它保存的客户端代理，再释放服务代理和通道。
    try { hub.UnregisterClient(); }
    finally
    {
        await ((IRemoteProxy)hub).DisposeAsync();
        await client.StopAsync();
    }
}

sealed class ClientPeer : IClientPeer
{
    public void Receive(string message) =>
        Console.WriteLine($"Client callback: {message}");
}
```

回调在后台线程执行。Avalonia、WinForms、WPF 等 GUI 必须在 `Receive` 中切换到 UI Dispatcher。

## 4. 传递同步或异步委托回调

共享契约：

```csharp
namespace Recipes.Contracts;

public interface ICallbackService
{
    int Execute(Func<string, int> callback, string value);
    Task<string> ExecuteAsync(Func<string, Task<string>> callback, string value);
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45913/recipe-delegate";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<ICallbackService>("callbacks", new CallbackService())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class CallbackService : ICallbackService
{
    public int Execute(Func<string, int> callback, string value) => callback(value);

    public Task<string> ExecuteAsync(
        Func<string, Task<string>> callback,
        string value) => callback(value);
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45913/recipe-delegate";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("callbacks")
    ?? throw new InvalidOperationException("Service 'callbacks' was not found.");
var service = channel.ProxyGenerator.CreateProxy<ICallbackService>(handle);

try
{
    int length = service.Execute(value => value.Length, "hello");
    string upper = await service.ExecuteAsync(
        async value =>
        {
            await Task.Delay(25);
            return value.ToUpperInvariant();
        },
        "hello");

    Console.WriteLine($"{length}, {upper}");
}
finally
{
    await ((IRemoteProxy)service).DisposeAsync();
    await client.StopAsync();
}
```

长连接中应复用 callback 实例。若服务端保存 callback，应同时提供注销方法，让服务端丢弃该 delegate；断开通道会清理连接级委托状态。

## 5. 订阅远程事件

共享契约：

```csharp
namespace Recipes.Contracts;

public interface ICounterService
{
    int Value { get; }
    event Action<int>? Changed;
    void SetValue(int value);
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45914/recipe-event";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<ICounterService>("counter", new CounterService())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class CounterService : ICounterService
{
    public int Value { get; private set; }
    public event Action<int>? Changed;

    public void SetValue(int value)
    {
        Value = value;
        Changed?.Invoke(value);
    }
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45914/recipe-event";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("counter")
    ?? throw new InvalidOperationException("Service 'counter' was not found.");
var counter = channel.ProxyGenerator.CreateProxy<ICounterService>(handle);
var received = new TaskCompletionSource<int>(
    TaskCreationOptions.RunContinuationsAsynchronously);
Action<int> handler = value => received.TrySetResult(value);

counter.Changed += handler;
try
{
    counter.SetValue(42);
    Console.WriteLine(await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
}
finally
{
    // 解除订阅必须使用与 += 相同的 delegate 实例。
    counter.Changed -= handler;
    await ((IRemoteProxy)counter).DisposeAsync();
    await client.StopAsync();
}
```

强类型 `+=`/`-=` 是同步访问器。需要等待远端确认、观察绑定错误或监听非公开事件时，改用 [`DummyObject.AddEventHandlerAsync`](11-dummyobject.md#事件)。

## 6. 服务端返回远程接口对象

共享契约：

```csharp
namespace Recipes.Contracts;

public interface IWorkerFactory
{
    IWorker Create(string name);
}

public interface IWorker
{
    string Name { get; }
    string Run(string input);
}
```

服务端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45915/recipe-return-object";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<IWorkerFactory>("worker-factory", new WorkerFactory())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class WorkerFactory : IWorkerFactory
{
    public IWorker Create(string name) => new Worker(name);
}

sealed class Worker(string name) : IWorker, IDisposable
{
    public string Name { get; } = name;
    public string Run(string input) => $"{Name}:{input}";
    public void Dispose() => Console.WriteLine($"Disposed worker '{Name}'.");
}
```

客户端：

```csharp
using Recipes.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45915/recipe-return-object";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("worker-factory")
    ?? throw new InvalidOperationException("Service 'worker-factory' was not found.");
var factory = channel.ProxyGenerator.CreateProxy<IWorkerFactory>(handle);

try
{
    IWorker worker = factory.Create("job-1");
    try
    {
        Console.WriteLine(worker.Run("input"));
    }
    finally
    {
        // Worker 是瞬态远程对象；最终引用释放后，服务端会 Dispose 它。
        await ((IRemoteProxy)worker).DisposeAsync();
    }
}
finally
{
    await ((IRemoteProxy)factory).DisposeAsync();
    await client.StopAsync();
}
```

普通强类型服务实现应返回接口或 `object`。不要在 RPC 契约中返回非快照具体 class，也不要要求服务实现直接构造 `DummyObject`/`RemoteObjectReference`；这两者是调用端通过反射入口选择的句柄包装视图。

## 7. 把命名服务句柄转成 DummyObject

此配方不要求客户端共享业务接口，只要求客户端知道需要调用的成员名称和签名。

服务端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45916/recipe-dummy-service";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService("reflection.target", new ReflectionTarget())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class ReflectionTarget
{
    public string Name { get; set; } = "server-target";
    public string Greet(string recipient) => $"{Name}: hello {recipient}";
}
```

客户端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;

const string endpoint = "taskforker://127.0.0.1:45916/recipe-dummy-service";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("reflection.target")
    ?? throw new InvalidOperationException("Service 'reflection.target' was not found.");

await using (var target = new DummyObject(channel, handle))
{
    await target.SetPropertyAsync("Name", typeof(string), "renamed");
    var result = await target.InvokeAsync("Greet", typeof(string), "client");
    Console.WriteLine((string?)result);
}

await client.StopAsync();
```

释放 `DummyObject` 只释放当前客户端的句柄引用。命名服务仍由服务端固定，不会因为客户端释放而销毁。

## 8. 使用 RemoteInvoker 在远端构造对象

待构造类型必须位于双方都引用、且对端可以加载的程序集。该类型不能被标记为按值快照，否则构造结果不会作为远程对象句柄返回。

双方共享的类型：

```csharp
namespace Recipes.Shared;

public sealed class RemoteWidget : IDisposable
{
    public RemoteWidget(string name) => Name = name;

    public string Name { get; set; }
    public string Describe() => $"widget:{Name}";
    public void Dispose() => Console.WriteLine($"Disposed '{Name}'.");
}
```

服务端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45917/recipe-remote-create";

// Server 项目必须引用包含 Recipes.Shared.RemoteWidget 的程序集。
await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);
```

客户端：

```csharp
using Recipes.Shared;
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;

const string endpoint = "taskforker://127.0.0.1:45917/recipe-remote-create";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
await using (var widget = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string)],
    ["created-on-server"]))
{
    var description = await widget.InvokeAsync("Describe", typeof(string));
    Console.WriteLine((string?)description);
}

// 最终 DummyObject 引用释放后，服务端 RemoteWidget.Dispose() 被调用。
await client.StopAsync();
```

构造函数存在重载、参数含 `null` 或需要非公开构造函数时，使用带 `constructorParameterTypes` 和 `BindingFlags` 的精确重载。详见[远程构造](10-remote-construction.md)。

## 9. 使用 RemoteInvoker 处理 ref 和 out

精确调用会把 `ref`/`out` 结果写回传入的同一个 `object?[]`。必须保存这个数组变量。

服务端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45918/recipe-ref-out";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService("transformer", new Transformer())
    .Build();

await server.StartAsync();
await Task.Delay(Timeout.Infinite);

sealed class Transformer
{
    public int Transform(ref int value, out string description)
    {
        value += 8;
        description = $"value:{value}";
        return value * 2;
    }
}
```

客户端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;

const string endpoint = "taskforker://127.0.0.1:45918/recipe-ref-out";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var channel = client.Channel!;
var handle = await channel.LookupServiceAsync("transformer")
    ?? throw new InvalidOperationException("Service 'transformer' was not found.");

await using (var transformer = new DummyObject(channel, handle))
{
    object?[] arguments = [4, null];
    var result = await transformer.InvokeAsync(
        "Transform",
        typeof(int),
        [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()],
        genericTypeArguments: null,
        arguments);

    Console.WriteLine($"return = {(int)result!}");
    Console.WriteLine($"ref = {(int)arguments[0]!}");
    Console.WriteLine($"out = {(string)arguments[1]!}");
}

await client.StopAsync();
```

## 10. 使用 PathConverter

`ToHost` 把某个虚拟环境中的 guest 路径转换为其宿主路径，`ToGuest` 执行反向转换。未检测到虚拟化时，两者原样返回输入。

服务端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Launcher;

const string endpoint = "taskforker://127.0.0.1:45919/recipe-path-converter";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .Build();

server.ClientConnected += (_, clientId) =>
{
    // ClientConnected 在环境描述握手完成后触发。
    PathConverter clientPaths = server.GetPathConverter(clientId);
    Console.WriteLine($"Client virtualized: {clientPaths.IsVirtualized}");
    Console.WriteLine(clientPaths.ToHost(@"C:\work\data.txt"));
    Console.WriteLine(clientPaths.ToGuest("/srv/work/data.txt"));
};

await server.StartAsync();
await Task.Delay(Timeout.Infinite);
```

客户端：

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Launcher;

const string endpoint = "taskforker://127.0.0.1:45919/recipe-path-converter";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

// 当前客户端进程自身的环境。
PathConverter localPaths = client.PathConverter;
Console.WriteLine(localPaths.ToHost(@"C:\work\data.txt"));
Console.WriteLine(localPaths.ToGuest("/srv/work/data.txt"));

// 对端服务进程在环境握手中公布的环境。
PathConverter serverPaths = client.Channel!.RemotePathConverter;
Console.WriteLine($"Server virtualized: {serverPaths.IsVirtualized}");

await client.StopAsync();
```

`PathConverter` 只转换同一文件在 guest/host 命名空间中的路径，不复制文件，也不验证文件是否存在。显式配置 `HostRoot`/`GuestRoot` 时优先按根映射转换；否则按 Wine 或 WSL 规则转换。

## 释放检查清单

- 服务发现得到的接口代理：转换为 `IRemoteProxy` 后调用 `DisposeAsync()`。
- 服务端返回的瞬态接口对象：使用完立即释放其 `IRemoteProxy`。
- `DummyObject`、`RemoteObjectReference`、`RemoteDelegate<T>`：使用 `await using` 或 `DisposeAsync()`。
- 服务端长期保存的客户端对象：契约必须提供注销流程，注销时释放收到的 `IRemoteProxy`。
- 远程事件：先用同一个 delegate 实例解除订阅，再释放对象代理。
- `KeepAsync()` 或 `As<T>()` 创建的每一份独立引用都必须分别释放。
- 最后再调用 `ClientGuardian.StopAsync()` 或释放 Guardian。
