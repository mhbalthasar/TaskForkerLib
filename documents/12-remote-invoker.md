# RemoteInvoker 统一反射入口

[上一章：DummyObject](11-dummyobject.md) | [返回目录](README.md) | [下一章：生命周期](13-lifetime.md)

`RemoteInvoker` 是静态反射适配器。传入的句柄属于本地时直接调用本地对象；属于远端时发送 RPC。调用方无需预先分支判断对象在哪一侧。

## 同侧快速路径

```csharp
var manager = channel.LocalManager;
var local = new LocalTarget();
RemoteHandleId handle = manager.Register(local);

try
{
    await RemoteInvoker.SetFieldAsync(
        channel, handle, "Counter", typeof(int), 9);

    int result = (int)(await RemoteInvoker.InvokeAsync(
        channel,
        handle,
        "Double",
        typeof(int),
        [typeof(int)],
        genericTypeArguments: null,
        [6]))!;
}
finally
{
    await manager.UnregisterAsync(handle);
}
```

这里不发送网络消息；`RemoteInvoker` 在 `LocalManager` 命中对象后直接反射执行。

不要在远端仍持有该句柄时强制 `UnregisterAsync`。手工 unregister 是拥有端管理操作，不遵守远端仍在使用的引用。

## 推断调用

```csharp
object? result = await RemoteInvoker.InvokeAsync(
    channel,
    handle,
    "Greet",
    typeof(string),
    "client");
```

此 overload 根据非空参数的运行时类型选择兼容方法，也支持可选参数和 `params`。存在重载、`null`、泛型或 `ref/out` 时使用精确 overload。

## 精确方法调用

```csharp
object? result = await RemoteInvoker.InvokeAsync(
    channel,
    handle,
    "Choose",
    typeof(string),
    [typeof(string)],
    genericTypeArguments: null,
    [null]);
```

泛型：

```csharp
int value = (int)(await RemoteInvoker.InvokeAsync(
    channel,
    handle,
    "Echo",
    typeof(int),
    [typeof(int)],
    [typeof(int)],
    [37]))!;
```

## 同步入口

```csharp
object? result = RemoteInvoker.Invoke(
    channel, handle, "Double", typeof(int), 21);
```

同步入口会阻塞当前线程等待远程结果。服务端后台代码可以使用，GUI 线程应优先使用异步 API 或后台调度。

## 远程构造

```csharp
DummyObject created = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string), typeof(int)],
    ["remote", 5]);
```

返回的 `DummyObject` 由调用方负责释放。详见[远程构造](10-remote-construction.md)。

## 字段和属性

```csharp
await RemoteInvoker.SetFieldAsync(
    channel, handle, "Counter", typeof(int), 8);

int counter = (int)(await RemoteInvoker.GetFieldAsync(
    channel, handle, "Counter", typeof(int)))!;

await RemoteInvoker.SetPropertyAsync(
    channel, handle, "Name", typeof(string), "updated");

string name = (string)(await RemoteInvoker.GetPropertyAsync(
    channel, handle, "Name", typeof(string)))!;
```

每个 API 都有接受 `BindingFlags` 的 overload。默认实例 flags 为：

```csharp
BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
```

## 索引器

```csharp
await RemoteInvoker.SetIndexedPropertyAsync(
    channel,
    handle,
    "Item",
    typeof(string),
    "value",
    [typeof(int)],
    [7]);

string value = (string)(await RemoteInvoker.GetIndexedPropertyAsync(
    channel,
    handle,
    "Item",
    typeof(string),
    [typeof(int)],
    [7]))!;
```

## 事件

```csharp
Action<int> handler = value => Console.WriteLine(value);

await RemoteInvoker.AddEventHandlerAsync(
    channel, handle, "Changed", handler);

try
{
    await RemoteInvoker.InvokeAsync(
        channel, handle, "SetCounter", typeof(void), 12);
}
finally
{
    await RemoteInvoker.RemoveEventHandlerAsync(
        channel, handle, "Changed", handler);
}
```

