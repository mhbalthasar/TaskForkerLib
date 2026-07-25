# 双向 RPC 与跨进程互调用

[上一章：契约与数据](04-contracts-and-data.md) | [返回目录](README.md) | [下一章：发送本地对象](06-pass-local-objects.md)

## 双向的准确含义

客户端和服务端共用全双工 `ObjectChannel`。任一侧只要持有对方对象的句柄代理，就可以主动调用该对象。常见路径是：

```text
客户端 -> 服务端命名服务
服务端 -> 客户端注册的 peer 对象
任一侧 -> 对方传入的 delegate
任一侧 -> 对方对象的事件处理器
```

`ClientGuardian` 公开当前 `Channel`，而 `ServerGuardian` 当前不公开每个客户端的 `ObjectChannel`。因此在 Guardian 模式下，服务端主动调用客户端应使用“客户端 peer 注册握手”，而不是尝试从 `ServerGuardian` 直接查找客户端服务。

## 定义双向契约

```csharp
namespace MyProduct.Contracts;

public interface IHubService
{
    string RegisterClient(string clientId, IClientPeer peer);
    string RoundTrip(string clientId, string input);
    void PushToClient(string clientId, string message);
    void UnregisterClient(string clientId);
}

public interface IClientPeer
{
    string ClientName { get; }
    string Transform(string value);
    void Receive(string message);
}
```

`IHubService` 实例存在服务端。`IClientPeer` 实例存在客户端。

## 服务端保存客户端代理

```csharp
using System.Collections.Concurrent;
using MyProduct.Contracts;
using TaskForkerLib.Abstractions;

public sealed class HubService : IHubService, IDisposable
{
    private readonly ConcurrentDictionary<string, IClientPeer> _clients = new();

    public string RegisterClient(string clientId, IClientPeer peer)
    {
        if (_clients.TryGetValue(clientId, out var previous) &&
            previous is IRemoteProxy oldProxy)
        {
            oldProxy.Dispose();
        }

        _clients[clientId] = peer;

        // 这是嵌套反向 RPC：服务端正在处理注册请求，同时调用客户端属性。
        return peer.ClientName;
    }

    public string RoundTrip(string clientId, string input)
    {
        return GetPeer(clientId).Transform(input);
    }

    public void PushToClient(string clientId, string message)
    {
        GetPeer(clientId).Receive(message);
    }

    public void UnregisterClient(string clientId)
    {
        if (_clients.TryRemove(clientId, out var peer) && peer is IRemoteProxy proxy)
            proxy.Dispose();
    }

    public void Dispose()
    {
        foreach (var clientId in _clients.Keys)
            UnregisterClient(clientId);
    }

    private IClientPeer GetPeer(string clientId) =>
        _clients.TryGetValue(clientId, out var peer)
            ? peer
            : throw new KeyNotFoundException($"Client '{clientId}' is not registered.");
}
```

服务端收到的 `peer` 是接口代理。调用 `peer.Transform` 或 `peer.Receive` 时，代码在客户端对象拥有端执行。

## 启动服务端

```csharp
const string endpoint = "taskforker://127.0.0.1:45841/bidirectional";
var hubService = new HubService();

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<IHubService>("hub", hubService)
    .Build();

await server.StartAsync();
```

命名服务不会因为某个客户端释放代理而自动销毁。应用宿主仍应在最终停止时处置自己创建的 `hubService`。

## 客户端注册本地 peer

```csharp
public sealed class ClientPeer : IClientPeer
{
    public ClientPeer(string clientName) => ClientName = clientName;

    public string ClientName { get; }

    public string Transform(string value) =>
        $"{ClientName}:{value.ToUpperInvariant()}";

    public void Receive(string message) =>
        Console.WriteLine($"Server pushed: {message}");
}
```

连接并直接传入本地对象：

```csharp
await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

client.AutoTerminateOnLost = false;
await client.ConnectAsync(endpoint);

var handle = await client.Channel!.LookupServiceAsync("hub")
    ?? throw new InvalidOperationException("Service 'hub' was not found.");

var hub = client.Channel.ProxyGenerator.CreateProxy<IHubService>(handle);
var peer = new ClientPeer("desktop-1");

try
{
    // peer 自动注册为本地句柄；服务端收到 IClientPeer 代理。
    Console.WriteLine(hub.RegisterClient("client-1", peer));
    Console.WriteLine(hub.RoundTrip("client-1", "mixedCase"));
    hub.PushToClient("client-1", "hello from server");
    hub.UnregisterClient("client-1");
}
finally
{
    await ((IRemoteProxy)hub).DisposeAsync();
}
```

## 服务端在任意时刻主动调用

注册完成后，服务端的其他线程、定时器、GUI 命令或业务事件都可以调用保存的 `IClientPeer`：

```csharp
hubService.PushToClient("client-1", "background notification");
```

这是一条真正由服务端发起的 RPC，不要求客户端先发起对应请求。前提是连接仍然有效，且服务端仍持有该客户端代理。

## 多客户端路由

`ServerGuardian.ConnectedClients` 中的连接 ID 是传输层连接标识。业务层通常还需要自己的客户端 ID、用户 ID或 session token。推荐在 `RegisterClient` 中显式传递业务 ID，并维护：

```text
business client id -> IClientPeer proxy
```

同一业务 ID 重连时，先释放旧代理，再替换为新代理。不要把一个连接上的远程句柄转发到无关的另一个 `ObjectChannel`。

## 嵌套调用与并发

以下调用链受支持：

```text
Client hub.RoundTrip()
  -> Server HubService.RoundTrip()
     -> Client ClientPeer.Transform()
        -> return to Server
  -> return to Client
```

读取循环和用户方法执行相互解耦，因此嵌套同步 RPC 不会因为通道读循环被原请求占住而天然死锁。但应用自己的锁仍可能死锁：

```csharp
lock (_gate)
{
    remote.Call(); // 对方回调后也尝试获取 _gate，就会形成应用级锁循环。
}
```

不要跨 RPC 持有不可重入锁。需要状态一致性时，在调用前复制必要状态，释放锁后再执行远程调用。

## GUI 应用

peer 方法和回调不保证在 UI 线程执行。Avalonia 中应切换线程：

```csharp
public void Receive(string message)
{
    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        _status.Text = message;
    });
}
```

同步代理调用会阻塞发起线程。GUI 契约优先使用 `Task`/`Task<T>`；无法修改契约时，把同步代理调用放到 `Task.Run` 中。

