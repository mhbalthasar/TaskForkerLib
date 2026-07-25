# DummyObject 远程反射

[上一章：远程构造](10-remote-construction.md) | [返回目录](README.md) | [下一章：RemoteInvoker](12-remote-invoker.md)

`DummyObject` 用于持有一个未知或动态远程对象，并通过稳定的 RPC 反射协议操作它。它继承 `DynamicObject`，同时实现 `IRemoteProxy`、`IDisposable` 和 `IAsyncDisposable`。

## 获取 DummyObject

### 从命名服务句柄创建

```csharp
RemoteHandleId handle =
    await channel.LookupServiceAsync("reflection.target")
    ?? throw new InvalidOperationException("Service not found.");

await using var target = new DummyObject(channel, handle);
```

### 从返回类型 `object` 获取

复杂对象作为 `object` 返回时会物化为 `DummyObject`：

```csharp
object result = source.CreateUnknown();
await using var target = (DummyObject)result;
```

### 远程构造

```csharp
await using var target = await RemoteInvoker.CreateAsync(
    channel,
    typeof(RemoteWidget),
    [typeof(string)],
    ["remote"]);
```

## 调用普通方法

```csharp
string greeting = (string)(await target.InvokeAsync(
    "Greet",
    typeof(string),
    "client"))!;
```

简写 overload 根据运行时参数推断参数类型。不存在 `null`、重载歧义或泛型时最方便。

## 精确重载

```csharp
string stringResult = (string)(await target.InvokeAsync(
    "Describe",
    typeof(string),
    [typeof(string)],
    genericTypeArguments: null,
    ["value"]))!;

string intResult = (string)(await target.InvokeAsync(
    "Describe",
    typeof(string),
    [typeof(int)],
    genericTypeArguments: null,
    [12]))!;
```

传 `null` 时必须提供准确参数类型：

```csharp
var result = await target.InvokeAsync(
    "Describe",
    typeof(string),
    [typeof(string)],
    null,
    [null]);
```

## 泛型方法

远端方法：

```csharp
public T Echo<T>(T value) => value;
```

调用：

```csharp
int value = (int)(await target.InvokeAsync(
    "Echo",
    typeof(int),
    [typeof(int)],
    [typeof(int)],
    [37]))!;
```

第一个类型数组是闭合后方法的参数类型，第二个类型数组是泛型实参。

## `ref` 和 `out`

远端方法：

```csharp
public int Transform(ref int value, out string description)
{
    value += 8;
    description = $"value:{value}";
    return value * 2;
}
```

调用方必须保存参数数组：

```csharp
object?[] arguments = [4, null];

int returnValue = (int)(await target.InvokeAsync(
    "Transform",
    typeof(int),
    [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()],
    null,
    arguments))!;

int updatedRef = (int)arguments[0]!;
string outDescription = (string)arguments[1]!;
```

调用完成后，`arguments` 原地回写。

## 字段

```csharp
await target.SetFieldAsync("Counter", typeof(int), 8);

int counter = (int)(await target.GetFieldAsync(
    "Counter", typeof(int)))!;
```

非公开字段：

```csharp
BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

var value = await target.GetFieldAsync("_state", typeof(string), flags);
```

## 属性

```csharp
await target.SetPropertyAsync("Name", typeof(string), "remote-name");

string name = (string)(await target.GetPropertyAsync(
    "Name", typeof(string)))!;
```

属性 getter/setter 实际在远端对象上执行，可能包含用户逻辑和异常。

## 索引器

```csharp
await target.SetIndexedPropertyAsync(
    "Item",
    typeof(string),
    "seven",
    [typeof(int)],
    [7]);

string value = (string)(await target.GetIndexedPropertyAsync(
    "Item",
    typeof(string),
    [typeof(int)],
    [7]))!;
```

多个索引参数按相同顺序提供类型数组和参数数组。

## 回调参数

```csharp
int result = (int)(await target.InvokeAsync(
    "Apply",
    typeof(int),
    [typeof(int), typeof(Func<int, int>)],
    null,
    [5, (Func<int, int>)(value => value * 3)]))!;
```

远端 `Apply` 调用 delegate 时，lambda 在本地执行。

## 从远程方法创建 delegate

