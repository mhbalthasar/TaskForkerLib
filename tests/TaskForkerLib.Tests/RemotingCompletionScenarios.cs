using System.IO.Pipelines;
using System.Reflection;
using MemoryPack;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;

public static class RemotingCompletionScenarios
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine("RUN remoting snapshot classification");
        TestSnapshotClassification();
        Console.WriteLine("RUN remoting registration and disposal");
        await TestAtomicRegistrationAndDisposal();
        Console.WriteLine("RUN remoting RPC/reflection/reference transfer");
        await TestRpcReflectionAndReferenceTransfer();
        Console.WriteLine("RUN remoting export rollback");
        await TestExportRollback();
    }

    private static void TestSnapshotClassification()
    {
        var classifier = new TypeClassifier();
        Assert(!classifier.IsSnapshotType(typeof(byte[])), "byte[] must default to handle transfer");
        Assert(!classifier.IsSnapshotType(typeof(int[])), "mutable arrays must default to handle transfer");
        Assert(!classifier.IsSnapshotType(typeof(string[])), "metadata arrays need an internal opt-in");

        classifier.AddSnapshotType(typeof(byte[]));
        Assert(classifier.IsSnapshotType(typeof(byte[])), "explicit snapshot registration must be honored");
        Assert(new FastSerializer(classifier).SerializeSnapshot(new byte[] { 1, 2 }).Length > 0,
            "explicit byte-array snapshots must verify serializer support");

        var unsupported = new FastSerializer();
        AssertThrows<InvalidOperationException>(() =>
            unsupported.SerializeSnapshot(new UnsupportedSnapshot()));
    }

    private static async Task TestAtomicRegistrationAndDisposal()
    {
        var manager = new RemoteObjectManager();
        var shared = new object();
        Console.WriteLine("RUN atomic concurrent register");
        var handles = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() => manager.Register(shared))));
        Assert(handles.All(handle => handle == handles[0]),
            "concurrent registration created more than one handle");
        Assert(manager.AllLocalHandles.Count == 1, "concurrent registration leaked handles");

        var first = new DisposalProbe();
        var second = new DisposalProbe();
        Console.WriteLine("RUN service replacement");
        manager.Register("replaceable", first);
        manager.Register("replaceable", second);
        Assert(first.DisposeCount == 1, "replacing an unreferenced service did not dispose it");
        Assert(ReferenceEquals(manager.GetService<DisposalProbe>("replaceable"), second),
            "service replacement did not publish the replacement");

        var (left, right) = CompletionConnection.Pair();
        Console.WriteLine("RUN local lease");
        var localManager = new RemoteObjectManager();
        var localTarget = new DisposalProbe();
        var localHandle = localManager.Register(localTarget);
        await using var channel = new ObjectChannel(left, localManager);
        await using var peerConnection = right;
        await using (var lease = new RemoteHandleLease(channel, localHandle))
            Assert(localManager.GetReferenceCount(localHandle) == 1, "local lease did not retain");
        Console.WriteLine("RUN local lease released");
        Assert(localManager.Resolve(localHandle) == null, "local final release did not unregister");
        Assert(localTarget.DisposeCount == 1, "local final release did not dispose target");
    }

    private static async Task TestRpcReflectionAndReferenceTransfer()
    {
        var (ownerConnection, peerConnection) = CompletionConnection.Pair();
        var ownerManager = new RemoteObjectManager();
        var target = new CompletionTarget();
        var handle = ownerManager.Register("completion", target);
        await using var owner = new ObjectChannel(ownerConnection, ownerManager);
        await using var peer = new ObjectChannel(peerConnection, new RemoteObjectManager());
        owner.StartReading();
        peer.StartReading();
        await Task.WhenAll(owner.RemoteEnvironmentReady, peer.RemoteEnvironmentReady)
            .WaitAsync(TimeSpan.FromSeconds(2));

        await using var dummy = new DummyObject(peer, handle);
        Console.WriteLine("RUN remoting ref/out");
        object?[] refArguments = [5, null];
        await dummy.InvokeAsync(nameof(CompletionTarget.Mutate), typeof(void),
            [typeof(int).MakeByRefType(), typeof(string).MakeByRefType()], null, refArguments);
        Assert((int)refArguments[0]! == 12 && (string)refArguments[1]! == "value:12",
            "ref/out values were not returned to the caller argument array");

        Assert((int)(await dummy.InvokeAsync(nameof(CompletionTarget.OptionalAndParams),
            typeof(int), 3))! == 10, "optional parameter binding failed");
        Assert((int)(await dummy.InvokeAsync(nameof(CompletionTarget.OptionalAndParams),
            typeof(int), 3, 4, 5, 6))! == 18, "params expansion failed");
        Assert((int)(await dummy.InvokeAsync(nameof(CompletionTarget.Echo), typeof(int),
            [typeof(int)], [typeof(int)], [37]))! == 37, "generic invocation failed");

        Console.WriteLine("RUN remoting nested event");
        var nestedResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<int> hiddenHandler = value => nestedResult.TrySetResult(
            (int)dummy.Invoke(nameof(CompletionTarget.Double), typeof(int), value)!);
        await dummy.AddEventHandlerAsync("Hidden", hiddenHandler,
            BindingFlags.Instance | BindingFlags.NonPublic);
        await dummy.InvokeAsync(nameof(CompletionTarget.RaiseHidden), typeof(void), 9);
        Assert(await nestedResult.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 18,
            "ordered event dispatch deadlocked during nested synchronous RPC");
        await dummy.RemoveEventHandlerAsync("Hidden", hiddenHandler,
            BindingFlags.Instance | BindingFlags.NonPublic);

        Console.WriteLine("RUN remoting metadata");
        Assert((await dummy.GetRemoteTypesAsync()).Length > 0,
            "protocol-owned string[] metadata snapshot failed");
        Assert((await dummy.GetRemoteMembersAsync()).Length > 0,
            "protocol-owned member descriptor array snapshot failed");
        Assert((await dummy.GetRemoteInterfaceMapsAsync()).Length > 0,
            "interface-map descriptor transfer failed");
        Assert((await dummy.GetRemoteAssemblyInfoAsync()).Name.Length > 0,
            "assembly descriptor transfer failed");
        Assert((await dummy.GetRemoteModuleInfoAsync()).Name.Length > 0,
            "module descriptor transfer failed");
        Assert((await dummy.GetRemoteCustomAttributesAsync(typeof(CompletionMarkerAttribute))).Length == 1,
            "typed attribute filtering failed");

        Console.WriteLine("RUN remoting concrete handle contract");
        await AssertThrowsAsync<RemoteContractNotSupportedException>(async () =>
            await dummy.InvokeAsync(nameof(CompletionTarget.CreateChild), typeof(CompletionChild)));
        await WaitUntil(() => !ownerManager.TryGetHandle(target.LastChild!, out _), TimeSpan.FromSeconds(2));

        await using var child = (DummyObject)(await dummy.InvokeAsync(
            nameof(CompletionTarget.CreateChild), typeof(DummyObject)))!;
        Assert((string)(await child.InvokeAsync(nameof(CompletionChild.Describe), typeof(string)))! == "child",
            "explicit DummyObject handle path failed");
        var childHandle = child.HandleId;
        await child.DisposeAsync();
        await WaitUntil(() => ownerManager.Resolve(childHandle) == null, TimeSpan.FromSeconds(2));
    }

    private static async Task TestExportRollback()
    {
        var connection = new FailingConnection();
        var manager = new RemoteObjectManager();
        await using var channel = new ObjectChannel(connection, manager);
        var argument = new CompletionChild();
        await AssertThrowsAsync<RemoteException>(async () =>
            await RemoteInvoker.InvokeAsync(channel, RemoteHandleId.New(), "NeverSent", typeof(void),
                [typeof(CompletionChild)], null, [argument]));
        Assert(!manager.TryGetHandle(argument, out _),
            "failed frame send did not roll back its reserved exported reference");
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Remoting completion condition was not reached.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    [RemoteByValue]
    private sealed class UnsupportedSnapshot;

    private sealed class DisposalProbe : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    private sealed class FailingConnection : IConnection
    {
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        public string ConnectionId => "failing";
        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;
        public bool IsConnected => true;
        public event EventHandler<string>? Disconnected;
        public ValueTask FlushAsync(CancellationToken ct = default) =>
            ValueTask.FromException(new IOException("injected send failure"));
        public async ValueTask DisposeAsync()
        {
            await _input.Reader.CompleteAsync().ConfigureAwait(false);
            await _output.Writer.CompleteAsync().ConfigureAwait(false);
            Disconnected?.Invoke(this, "disposed");
        }
    }
}

