# 第一个服务端和客户端

[上一章：核心模型](02-core-model.md) | [返回目录](README.md) | [下一章：契约与数据](04-contracts-and-data.md)

本章建立一个最小但完整的双进程 RPC。

## 1. 定义共享契约

在 `MyProduct.Contracts` 中定义：

```csharp
namespace MyProduct.Contracts;

public interface ICalculator
{
    int Add(int left, int right);
    Task<string> EchoAsync(string message);
}
```

服务端和客户端必须引用同一个契约项目。

## 2. 实现服务

```csharp
using MyProduct.Contracts;

namespace MyProduct.Server;

public sealed class Calculator : ICalculator
{
    public int Add(int left, int right) => left + right;

    public Task<string> EchoAsync(string message) =>
        Task.FromResult($"server:{message}");
}
```

## 3. 启动服务端

```csharp
using MyProduct.Contracts;
using MyProduct.Server;
using TaskForkerLib;
using TaskForkerLib.Abstractions;

const string endpoint = "taskforker://127.0.0.1:45840/calculator";

await using var server = TaskForker.CreateServer()
    .UseTransport(TransportType.TcpLoopback)
    .UseEndpoint(endpoint)
    .RegisterService<ICalculator>("calculator", new Calculator())
    .Build();

server.ClientConnected += (_, clientId) =>
    Console.WriteLine($"Client connected: {clientId}");

server.ClientDisconnected += (_, details) =>
    Console.WriteLine($"Client disconnected: {details.ClientId}, {details.Reason}");

await server.StartAsync();
Console.WriteLine($"Listening at {server.Endpoint}");
await Task.Delay(Timeout.Infinite);
```

`UseEndpoint` 覆盖配置中的 `server.endpoint`。如果省略，`StartAsync` 使用配置值，最终回退到 `taskforker://localhost/default`。

## 4. 连接客户端并查找服务

```csharp
using MyProduct.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;

const string endpoint = "taskforker://127.0.0.1:45840/calculator";

await using var client = TaskForker.CreateClient()
    .UseTransport(TransportType.TcpLoopback)
    .Build();

// 开发工具或 GUI 通常希望自行处理断线，而不是直接退出进程。
client.AutoTerminateOnLost = false;
client.PeerLost += (_, reason) =>
    Console.Error.WriteLine($"Server lost: {reason}");

await client.ConnectAsync(endpoint);

RemoteHandleId handle = await client.Channel!.LookupServiceAsync("calculator")
    ?? throw new InvalidOperationException("Service 'calculator' was not found.");

ICalculator calculator =
    client.Channel.ProxyGenerator.CreateProxy<ICalculator>(handle);

try
{
    Console.WriteLine(calculator.Add(19, 23));
    Console.WriteLine(await calculator.EchoAsync("hello"));
}
finally
{
    await ((IRemoteProxy)calculator).DisposeAsync();
}

await client.StopAsync();
```

`LookupServiceAsync` 返回句柄，而不是直接返回某个接口。调用方再根据共享契约创建代理。

## 5. 使用配置启动

服务端：

```csharp
await using var server = TaskForker.CreateServer()
    .LoadConfig("taskforker.json")
    .RegisterService<ICalculator>("calculator", new Calculator())
    .Build();

await server.StartAsync();
```

客户端可以让 `StartAsync` 读取 `client.server_endpoint`：

```csharp
await using var client = TaskForker.CreateClient()
    .LoadConfig("taskforker.json")
    .Build();

await client.StartAsync();
```

显式 `UseTransport(...)` 覆盖配置的 transport；服务端显式 `UseEndpoint(...)` 覆盖配置 endpoint。

## 6. 改用自动传输

```csharp
var server = TaskForker.CreateServer()
    .UseTransport(TransportType.Auto)
    .RegisterService<ICalculator>("calculator", new Calculator())
    .Build();

var client = TaskForker.CreateClient()
    .UseTransport(TransportType.Auto)
    .Build();
```

两端 endpoint 必须完全一致。自动模式会按平台和能力尝试候选传输；详见[传输选择](14-transports.md)。初次接入时推荐先用显式 `TcpLoopback` 和显式端口排除环境因素，再切换到 `Auto`。

## 7. 正常关闭

优先调用 `StopAsync` 或 `DisposeAsync`：

```csharp
await client.StopAsync();
await server.StopAsync();
```

客户端正常停止会发送 `Disconnect` 并等待有界的 `DisconnectAck`。服务端把它识别为 `GracefulDisconnect`，不会按异常断线触发客户端重启。

## 常见首轮错误

| 现象 | 检查项 |
|---|---|
| 服务找不到 | 注册名和查找名是否完全一致 |
| 连接失败 | endpoint、端口、传输类型是否一致 |
| Windows 可用，Linux 失败 | 是否显式选择了仅 Windows 支持的 Named Pipe |
| 客户端突然退出 | 默认 `AutoTerminateOnLost=true`，服务端断线后会终止客户端 |
| 方法找不到 | 两端是否引用同一契约程序集和签名 |
| 调用 30 秒后取消 | 当前普通 RPC 等待上限为 30 秒 |

