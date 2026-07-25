using System.IO.Pipelines;
using System.Reflection;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;

var (serverConnection, clientConnection) = DemoConnection.CreatePair();
var serverObjects = new RemoteObjectManager();
var serviceTarget = new DemoTarget("server-object");
var targetHandle = serverObjects.Register("reflection-demo", serviceTarget);

await using var server = new ObjectChannel(serverConnection, serverObjects);
await using var client = new ObjectChannel(clientConnection, new RemoteObjectManager());
server.StartReading();
client.StartReading();

await using var dummy = new DummyObject(client, targetHandle);
await VerifyRemoteReflectionAsync(dummy);
await VerifyLocalFastPathAsync(server, serverObjects);
await VerifyLifetimeAsync(client, serverObjects);

Console.WriteLine("SCENARIO9_PASS");

static async Task VerifyRemoteReflectionAsync(DummyObject target)
{
    var typeName = await target.GetRemoteTypeNameAsync();
    Require(typeName.Contains(nameof(DemoTarget), StringComparison.Ordinal), "remote type name");
    Require(await target.IsAsync<DemoTarget>(), "remote TypeOf/Is check");
    Require((await target.GetRemoteTypesAsync()).Any(name =>
        name.Contains(nameof(IDisposable), StringComparison.Ordinal)), "remote GetTypes");
    Pass("type identity and assignability");

    await target.SetFieldAsync(nameof(DemoTarget.Counter), typeof(int), 8);
    Require((int)(await target.GetFieldAsync(nameof(DemoTarget.Counter), typeof(int)))! == 8,
        "remote field read/write");
    await target.SetPropertyAsync(nameof(DemoTarget.Name), typeof(string), "renamed-remotely");
    Require((string)(await target.GetPropertyAsync(nameof(DemoTarget.Name), typeof(string)))! ==
        "renamed-remotely", "remote property read/write");
    await target.SetIndexedPropertyAsync("Item", typeof(string), "seven",
        [typeof(int)], [7]);
    Require((string)(await target.GetIndexedPropertyAsync("Item", typeof(string),
        [typeof(int)], [7]))! == "seven", "remote indexer read/write");
    Pass("fields, properties and indexers");

    var stringOverload = await target.InvokeAsync(nameof(DemoTarget.Choose), typeof(string),
        [typeof(string)], null, [null]);
    var intOverload = await target.InvokeAsync(nameof(DemoTarget.Choose), typeof(string),
        [typeof(int)], null, [12]);
    Require((string)stringOverload! == "string:null" && (string)intOverload! == "int:12",
        "exact overload selection");
    var generic = await target.InvokeAsync(nameof(DemoTarget.Echo), typeof(int),
        [typeof(int)], [typeof(int)], [37]);
    Require((int)generic! == 37, "generic method invocation");
    Pass("overload and generic method selection");

    object?[] byRefArguments = [4, null];
    var transform = await target.InvokeAsync(nameof(DemoTarget.Transform), typeof(int),
        [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()], null, byRefArguments);
    Require((int)transform! == 24, "ref/out return value");
    Require((int)byRefArguments[0]! == 12, "ref argument write-back");
    Require((string)byRefArguments[1]! == "renamed-remotely:12", "out argument write-back");
    Pass("ref/out argument write-back");

    var callbackResult = await target.InvokeAsync(nameof(DemoTarget.Apply), typeof(int),
        [typeof(int), typeof(Func<int, int>)], null, [5, (Func<int, int>)(value => value * 3)]);
    Require((int)callbackResult! == 15, "delegate callback argument");
    await using (var remoteDelegate = await target.CreateDelegateAsync<Func<int, int>>(
        nameof(DemoTarget.Double), [typeof(int)]))
        Require(remoteDelegate.Value(21) == 42, "remote method delegate");
    Pass("delegate creation and reverse callback");

    var eventResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    Action<int> handler = value => eventResult.TrySetResult(value);
    await target.AddEventHandlerAsync(nameof(DemoTarget.Changed), handler);
    await target.InvokeAsync(nameof(DemoTarget.SetCounter), typeof(void), 23);
    Require(await eventResult.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 23,
        "remote event callback");
    await target.RemoveEventHandlerAsync(nameof(DemoTarget.Changed), handler);
    Pass("event add, callback and remove");

    var typeInfo = await target.GetRemoteTypeInfoAsync();
    var assemblyInfo = await target.GetRemoteAssemblyInfoAsync();
    var moduleInfo = await target.GetRemoteModuleInfoAsync();
    var interfaceMaps = await target.GetRemoteInterfaceMapsAsync();
    var typeAttributes = await target.GetRemoteCustomAttributesAsync();
    var typedTypeAttributes = await target.GetRemoteCustomAttributesAsync(typeof(DemoTargetAttribute));
    var members = await target.GetRemoteMembersAsync(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    var transformMember = members.Single(member =>
        member.Kind == RemoteMemberKind.Method && member.Name == nameof(DemoTarget.Transform));
    var transformAttributes = await target.GetRemoteMemberCustomAttributesAsync(transformMember);
    var typedTransformAttributes = await target.GetRemoteMemberCustomAttributesAsync(
        transformMember, typeof(DemoTargetAttribute));
    Require(typeInfo.Name == nameof(DemoTarget), "type descriptor name");
    Require(!string.IsNullOrWhiteSpace(typeInfo.Assembly.Name) &&
        !string.IsNullOrWhiteSpace(typeInfo.Module.Name), "assembly/module metadata");
    Require(assemblyInfo.Name == typeInfo.Assembly.Name && moduleInfo.Name == typeInfo.Module.Name,
        "dedicated assembly/module reflection");
    Require(interfaceMaps.Any(map =>
        map.InterfaceTypeName.Contains(nameof(IDisposable), StringComparison.Ordinal)),
        "interface map metadata");
    Require(typeAttributes.Any(attribute =>
        attribute.AttributeTypeName.Contains(nameof(DemoTargetAttribute), StringComparison.Ordinal) &&
        attribute.ConstructorArguments.Any(argument => argument.Value == "scenario-9")),
        "type custom attributes");
    Require(typedTypeAttributes.Length == 1, "typed type attribute query");
    Require(transformMember.Parameters.Length == 2 && transformMember.Parameters[1].IsOut,
        "member parameter metadata");
    Require(transformAttributes.Any(attribute =>
        attribute.AttributeTypeName.Contains(nameof(DemoTargetAttribute), StringComparison.Ordinal) &&
        attribute.NamedArguments.Any(argument => argument.Name == nameof(DemoTargetAttribute.Order) &&
            argument.Value == "4")), "member custom attributes");
    Require(typedTransformAttributes.Length == 1, "typed member attribute query");
    Require(members.Any(member => member.Name == "Item" && member.Parameters.Length == 1),
        "indexer metadata");
    Require(members.Any(member => member.Name == nameof(DemoTarget.Echo) &&
        member.GenericParameters.Length == 1), "generic member metadata");
    Pass("attributes and type/member metadata");
}

static async Task VerifyLocalFastPathAsync(
    ObjectChannel localChannel,
    RemoteObjectManager localObjects)
{
    var localTarget = new DemoTarget("local-fast-path");
    var localHandle = localObjects.Register(localTarget);
    try
    {
        await RemoteInvoker.SetFieldAsync(localChannel, localHandle,
            nameof(DemoTarget.Counter), typeof(int), 9);
        var result = await RemoteInvoker.InvokeAsync(localChannel, localHandle,
            nameof(DemoTarget.Double), typeof(int),
            [typeof(int)], null, [6]);
        Require((int)result! == 12 && localTarget.Counter == 9,
            "same-side RemoteInvoker direct adapter");
        var type = await RemoteInvoker.GetTypeInfoAsync(localChannel, localHandle);
        Require(type.Name == nameof(DemoTarget), "same-side metadata adapter");
    }
    finally
    {
        await localObjects.UnregisterAsync(localHandle);
    }
    Require(localTarget.IsDisposed, "same-side unregister disposal");
    Pass("same-side RemoteInvoker fast path");
}

static async Task VerifyLifetimeAsync(
    ObjectChannel client,
    RemoteObjectManager serverObjects)
{
    var created = await RemoteInvoker.CreateAsync(client, typeof(DemoTarget),
        [typeof(string)], ["constructed-remotely"]);
    var handle = created.HandleId;
    var managedTarget = serverObjects.Resolve<DemoTarget>(handle);
    var kept = await created.KeepAsync();

    await created.DisposeAsync();
    await RequireThrowsAsync<ObjectDisposedException>(async () =>
        await created.GetRemoteTypeNameAsync(), "released DummyObject guard");
    Require(serverObjects.Resolve(handle) != null && !managedTarget.IsDisposed,
        "Keep must retain the managed object");
    var keptResult = await kept.InvokeAsync(nameof(DemoTarget.Greet), typeof(string), "client");
    Require((string)keptResult! == "constructed-remotely: hello client",
        "retained handle remains callable");

    await kept.DisposeAsync();
    await WaitUntilAsync(() => serverObjects.Resolve(handle) == null, TimeSpan.FromSeconds(2));
    Require(managedTarget.IsDisposed, "final release must invoke IDisposable.Dispose");
    await RequireThrowsAsync<ObjectDisposedException>(async () =>
        await kept.GetRemoteTypeNameAsync(), "finally released DummyObject guard");
    Pass("construction, Keep/Release, final disposal and disposed guards");
}

static async Task RequireThrowsAsync<TException>(Func<Task> action, string operation)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"FAILED: {operation} did not throw {typeof(TException).Name}.");
}

