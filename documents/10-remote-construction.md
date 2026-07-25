# 在远端创建新对象并在本地使用

[上一章：远程对象](09-remote-objects.md) | [返回目录](README.md) | [下一章：DummyObject](11-dummyobject.md)

## RemoteInvoker.CreateAsync

`RemoteInvoker.CreateAsync` 向对端的对象注册表发送构造请求，成功后返回持有新远程句柄的 `DummyObject`。

```csharp
await using var created = await RemoteInvoker.CreateAsync(
    client.Channel!,
    typeof(RemoteWidget),
    "created-on-server");

string result = (string)(await created.InvokeAsync(
    nameof(RemoteWidget.Describe),
    typeof(string)))!;
```

这个 `RemoteWidget` 实例真实存在于通道对端，不存在于调用端。

## 对端必须能加载类型

类型通过程序集限定名传给对端，对端使用 `Type.GetType(..., throwOnError: true)` 解析。因此：

1. 定义 `RemoteWidget` 的程序集必须部署到对端输出目录或可解析位置。
2. 对端进程必须能加载兼容版本。
3. 构造函数依赖的类型也必须存在。
4. 仅在客户端项目中定义、服务端未部署的私有类型不能在服务端构造。

通常把可远程构造类型放在双方都引用并部署的插件或契约实现程序集中。

## 精确选择构造函数

推断参数类型的简写：

```csharp
var created = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    "name",
    10);
```

当存在重载、`null`、可选参数或需要非公开构造函数时，使用精确 overload：

```csharp
using System.Reflection;

var created = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string), typeof(int)],
    ["name", 10],
    BindingFlags.Instance | BindingFlags.Public);
```

`null` 示例：

```csharp
var created = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string)],
    [null]);
```

不要使用简写让 `null` 被推断为 `object`，否则可能选不到正确构造函数。

## 使用远程创建的对象

```csharp
await using var created = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string), typeof(int)],
    ["remote", 5]);

await created.SetPropertyAsync("Name", typeof(string), "changed");
int value = (int)(await created.InvokeAsync("Increment", typeof(int), 3))!;
```

若类型实现共享接口：

```csharp
IWidget widget = created.As<IWidget>();
try
{
    await widget.RunAsync();
}
finally
{
    await ((IRemoteProxy)widget).DisposeAsync();
}
```

`created` 和 `widget` 分别持有引用，两者都要释放。

## 构造函数参数可以是本地对象

```csharp
public sealed class RemoteWorker
{
    public RemoteWorker(IProgressSink progress) => _progress = progress;
}
```

调用：

```csharp
var localProgress = new ClientProgressSink();

await using var worker = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWorker),
    [typeof(IProgressSink)],
    [localProgress]);
```

`localProgress` 按句柄传入；远端构造出的 `RemoteWorker` 保存的是回调代理。远端对象释放时，应同步释放它保存的远程代理。

## Keep：保留第二份引用

```csharp
var original = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string)],
    ["kept"]);

var kept = await original.KeepAsync();

await original.DisposeAsync();

try
{
    // original 已失效，但 kept 仍可调用同一个远端实例。
    string text = (string)(await kept.InvokeAsync(
        "Describe", typeof(string)))!;
}
finally
{
    await kept.DisposeAsync();
}
```

最终引用释放后，远端管理器注销瞬态对象，并按 disposal policy 调用 `IAsyncDisposable.DisposeAsync` 或 `IDisposable.Dispose`。

## 析构的准确语义

TaskForkerLib 不远程调用 CLR finalizer。确定的远程“析构”是：

```text
最后一份 RemoteHandleLease 被 Dispose
  -> 对端收到 ObjectDestroy
  -> 引用计数归零
  -> 注销瞬态对象
  -> 调用 DisposeAsync 或 Dispose
```

因此远程类型若持有文件、句柄或其他资源，应实现 `IDisposable`/`IAsyncDisposable`，调用端应显式释放代理。

## 创建失败

常见错误会作为 `RemoteException` 返回：

- 对端找不到程序集或类型；
- 构造参数类型不匹配；
- 指定 flags 下找不到构造函数；
- 构造函数本身抛出异常；
- 构造参数包含不支持的 wire 类型。

远端错误当前只传输消息。需要结构化错误时，在业务契约中返回显式错误 DTO。

