# 接收和使用远程对象

[上一章：事件](08-events.md) | [返回目录](README.md) | [下一章：远程构造](10-remote-construction.md)

## 服务端工厂返回接口对象

契约：

```csharp
public interface IRemoteObjectFactory
{
    ICounter CreateCounter(string name, int initialValue);
}

public interface ICounter
{
    string Name { get; }
    int Value { get; set; }
    void Increment();
    event Action<int> ValueChanged;
}
```

服务端实现直接返回普通本地对象：

```csharp
public sealed class RemoteObjectFactory : IRemoteObjectFactory
{
    public ICounter CreateCounter(string name, int initialValue) =>
        new Counter(name, initialValue);
}
```

返回值不是快照，因此服务端自动注册 `Counter` 并返回句柄。客户端接口代理会自动物化为 `ICounter`。

## 客户端使用远程对象

```csharp
ICounter counter = factory.CreateCounter("job", 10);
await using var counterLease = (IRemoteProxy)counter;

Action<int> handler = value => Console.WriteLine($"Value={value}");
counter.ValueChanged += handler;

try
{
    Console.WriteLine(counter.Name);
    counter.Increment();
    counter.Value = 42;
    Console.WriteLine(counter.Value);
}
finally
{
    counter.ValueChanged -= handler;
}
```

方法和属性都在对象拥有端执行。`counterLease.DisposeAsync()` 释放客户端的远程引用；若这是最终引用，服务端注销瞬态对象并调用其 `DisposeAsync` 或 `Dispose`。

## 查找没有共享接口的命名对象

服务端可以注册具体对象：

```csharp
.RegisterService("reflection.target", new ReflectionTarget())
```

客户端用 `DummyObject`：

```csharp
RemoteHandleId handle =
    await client.Channel!.LookupServiceAsync("reflection.target")
    ?? throw new InvalidOperationException("Target was not found.");

await using var target = new DummyObject(client.Channel, handle);

string typeName = await target.GetRemoteTypeNameAsync();
string text = (string)(await target.InvokeAsync(
    "Describe", typeof(string), "input"))!;
```

## 从 DummyObject 投影到接口

```csharp
await using var target = new DummyObject(channel, handle);
ICounter typed = target.As<ICounter>();

try
{
    typed.Increment();
}
finally
{
    await ((IRemoteProxy)typed).DisposeAsync();
}
```

`As<T>()` 创建一份新的独立 lease。`typed` 和 `target` 都必须释放；释放其中一个不会自动释放另一个。

## 使用 RemoteObjectReference

`RemoteObjectReference` 是调用端对已有远程句柄的显式包装；它的构造函数不是公共 API。普通强类型工厂若要返回一个新本地业务对象，应返回接口或 `object`，不要要求服务实现自行构造 `RemoteObjectReference`。

例如远端动态对象公开：

```csharp
public sealed class ObjectSource
{
    public object Open() => new Worker();
}
```

调用端可通过反射入口指定句柄结果物化为 `RemoteObjectReference`：

```csharp
await using RemoteObjectReference reference =
    (RemoteObjectReference)(await source.InvokeAsync(
        "Open", typeof(RemoteObjectReference)))!;

IWorker worker = reference.As<IWorker>();

try
{
    await worker.RunAsync();
}
finally
{
    await ((IRemoteProxy)worker).DisposeAsync();
}
```

这里的 `source` 是指向 `ObjectSource` 的 `DummyObject`。也可以通过 `reference.Dummy` 继续反射。`reference`、其 `Dummy` 所代表的同一 lease，以及 `As<IWorker>()` 创建的独立接口 lease 不应被重复释放；示例只释放 `reference` 和独立的 `worker` 视图。

## 远程类型身份、基类和接口判断

```csharp
bool isDisposable = await target.IsAsync<IDisposable>();
bool isWorker = await target.IsAsync(typeof(IWorker));

string concreteType = await target.GetRemoteTypeNameAsync();
string[] hierarchyAndInterfaces = await target.GetRemoteTypesAsync();
```

`GetRemoteTypesAsync` 返回对象的具体类型、基类和已实现接口的程序集限定名，不是“远端程序集内的所有类型”。`IsAsync` 依据这组类型名称进行匹配，不等价于完整的 CLR `Type.IsAssignableFrom`；泛型协变、逆变等间接可赋值关系可能返回 `false`。

## 命名服务和瞬态对象的差别

- `RegisterService` 创建的命名服务被固定在服务端管理器中；客户端释放代理不会销毁服务。
- 方法返回的新复杂对象通常是瞬态对象；最终远端引用释放后会注销。
- 服务对象由应用宿主拥有。使用 builder 注册服务时，仍应在宿主停止时处置应用自己创建的服务实例。

## 远程对象不能跨无关通道搬运

`RemoteHandleId` 只在对应对象拥有方和连接语境中有意义。不要把从连接 A 得到的裸句柄保存后交给连接 B 创建代理。需要跨客户端共享服务端状态时，让双方通过服务端命名服务或服务端生成的新代理访问该状态。

## 返回具体 class 时为什么失败

```csharp
ConcreteCounter CreateCounter();
```

`ConcreteCounter` 不是快照时，服务端仍返回句柄，但客户端无法生成具体 class 的透明代理。应改成：

```csharp
ICounter CreateCounter();
object CreateUnknownCounter();
```

普通服务实现应返回接口或 `object`。`DummyObject`/`RemoteObjectReference` 是调用端针对句柄选择的包装视图，可通过动态反射入口指定，不应要求工厂实现直接构造它们。