static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (!condition())
    {
        if (DateTime.UtcNow >= deadline)
            throw new TimeoutException("Timed out waiting for remote object release.");
        await Task.Delay(20);
    }
}

static void Require(bool condition, string operation)
{
    if (!condition)
        throw new InvalidOperationException($"FAILED: {operation}.");
}

static void Pass(string operation) => Console.WriteLine($"PASS {operation}");

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class DemoTargetAttribute(string label) : Attribute
{
    public string Label { get; } = label;
    public int Order { get; set; }
}

[DemoTarget("scenario-9", Order = 1)]
public sealed class DemoTarget : IDisposable
{
    private readonly Dictionary<int, string> _items = new();
    private int _disposeStarted;

    public int Counter = 3;
    public string Name { get; set; }
    public bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0;
    public string this[int index]
    {
        get => _items.TryGetValue(index, out var value) ? value : "";
        set => _items[index] = value;
    }
    public event Action<int>? Changed;

    public DemoTarget(string name) => Name = name;
    public string Greet(string value) => $"{Name}: hello {value}";
    public string Choose(string? value) => $"string:{value ?? "null"}";
    public string Choose(int value) => $"int:{value}";
    public T Echo<T>(T value) => value;
    public int Double(int value) => value * 2;
    public int Apply(int value, Func<int, int> callback) => callback(value);

    [DemoTarget("ref-out", Order = 4)]
    public int Transform(ref int value, out string description)
    {
        value += Counter;
        description = $"{Name}:{value}";
        return value * 2;
    }

    public void SetCounter(int value)
    {
        Counter = value;
        Changed?.Invoke(value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        Changed = null;
    }
}

internal sealed class DemoConnection : IConnection
{
    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private int _disposed;

    public string ConnectionId { get; }
    public PipeReader Input => _input;
    public PipeWriter Output => _output;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0;
    public event EventHandler<string>? Disconnected;

    private DemoConnection(string id, PipeReader input, PipeWriter output)
    {
        ConnectionId = id;
        _input = input;
        _output = output;
    }

    public static (DemoConnection Server, DemoConnection Client) CreatePair()
    {
        var serverToClient = new Pipe();
        var clientToServer = new Pipe();
        return (new("server", clientToServer.Reader, serverToClient.Writer),
            new("client", serverToClient.Reader, clientToServer.Writer));
    }

    public async ValueTask FlushAsync(CancellationToken ct = default) =>
        await _output.FlushAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _output.CompleteAsync();
        await _input.CompleteAsync();
        Disconnected?.Invoke(this, "disposed");
    }
}
