# 把本地对象发送给对方函数

[上一章：双向 RPC](05-bidirectional-rpc.md) | [返回目录](README.md) | [下一章：回调](07-callbacks.md)

## 最简单的方式：直接传对象

契约把参数声明为接口：

```csharp
public interface IDataProvider
{
    BinarySnapshot Fetch(string key);
    int FetchCount { get; }
}

public interface IDataProcessor
{
    string Process(IDataProvider provider, string key);
}
```

客户端实现：

```csharp
public sealed class ClientDataProvider : IDataProvider
{
    public int FetchCount { get; private set; }

    public BinarySnapshot Fetch(string key)
    {
        FetchCount++;
        Console.WriteLine($"Fetch '{key}' executes in the client process.");
        return BinarySnapshot.CopyFrom([0x41, 0x42, (byte)FetchCount]);
    }
}
```

直接调用：

```csharp
var provider = new ClientDataProvider();
string result = processor.Process(provider, "demo-key");
```

发送时会自动发生：

1. 客户端 `LocalManager` 为 `provider` 注册句柄。
2. 请求只发送句柄，不复制 `provider` 字段。
3. 服务端把参数物化为 `IDataProvider` 代理。
4. 服务端调用 `provider.Fetch` 时，方法在客户端执行。

## 接收端一次性使用后释放

反序列化出的接口参数拥有远程引用。若服务端只在一次调用中使用，应该释放：

```csharp
public string Process(IDataProvider provider, string key)
{
    try
    {
        byte[] data = provider.Fetch(key).ToArray();
        return $"Processed {data.Length} bytes";
    }
    finally
    {
        if (provider is IRemoteProxy proxy)
            proxy.Dispose();
    }
}
```

若服务端要长期保存对象，则在实际移除、替换或服务关闭时再释放代理。

## 显式注册和导出

需要查看句柄、提前注册或控制本地租约时：

```csharp
RemoteHandleId providerHandle =
    client.Channel!.LocalManager.Register(provider);

IDataProvider exported =
    client.Channel.ProxyGenerator.CreateProxy<IDataProvider>(providerHandle);

try
{
    string result = processor.Process(exported, "demo-key");
}
finally
{
    // 释放本地创建的接口视图。对端若仍有引用，对象仍会保留。
    await ((IRemoteProxy)exported).DisposeAsync();
}
```

显式 `Register + CreateProxy` 不是发送本地对象的必需步骤；它适合需要句柄诊断、多个接口视图或显式租约的高级场景。

## 对方保存本地对象

```csharp
public interface ISubscriptionService
{
    void Attach(string id, IDataProvider provider);
    void Detach(string id);
}
```

服务端：

```csharp
private readonly Dictionary<string, IDataProvider> _providers = new();

public void Attach(string id, IDataProvider provider)
{
    if (_providers.Remove(id, out var previous) && previous is IRemoteProxy oldProxy)
        oldProxy.Dispose();

    _providers[id] = provider;
}

public void Detach(string id)
{
    if (_providers.Remove(id, out var provider) && provider is IRemoteProxy proxy)
        proxy.Dispose();
}
```

连接异常关闭时，通道会归还该连接尚持有的引用并清理代理关联状态。但正常业务仍应提供 `Detach` 之类的确定释放路径。

## 导出 IDisposable 对象的所有权

默认 `RemoteObjectManager` 使用 `DisposeOnFinalRelease`。本地对象按句柄导出后，对端释放最后一个代理会在对象拥有端注销句柄，并调用该对象的 `IAsyncDisposable.DisposeAsync()` 或 `IDisposable.Dispose()`。这与本地是否还保留普通 CLR 引用无关：普通引用不是远程引用计数的一部分。

如果应用仍拥有该资源，可选择以下模式：

1. 导出一个不实现 dispose 的 adapter，由 adapter 转发到应用拥有的对象。
2. 手工注册对象并在本地持有额外 `RemoteHandleLease`，直到应用和所有远端都结束使用。
3. 手工创建使用 `RemoteObjectDisposalPolicy.Never` 的 manager 和 Guardian，由应用负责最终处置。

本地 lease 示例：

```csharp
ObjectChannel channel = client.Channel
    ?? throw new InvalidOperationException("Client channel is unavailable.");
RemoteHandleId handle = channel.LocalManager.Register(provider);
await using var ownerLease = new RemoteHandleLease(channel, handle);

// 自动导出会复用同一 handle；ownerLease 防止远端释放后立即 Dispose provider。
string result = processor.Process(provider, "demo-key");

// ownerLease 的作用域必须覆盖远端保存和调用 provider 的整个期间。
```

builder 当前没有配置 `RemoteObjectDisposalPolicy` 的入口。需要 `Never` 策略时，必须手工创建 `RemoteObjectManager` 和对应 Guardian。无论采用哪种方式，都应在契约中明确对象由谁关闭、何时不再调用。

## 对象参数中的方法、属性与事件

对端收到的是完整接口代理，因此可以：

```csharp
int before = provider.FetchCount;       // 反向属性 RPC
var data = provider.Fetch("key");       // 反向方法 RPC
provider.Updated += OnProviderUpdated;  // 订阅对象拥有端事件
```

事件解除和代理释放规则见[事件监听](08-events.md)。

## 接口参数与具体 class 参数

推荐：

```csharp
void UseProvider(IDataProvider provider);
```

不推荐：

```csharp
void UseProvider(ClientDataProvider provider);
```

普通 class 默认按句柄发送，而接收端无法创建继承具体 class 的透明代理。具体 class 参数收到句柄时会抛 `RemoteContractNotSupportedException`。

## 用 `object` 接收未知对象

```csharp
public interface IInspector
{
    Task<string> InspectAsync(object target);
}
```

复杂对象到达接收端后，`target` 通常是 `DummyObject`：

```csharp
public async Task<string> InspectAsync(object target)
{
    if (target is not DummyObject remote)
        return target.GetType().FullName ?? target.GetType().Name;

    await using (remote)
        return await remote.GetRemoteTypeNameAsync();
}
```

业务契约已知能力时仍应使用接口；`object` 更适合检查器、插件桥或动态反射入口。

## 对象从对端返回原拥有端

如果客户端把对象 A 传给服务端，服务端随后又把同一代理作为返回值传回客户端，客户端通道会识别句柄属于本地并解析回原对象 A。此路径不会人为创建一份远程副本。

## 线程安全

对方可以并发调用你导出的对象。一次连接上也可能同时存在普通 RPC、回调和事件。导出对象应：

- 避免假设所有调用都来自同一线程；
- 用并发集合、锁或 actor/队列保护可变状态；
- 不在锁内执行可能反向 RPC 的调用；
- 在 GUI 对象中切换到 UI Dispatcher。
