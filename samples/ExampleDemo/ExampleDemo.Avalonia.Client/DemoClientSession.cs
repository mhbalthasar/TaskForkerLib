using System.Reflection;
using ExampleDemo.Avalonia.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Guardian;
using TaskForkerLib.Remoting;

namespace ExampleDemo.Avalonia.Client;

public sealed record ReflectionTransformResult(
    int ReturnValue,
    int RefValue,
    string OutDescription);

public sealed class DemoClientSession : IAsyncDisposable
{
    private ClientGuardian? _guardian;
    private IDemoRpcService? _rpc;
    private ClientPeer? _peer;
    private IDemoClientPeer? _peerProxy;
    private DummyObject? _target;
    private DummyObject? _keptTarget;
    private Action<int>? _reflectionHandler;

    public const string DefaultEndpoint = "taskforker://127.0.0.1:45831/avalonia-demo";

    public bool IsConnected => _guardian?.IsRunning == true;
    public string Endpoint { get; private set; } = DefaultEndpoint;
    public string TargetHandle => _target?.HandleId.ToString() ?? "No target selected";
    public string KeptHandle => _keptTarget?.HandleId.ToString() ?? "No retained clone";

    public event Action<string>? LogEmitted;
    public event Action<string>? CallbackReceived;
    public event Action<int>? ReflectionEventReceived;
    public event Action? StateChanged;

    public async Task ConnectAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        if (IsConnected)
            return;

        Endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        var guardian = TaskForker.CreateClient()
            .UseTransport(TransportType.TcpLoopback)
            .Build();
        guardian.AutoTerminateOnLost = false;
        guardian.PeerLost += (_, reason) =>
        {
            Log($"Server connection lost: {reason}");
            StateChanged?.Invoke();
        };

        try
        {
            await guardian.ConnectAsync(Endpoint, cancellationToken);
            _guardian = guardian;
            var rpcHandle = await Channel.LookupServiceAsync("demo.rpc")
                ?? throw new InvalidOperationException("Service 'demo.rpc' was not found.");
            _rpc = Channel.ProxyGenerator.CreateProxy<IDemoRpcService>(rpcHandle);
            await SelectServiceTargetAsync();
            Log($"Connected to {Endpoint}");
            StateChanged?.Invoke();
        }
        catch
        {
            await guardian.DisposeAsync();
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        if (_guardian == null)
            return;

        await ClearTargetsAsync();
        await _guardian.DisposeAsync();
        _guardian = null;
        _rpc = null;
        _peer = null;
        _peerProxy = null;
        Log("Disconnected");
        StateChanged?.Invoke();
    }

    public Task<string> EchoAsync(string message) =>
        Task.Run(() => Rpc.Echo(message));

    public Task<int> AddAsync(int left, int right) =>
        Task.Run(() => Rpc.Add(left, right));

    public async Task<string> RegisterCallbackAsync(string clientName)
    {
        _peer = new ClientPeer(clientName, message =>
        {
            Log($"Server callback: {message}");
            CallbackReceived?.Invoke(message);
        });
        var handle = Channel.LocalManager.Register(_peer);
        _peerProxy = Channel.ProxyGenerator.CreateProxy<IDemoClientPeer>(handle);
        var registeredName = await Task.Run(() => Rpc.RegisterClient(_peerProxy));
        Log($"Registered local callback object as '{registeredName}' ({handle})");
        return registeredName;
    }

    public Task<string> RoundTripAsync(string message) =>
        Task.Run(() => Rpc.RoundTrip(message));

    public Task SendCallbackAsync(string message) =>
        Task.Run(() => Rpc.SendToClient(message));

    public Task CompleteSmokeTestAsync() =>
        Task.Run(Rpc.CompleteSmokeTest);

    public async Task SelectServiceTargetAsync()
    {
        var handle = await Channel.LookupServiceAsync("demo.reflection")
            ?? throw new InvalidOperationException("Service 'demo.reflection' was not found.");
        await ReplaceTargetAsync(new DummyObject(Channel, handle));
        Log($"Selected server reflection service {handle}");
    }

    public async Task ConstructTargetAsync(string name)
    {
        var created = await RemoteInvoker.CreateAsync(Channel, typeof(ReflectionDemoObject), name);
        await ReplaceTargetAsync(created);
        Log($"Constructed ReflectionDemoObject on server: {created.HandleId}");
    }