本地句柄直接调用本地 add/remove accessor；远端句柄等待远端确认。

## 远程 delegate

```csharp
await using var remoteDelegate =
    await RemoteInvoker.CreateDelegateAsync<Func<int, int>>(
        channel,
        handle,
        "Double",
        [typeof(int)]);

int result = remoteDelegate.Value(21);
```

## 类型和成员检查

```csharp
string typeName = await RemoteInvoker.GetTypeNameAsync(channel, handle);
string[] types = await RemoteInvoker.GetTypesAsync(channel, handle);

RemoteTypeDescriptor type =
    await RemoteInvoker.GetTypeInfoAsync(channel, handle);

RemoteAssemblyDescriptor assembly =
    await RemoteInvoker.GetAssemblyInfoAsync(channel, handle);

RemoteModuleDescriptor module =
    await RemoteInvoker.GetModuleInfoAsync(channel, handle);

RemoteInterfaceMapDescriptor[] maps =
    await RemoteInvoker.GetInterfaceMapsAsync(channel, handle);

RemoteMemberDescriptor[] members =
    await RemoteInvoker.GetMembersAsync(channel, handle);
```

默认成员 flags 是：

```csharp
BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
```

需要非公开成员时显式加入 `BindingFlags.NonPublic`。

## 特性检查

```csharp
RemoteAttributeDescriptor[] attributes =
    await RemoteInvoker.GetCustomAttributesAsync(channel, handle);

RemoteAttributeDescriptor[] typed =
    await RemoteInvoker.GetCustomAttributesAsync(
        channel, handle, typeof(MyAttribute));

RemoteAttributeDescriptor[] memberAttributes =
    await RemoteInvoker.GetMemberCustomAttributesAsync(
        channel, handle, members[0]);
```

## 手工引用操作

```csharp
await RemoteInvoker.RetainAsync(channel, handle);
try
{
    // 使用该额外引用
}
finally
{
    await RemoteInvoker.ReleaseAsync(channel, handle);
}
```

`RetainAsync` 和 `ReleaseAsync` 必须成对。普通业务优先让 `DummyObject`、接口代理和 `RemoteHandleLease` 自动管理引用。

## 主要 API 分类

| 分类 | API |
|---|---|
| 调用 | `InvokeAsync`、`Invoke` |
| 构造 | `CreateAsync` |
| 字段 | `GetFieldAsync`、`SetFieldAsync` |
| 属性 | `GetPropertyAsync`、`SetPropertyAsync` |
| 索引器 | `GetIndexedPropertyAsync`、`SetIndexedPropertyAsync` |
| 事件 | `AddEventHandlerAsync`、`RemoveEventHandlerAsync` |
| 委托 | `CreateDelegateAsync<TDelegate>` |
| 类型 | `GetTypeNameAsync`、`GetTypesAsync`、`GetTypeInfoAsync` |
| 元数据 | `GetAssemblyInfoAsync`、`GetModuleInfoAsync`、`GetInterfaceMapsAsync`、`GetMembersAsync` |
| 特性 | `GetCustomAttributesAsync`、`GetMemberCustomAttributesAsync` |
| 生命周期 | `RetainAsync`、`ReleaseAsync`、`DisposeAsync` |

## 选择 DummyObject 还是 RemoteInvoker

| 场景 | 推荐 |
|---|---|
| 一个远程对象要连续执行多项操作 | `DummyObject`，封装 channel 和 handle |
| 已有裸 `RemoteHandleId` | `RemoteInvoker` |
| 同一算法同时处理本地/远端句柄 | `RemoteInvoker` |
| 需要 `KeepAsync` 或自动跟踪事件 | `DummyObject` |
| 已知业务接口 | 优先 `As<T>()` 或接口代理 |