```csharp
await using var remoteDelegate =
    await target.CreateDelegateAsync<Func<int, int>>(
        "Double",
        [typeof(int)]);

int result = remoteDelegate.Value(21);
```

`RemoteDelegate<TDelegate>` 持有独立 lease。远端消费者停止使用后再释放。

## 事件

```csharp
Action<int> handler = value => Console.WriteLine(value);

await target.AddEventHandlerAsync("Changed", handler);
try
{
    await target.InvokeAsync("SetCounter", typeof(void), 23);
}
finally
{
    await target.RemoveEventHandlerAsync("Changed", handler);
}
```

异步 API 会等待远端 add/remove accessor 确认。非公开事件可传 `BindingFlags`。

## 类型身份、基类和实际接口

```csharp
string concreteName = await target.GetRemoteTypeNameAsync();
string[] concreteBaseAndInterfaces = await target.GetRemoteTypesAsync();

bool isDisposable = await target.IsAsync<IDisposable>();
bool isSpecificType = await target.IsAsync(typeof(RemoteWidget));
```

类型名是程序集限定名。两侧必须能解析用于比较的共享类型。`IsAsync` 只匹配远端返回的具体类型、基类和实际实现接口名称，不是完整的 `Type.IsAssignableFrom`；不要用它推断泛型协变、逆变或其他仅由 CLR 可赋值规则建立的关系。

## 类型元数据

```csharp
RemoteTypeDescriptor type = await target.GetRemoteTypeInfoAsync();
RemoteAssemblyDescriptor assembly = await target.GetRemoteAssemblyInfoAsync();
RemoteModuleDescriptor module = await target.GetRemoteModuleInfoAsync();
RemoteInterfaceMapDescriptor[] maps =
    await target.GetRemoteInterfaceMapsAsync();
```

常用字段：

```csharp
Console.WriteLine(type.FullName);
Console.WriteLine(type.BaseTypeName);
Console.WriteLine(string.Join(", ", type.InterfaceTypeNames));
Console.WriteLine(assembly.FullName);
Console.WriteLine(module.ModuleVersionId);
```

这些 descriptor 是序列化后的稳定投影，不是远端进程的 `System.Type`、`Assembly` 或 `Module` 实例。

## 成员与特性元数据

```csharp
RemoteMemberDescriptor[] members = await target.GetRemoteMembersAsync(
    BindingFlags.Instance |
    BindingFlags.Static |
    BindingFlags.Public |
    BindingFlags.NonPublic);

RemoteAttributeDescriptor[] typeAttributes =
    await target.GetRemoteCustomAttributesAsync();

RemoteAttributeDescriptor[] typedAttributes =
    await target.GetRemoteCustomAttributesAsync(typeof(MyAttribute));
```

成员 attribute：

```csharp
RemoteMemberDescriptor method = members.Single(member =>
    member.Kind == RemoteMemberKind.Method && member.Name == "Transform");

RemoteAttributeDescriptor[] attributes =
    await target.GetRemoteMemberCustomAttributesAsync(method);
```

`RemoteMemberDescriptor.Id` 是可传回成员 attribute API 的稳定标识。descriptor 还包含参数、`IsOut`、可选值、metadata token、module、泛型参数及约束。

## 转为强类型接口

```csharp
IWidget widget = target.As<IWidget>();
try
{
    await widget.RunAsync();
}
finally
{
    await ((IRemoteProxy)widget).DisposeAsync();
}
```

接口视图是新 lease；不要因为仍有 `target` 就省略释放。

## Keep 和释放

```csharp
var kept = await target.KeepAsync();
await target.DisposeAsync();

try
{
    await kept.InvokeAsync("Run", typeof(void));
}
finally
{
    await kept.DisposeAsync();
}
```

已释放的 `DummyObject` 再调用会抛 `ObjectDisposedException`。

## `dynamic` 语法

```csharp
dynamic value = target;
var result = value.Greet("client");
value.Name = "changed";
var name = value.Name;
```

`dynamic` 适合交互式、简单成员访问，但它把返回类型视为 `object`，且无法可靠表达：

- `null` 的精确重载；
- 泛型实参；
- `ref`/`out` 回写；
- 特定 `BindingFlags`；
- 编译期返回类型检查。

生产代码优先使用显式 `InvokeAsync`、字段/属性 API 或 `As<T>()`。