    public async Task<string> InvokeGreetAsync(string recipient)
    {
        var result = await Target.InvokeAsync(nameof(ReflectionDemoObject.Greet), typeof(string), recipient);
        return (string?)result ?? "";
    }

    public async Task<int> IncrementAsync(int amount)
    {
        var result = await Target.InvokeAsync(nameof(ReflectionDemoObject.Increment), typeof(int), amount);
        return (int)(result ?? 0);
    }

    public async Task SetCounterAsync(int value) =>
        await Target.InvokeAsync(nameof(ReflectionDemoObject.SetCounter), typeof(void), value);

    public async Task<int> GetFieldAsync() =>
        (int)(await RemoteInvoker.GetFieldAsync(Channel, Target.HandleId,
            nameof(ReflectionDemoObject.CounterField), typeof(int)) ?? 0);

    public async Task SetFieldAsync(int value) =>
        await RemoteInvoker.SetFieldAsync(Channel, Target.HandleId,
            nameof(ReflectionDemoObject.CounterField), value);

    public async Task<string> GetPropertyAsync() =>
        (string?)(await RemoteInvoker.GetPropertyAsync(Channel, Target.HandleId,
            nameof(ReflectionDemoObject.Name), typeof(string))) ?? "";

    public async Task SetPropertyAsync(string value) =>
        await RemoteInvoker.SetPropertyAsync(Channel, Target.HandleId,
            nameof(ReflectionDemoObject.Name), value);

    public async Task SetIndexerAsync(int index, string value) =>
        await Target.SetIndexedPropertyAsync("Item", typeof(string), value,
            [typeof(int)], [index]);

    public async Task<string> GetIndexerAsync(int index) =>
        (string?)(await Target.GetIndexedPropertyAsync("Item", typeof(string),
            [typeof(int)], [index])) ?? "";

    public async Task<string> InvokeStringOverloadAsync(string value) =>
        (string?)(await Target.InvokeAsync(nameof(ReflectionDemoObject.Describe), typeof(string),
            [typeof(string)], null, [value])) ?? "";

    public async Task<string> InvokeIntOverloadAsync(int value) =>
        (string?)(await Target.InvokeAsync(nameof(ReflectionDemoObject.Describe), typeof(string),
            [typeof(int)], null, [value])) ?? "";

    public async Task<int> InvokeGenericEchoAsync(int value) =>
        (int)(await Target.InvokeAsync(nameof(ReflectionDemoObject.Echo), typeof(int),
            [typeof(int)], [typeof(int)], [value]) ?? 0);

    public async Task<ReflectionTransformResult> InvokeRefOutAsync(int value)
    {
        object?[] arguments = [value, null];
        var result = await Target.InvokeAsync(nameof(ReflectionDemoObject.Transform), typeof(int),
            [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()], null, arguments);
        return new ReflectionTransformResult(
            (int)(result ?? 0),
            (int)(arguments[0] ?? 0),
            (string?)arguments[1] ?? "");
    }

    public async Task<int> InvokeCallbackAsync(int value)
    {
        var result = await Target.InvokeAsync(nameof(ReflectionDemoObject.Apply), typeof(int),
            [typeof(int), typeof(Func<int, int>)], null,
            [value, (Func<int, int>)(input => input * 3)]);
        return (int)(result ?? 0);
    }

    public async Task<int> InvokeRemoteDelegateAsync(int value)
    {
        await using var remoteDelegate = await Target.CreateDelegateAsync<Func<int, int>>(
            nameof(ReflectionDemoObject.Double), [typeof(int)]);
        return remoteDelegate.Value(value);
    }

    public async Task SubscribeReflectionEventAsync()
    {
        if (_reflectionHandler != null)
            return;
        _reflectionHandler = value =>
        {
            Log($"Remote Changed event: {value}");
            ReflectionEventReceived?.Invoke(value);
        };
        await Target.AddEventHandlerAsync(nameof(ReflectionDemoObject.Changed), _reflectionHandler);
        Log("Subscribed to remote Changed event");
    }

    public async Task UnsubscribeReflectionEventAsync()
    {
        if (_reflectionHandler == null || _target == null)
            return;
        await _target.RemoveEventHandlerAsync(nameof(ReflectionDemoObject.Changed), _reflectionHandler);
        _reflectionHandler = null;
        Log("Unsubscribed from remote Changed event");
    }

