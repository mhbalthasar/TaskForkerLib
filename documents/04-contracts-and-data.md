# 契约设计与数据传输规则

[上一章：第一个 RPC](03-first-rpc.md) | [返回目录](README.md) | [下一章：双向 RPC](05-bidirectional-rpc.md)

## 契约优先使用接口

远程服务、可回调对象和远程返回对象都应优先用接口描述：

```csharp
public interface IJobService
{
    IJob Start(JobRequest request, IProgressSink progress);
}

public interface IJob
{
    string Id { get; }
    Task WaitAsync();
    event Action<int> ProgressChanged;
}

public interface IProgressSink
{
    void Report(int progress, string message);
}
```

这里 `IJob` 和 `IProgressSink` 按句柄传输；`JobRequest` 应明确选择快照或远程对象语义。

## 内置按值类型

当前分类器内置支持：

- `bool`、整数、浮点数、`decimal`、`char`；
- `string`；
- `Guid`、`DateTime`、`DateTimeOffset`、`TimeSpan`；
- `Uri`、`Version`；
- `nint`、`nuint`、`BigInteger`、`Complex`；
- enum；
- 上述类型的 `Nullable<T>`；
- 两个泛型参数都可按值的 `KeyValuePair<TKey,TValue>`。

数组默认不是快照，包括 `byte[]`、`string[]` 和只读引用保存的数组变量。

协议内部有一个严格限定的数组快照白名单，用于传输远程反射元数据：`string[]`、`RemoteTypeDescriptor[]`、`RemoteMemberDescriptor[]`、`RemoteAttributeDescriptor[]`、`RemoteParameterDescriptor[]`、`RemoteInterfaceMapDescriptor[]` 和 `RemoteGenericParameterDescriptor[]`。这是 `ObjectChannel` 的系统协议例外，不会放宽应用契约；业务方法中的 `string[]` 或任意其他数组仍默认按句柄分类。

## 声明自定义不可变快照

```csharp
using MemoryPack;
using TaskForkerLib.Abstractions;

namespace MyProduct.Contracts;

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct JobRequest(
    string Name,
    int Priority,
    DateTimeOffset CreatedAt);
```

两个 attribute 承担不同职责：

- `[RemoteByValue]` 明确允许复制语义；
- `[MemoryPackable]` 让当前序列化器能够编码该类型。

两端必须加载兼容的类型定义和 MemoryPack 生成代码。

## 二进制数据的推荐做法

不要在默认契约中直接使用可变 `byte[]`：

```csharp
// 不推荐：byte[] 默认走句柄，具体数组形参无法透明物化。
void Upload(byte[] data);
```

改为显式不可变快照：

```csharp
using MemoryPack;
using TaskForkerLib.Abstractions;

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct BinarySnapshot(string Base64)
{
    public static BinarySnapshot CopyFrom(ReadOnlySpan<byte> data) =>
        new(Convert.ToBase64String(data));

    public byte[] ToArray() =>
        string.IsNullOrEmpty(Base64)
            ? Array.Empty<byte>()
            : Convert.FromBase64String(Base64);
}
```

接口使用：

```csharp
public interface IBlobService
{
    void Upload(string key, BinarySnapshot data);
    BinarySnapshot Download(string key);
}
```

对于大块数据，应考虑共享内存原始 lease、文件映射或专用流式协议，避免 Base64 额外开销。

## 显式注册额外快照类型

只有在类型确实不可变、双方序列化器均支持且你明确接受复制语义时使用：

```csharp
TypeClassifier.Default.AddSnapshotType(typeof(MyImmutableSnapshot));

var server = TaskForker.CreateServer()
    .Build();
```

客户端进程也必须在创建 Guardian 前对自己的 `TypeClassifier.Default` 执行同样注册。当前 builder 可注入 `FastSerializer`，但没有独立的 `TypeClassifier` 注入口；仅把自定义 classifier 传给 `new FastSerializer(classifier)` 不会改变 `ObjectChannel` 自身的类型分类。因此额外快照类型应使用双方进程的 `TypeClassifier.Default`，或直接在类型上使用 `[RemoteByValue]`。

不要为了方便全局注册任意可变 class 或数组；那会把“远程共享对象”悄悄变成“两个不同副本”。此全局注册应在应用启动早期完成，不要在通道运行中动态改变契约。

## 默认按句柄传输的类型

以下值未显式声明快照时走句柄：

- 普通 class 和 struct；
- 所有接口实现对象；
- 数组和集合；
- `Action`、`Func` 及其他 delegate；
- 已经是 `IRemoteProxy` 的对象。

普通本地对象在发送时会自动注册到 `LocalManager`，不要求调用方预先手工注册。

## 具体 class 的限制

远程句柄不能赋给任意具体 CLR class，因为代理无法继承该 class。以下契约在返回复杂对象时会失败：

```csharp
public sealed class MutableResult
{
    public int Value { get; set; }
}

public interface IBadContract
{
    MutableResult CreateResult();
}
```

可选择以下任一方式：

```csharp
public interface IMutableResult
{
    int Value { get; set; }
}

public interface IGoodContract
{
    IMutableResult CreateResult();        // 强类型远程代理
    object CreateUnknownResult();         // 调用端得到 DummyObject
}
```

`DummyObject` 和 `RemoteObjectReference` 是调用端对句柄的物化包装，不是普通服务实现创建新业务对象时应直接返回的契约类型。需要显式选择这两种包装时，使用动态反射调用并指定期望返回类型，详见[接收远程对象](09-remote-objects.md)。

如果 `MutableResult` 实际是不可变 DTO，则把它改造成可序列化的 `[RemoteByValue]` 快照。

## `object` 的语义

`object` 不代表“任意对象都深度序列化”：

- 实际值是快照类型时，按值返回实际类型；
- 实际值是复杂对象时，调用端得到 `DummyObject`；
- 句柄回到对象拥有端时，可能直接解析为原本的本地对象。

业务契约若希望调用方获得稳定的强类型体验，应使用接口，不要长期依赖 `object`。

## `ref` 和 `out`

强类型接口代理可以写回 `ref`/`out`。反射入口需要传同一个可修改数组：

```csharp
object?[] arguments = [4, null];

var result = await dummy.InvokeAsync(
    "Transform",
    typeof(int),
    [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()],
    genericTypeArguments: null,
    arguments);

int returnValue = (int)result!;
int refValue = (int)arguments[0]!;
string outText = (string)arguments[1]!;
```

`returnValue` 和回写参数是两套独立结果。

## 不支持的 wire 类型

以下签名会抛 `RemoteContractNotSupportedException`：

- 指针和函数指针；
- `Span<T>`、其他 `ref struct`；
- 开放泛型参数值；
- 句柄结果试图赋给不支持代理的具体 class。

## 契约版本建议

1. 先增加新方法或新接口，不要直接改变已部署方法的参数顺序和类型。
2. 快照 DTO 增加字段前验证 MemoryPack 兼容策略。
3. 两端滚动升级时，先部署能理解新旧契约的服务端，再升级客户端。
4. 在连接建立后执行一个版本协商 RPC，而不是只依赖程序集版本号。
5. 为重载和泛型反射调用保留准确的参数类型信息。