[CompletionMarker("completion")]
internal sealed class CompletionTarget : ICompletionContract
{
    private event Action<int>? Hidden;
    public CompletionChild? LastChild { get; private set; }

    public void Mutate(ref int value, out string text)
    {
        value += 7;
        text = $"value:{value}";
    }

    public int OptionalAndParams(int value, int optional = 7, params int[] rest) =>
        value + optional + rest.Sum();

    public T Echo<T>(T value) => value;
    public int Double(int value) => value * 2;
    public void RaiseHidden(int value) => Hidden?.Invoke(value);
    public CompletionChild CreateChild() => LastChild = new CompletionChild();
}

internal interface ICompletionContract
{
    int Double(int value);
}

internal sealed class CompletionChild
{
    public string Describe() => "child";
}

[AttributeUsage(AttributeTargets.Class)]
internal sealed class CompletionMarkerAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

internal sealed class CompletionConnection : IConnection
{
    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private int _disposed;

    private CompletionConnection(string id, PipeReader input, PipeWriter output)
    {
        ConnectionId = id;
        _input = input;
        _output = output;
    }

    public string ConnectionId { get; }
    public PipeReader Input => _input;
    public PipeWriter Output => _output;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0;
    public event EventHandler<string>? Disconnected;

    public static (CompletionConnection Left, CompletionConnection Right) Pair()
    {
        var leftToRight = new Pipe();
        var rightToLeft = new Pipe();
        return (new CompletionConnection("left", rightToLeft.Reader, leftToRight.Writer),
            new CompletionConnection("right", leftToRight.Reader, rightToLeft.Writer));
    }

    public async ValueTask FlushAsync(CancellationToken ct = default) =>
        await _output.FlushAsync(ct).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _output.CompleteAsync().ConfigureAwait(false);
        await _input.CompleteAsync().ConfigureAwait(false);
        Disconnected?.Invoke(this, "disposed");
    }
}