    public async Task KeepTargetAsync()
    {
        if (_keptTarget != null)
            return;
        _keptTarget = await Target.KeepAsync();
        Log($"Created retained reference {_keptTarget.HandleId}");
        StateChanged?.Invoke();
    }

    public async Task ReleaseKeptTargetAsync()
    {
        if (_keptTarget == null)
            return;
        await _keptTarget.DisposeAsync();
        _keptTarget = null;
        Log("Released retained reference");
        StateChanged?.Invoke();
    }

    public async Task<string> InspectRemoteAsync()
    {
        var typeInfo = await Target.GetRemoteTypeInfoAsync();
        var assemblyInfo = await Target.GetRemoteAssemblyInfoAsync();
        var moduleInfo = await Target.GetRemoteModuleInfoAsync();
        var interfaceMaps = await Target.GetRemoteInterfaceMapsAsync();
        var typeAttributes = await Target.GetRemoteCustomAttributesAsync();
        var members = await Target.GetRemoteMembersAsync(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        var lines = new List<string>
        {
            "REMOTE TYPE DESCRIPTOR",
            $"{typeInfo.FullName}",
            $"Base: {typeInfo.BaseTypeName}",
            $"Assembly: {assemblyInfo.FullName}",
            $"Module: {moduleInfo.Name} ({moduleInfo.ModuleVersionId})",
            $"Interfaces: {string.Join(", ", typeInfo.InterfaceTypeNames)}",
            $"Interface maps: {string.Join("; ", interfaceMaps.Select(map =>
                $"{ShortTypeName(map.InterfaceTypeName)} -> {map.TargetMethodIds.Length} method(s)"))}",
            $"Attributes: {string.Join("; ", typeAttributes.Select(DescribeAttribute))}",
            "",
            $"REMOTE MEMBERS ({members.Length})"
        };
        foreach (var member in members)
        {
            lines.Add($"{member.Kind,-11} {member.Name} | {member.ValueTypeName} | " +
                $"token={member.MetadataToken} | params=[{string.Join(", ", member.Parameters.Select(
                    parameter => $"{parameter.ParameterTypeName} {parameter.Name}"))}]");
            if (member.CustomAttributes.Length > 0)
                lines.Add($"  attributes: {string.Join("; ", member.CustomAttributes.Select(DescribeAttribute))}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    public async Task<string> RunFullReflectionVerificationAsync()
    {
        if (_target == null)
            await SelectServiceTargetAsync();

        var results = new List<string>();
        void Pass(string operation)
        {
            var line = $"PASS {operation}";
            results.Add(line);
            Log(line);
        }

        var target = Target;
        var typeName = await target.GetRemoteTypeNameAsync();
        Verify(typeName.Contains(nameof(ReflectionDemoObject), StringComparison.Ordinal),
            "remote type name");
        Verify(await target.IsAsync<ReflectionDemoBase>(), "remote TypeOf/base-type check");
        Pass("type identity and assignability");

        await target.SetFieldAsync(nameof(ReflectionDemoObject.CounterField), typeof(int), 8);
        Verify((int)(await target.GetFieldAsync(nameof(ReflectionDemoObject.CounterField), typeof(int)))! == 8,
            "field read/write");
        await target.SetPropertyAsync(nameof(ReflectionDemoObject.Name), typeof(string), "verified-remotely");
        Verify((string)(await target.GetPropertyAsync(nameof(ReflectionDemoObject.Name), typeof(string)))! ==
            "verified-remotely", "property read/write");
        await target.SetIndexedPropertyAsync("Item", typeof(string), "index-seven",
            [typeof(int)], [7]);
        Verify((string)(await target.GetIndexedPropertyAsync("Item", typeof(string),
            [typeof(int)], [7]))! == "index-seven", "indexer read/write");
        Pass("fields, properties and indexers");

        Verify(await InvokeStringOverloadAsync("abc") == "string:abc", "string overload");
        Verify(await InvokeIntOverloadAsync(12) == "int:12", "integer overload");
        Verify(await InvokeGenericEchoAsync(37) == 37, "generic method");
        var transform = await InvokeRefOutAsync(4);
        Verify(transform == new ReflectionTransformResult(24, 12, "verified-remotely:12"),
            "ref/out write-back");
        Pass("overloads, generic method and ref/out");

        Verify(await InvokeCallbackAsync(5) == 15, "delegate callback argument");
        Verify(await InvokeRemoteDelegateAsync(21) == 42, "remote method delegate");
        Pass("delegate creation and reverse callback");

        var eventResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<int> handler = value => eventResult.TrySetResult(value);
        await target.AddEventHandlerAsync(nameof(ReflectionDemoObject.Changed), handler);
        try
        {
            await target.InvokeAsync(nameof(ReflectionDemoObject.SetCounter), typeof(void), 23);
            Verify(await eventResult.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 23,
                "event callback");
        }
        finally
        {
            await target.RemoveEventHandlerAsync(nameof(ReflectionDemoObject.Changed), handler);
        }
        Pass("event add, callback and remove");

        var typeInfo = await target.GetRemoteTypeInfoAsync();
        var assemblyInfo = await target.GetRemoteAssemblyInfoAsync();
        var moduleInfo = await target.GetRemoteModuleInfoAsync();
        var interfaceMaps = await target.GetRemoteInterfaceMapsAsync();
        var typeAttributes = await target.GetRemoteCustomAttributesAsync();
        var typedTypeAttributes = await target.GetRemoteCustomAttributesAsync(
            typeof(DemoReflectionAttribute));
        var members = await target.GetRemoteMembersAsync(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var transformMember = members.Single(member => member.Kind == RemoteMemberKind.Method &&
            member.Name == nameof(ReflectionDemoObject.Transform));
        var memberAttributes = await target.GetRemoteMemberCustomAttributesAsync(transformMember);
        var typedMemberAttributes = await target.GetRemoteMemberCustomAttributesAsync(
            transformMember, typeof(DemoReflectionAttribute));
        Verify(typeInfo.Name == nameof(ReflectionDemoObject), "type metadata");
        Verify(!string.IsNullOrWhiteSpace(typeInfo.Assembly.Name) &&
            !string.IsNullOrWhiteSpace(typeInfo.Module.Name), "assembly/module metadata");
        Verify(assemblyInfo.Name == typeInfo.Assembly.Name && moduleInfo.Name == typeInfo.Module.Name,
            "dedicated assembly/module metadata");
        Verify(interfaceMaps.Any(map =>
            map.InterfaceTypeName.Contains(nameof(IDisposable), StringComparison.Ordinal)),
            "interface map metadata");
        Verify(typeAttributes.Any(IsDemoReflectionAttribute), "type attributes");
        Verify(typedTypeAttributes.Length == 1, "typed type attribute query");
        Verify(transformMember.Parameters.Length == 2 && transformMember.Parameters[1].IsOut,
            "ref/out member metadata");
        Verify(memberAttributes.Any(attribute => IsDemoReflectionAttribute(attribute) &&
            attribute.ConstructorArguments.Any(argument => argument.Value == "ref-out")),
            "member attributes");
        Verify(typedMemberAttributes.Length == 1, "typed member attribute query");
        Verify(members.Any(member => member.Name == "Item" && member.Parameters.Length == 1),
            "indexer metadata");
        Verify(members.Any(member => member.Name == nameof(ReflectionDemoObject.Echo) &&
            member.GenericParameters.Length == 1), "generic metadata");
        Pass("attributes and type/member metadata");

        await VerifyLocalFastPathAsync();
        Pass("same-side RemoteInvoker fast path");
        await VerifyRemoteLifetimeAsync();
        Pass("construction, Keep/Release, final Dispose and released guards");

        StateChanged?.Invoke();
        return string.Join(Environment.NewLine, results);
    }

    private async Task ReplaceTargetAsync(DummyObject replacement)
    {
        await ReleaseKeptTargetAsync();
        await UnsubscribeReflectionEventAsync();
        if (_target != null)
            await _target.DisposeAsync();
        _target = replacement;
        StateChanged?.Invoke();
    }

    private async Task ClearTargetsAsync()
    {
        await ReleaseKeptTargetAsync();
        await UnsubscribeReflectionEventAsync();
        if (_target != null)
        {
            await _target.DisposeAsync();
            _target = null;
        }
    }

    private async Task VerifyLocalFastPathAsync()
    {
        var local = new ReflectionDemoObject("client-local", 3);
        var handle = Channel.LocalManager.Register(local);
        try
        {
            await RemoteInvoker.SetFieldAsync(Channel, handle,
                nameof(ReflectionDemoObject.CounterField), typeof(int), 9);
            var result = await RemoteInvoker.InvokeAsync(Channel, handle,
                nameof(ReflectionDemoObject.Double), typeof(int),
                [typeof(int)], null, [6]);
            Verify((int)result! == 12 && local.CounterField == 9,
                "same-side invocation did not execute directly");
            Verify((await RemoteInvoker.GetTypeInfoAsync(Channel, handle)).Name ==
                nameof(ReflectionDemoObject), "same-side metadata adapter");
        }
        finally
        {
            await Channel.LocalManager.UnregisterAsync(handle);
        }
        Verify(local.IsDisposed, "same-side unregister did not dispose the managed object");
    }

    private async Task VerifyRemoteLifetimeAsync()
    {
        var created = await RemoteInvoker.CreateAsync(Channel, typeof(ReflectionDemoObject),
            [typeof(string), typeof(int)], ["lifetime-target", 5]);
        DummyObject? kept = null;
        try
        {
            var instanceId = (string)(await created.GetPropertyAsync(
                nameof(ReflectionDemoObject.InstanceId), typeof(string)))!;
            kept = await created.KeepAsync();
            await created.DisposeAsync();
            await VerifyThrowsAsync<ObjectDisposedException>(async () =>
                await created.GetRemoteTypeNameAsync(), "released original handle");
            Verify(await GetLifecycleAsync(instanceId) == "alive",
                "retained object was disposed before final Release");
            Verify((string)(await kept.InvokeAsync(nameof(ReflectionDemoObject.Greet),
                typeof(string), "client"))! == "lifetime-target: hello client",
                "retained object is not callable");

            await kept.DisposeAsync();
            await WaitUntilAsync(async () => await GetLifecycleAsync(instanceId) == "disposed",
                TimeSpan.FromSeconds(5));
            await VerifyThrowsAsync<ObjectDisposedException>(async () =>
                await kept.GetRemoteTypeNameAsync(), "released retained handle");
        }
        finally
        {
            if (!created.IsDisposed)
                await created.DisposeAsync();
            if (kept is { IsDisposed: false })
                await kept.DisposeAsync();
        }
    }

    private Task<string> GetLifecycleAsync(string instanceId) =>
        Task.Run(() => Rpc.GetReflectionLifecycle(instanceId));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for final remote object disposal.");
            await Task.Delay(25);
        }
    }

    private static async Task VerifyThrowsAsync<TException>(Func<Task> action, string operation)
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
        throw new InvalidOperationException(
            $"{operation} did not throw {typeof(TException).Name}.");
    }

    private static void Verify(bool condition, string operation)
    {
        if (!condition)
            throw new InvalidOperationException($"Reflection verification failed: {operation}.");
    }

    private static bool IsDemoReflectionAttribute(RemoteAttributeDescriptor attribute) =>
        attribute.AttributeTypeName.Contains(nameof(DemoReflectionAttribute), StringComparison.Ordinal);

    private static string DescribeAttribute(RemoteAttributeDescriptor attribute)
    {
        var arguments = attribute.ConstructorArguments
            .Concat(attribute.NamedArguments)
            .Select(argument => $"{argument.Name}={argument.Value}");
        return $"{ShortTypeName(attribute.AttributeTypeName)}({string.Join(", ", arguments)})";
    }

    private static string ShortTypeName(string assemblyQualifiedName) =>
        assemblyQualifiedName.Split(',')[0];

    private ClientGuardian Guardian =>
        _guardian ?? throw new InvalidOperationException("Connect to the server first.");
    private ObjectChannel Channel =>
        Guardian.Channel ?? throw new InvalidOperationException("The RPC channel is unavailable.");
    private IDemoRpcService Rpc =>
        _rpc ?? throw new InvalidOperationException("Connect to the server first.");
    private DummyObject Target =>
        _target ?? throw new InvalidOperationException("Select or construct a remote target first.");

    private void Log(string message) =>
        LogEmitted?.Invoke($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}

internal sealed class ClientPeer : IDemoClientPeer
{
    private readonly Action<string> _receive;

    public ClientPeer(string clientName, Action<string> receive)
    {
        ClientName = clientName;
        _receive = receive;
    }

    public string ClientName { get; }

    public string Transform(string value) => $"{ClientName}:{value.ToUpperInvariant()}";

    public void Receive(string message) => _receive(message);
}
