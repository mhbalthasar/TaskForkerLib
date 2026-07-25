// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Reflection;
using System.Runtime.CompilerServices;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;
using TaskForkerLib.Launcher;

namespace TaskForkerLib.Remoting;

public class ObjectChannel : IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly RemoteObjectManager _localManager;
    private readonly RemoteObjectManager _remoteManager;
    private readonly FastSerializer _serializer;
    private readonly TypeClassifier _classifier;
    private readonly ProxyGenerator _proxyGenerator;
    private readonly ConcurrentDictionary<uint, PendingCall> _pendingCalls = new();
    private readonly ConcurrentDictionary<string, List<(Delegate Handler, RemoteHandleId Handle)>> _eventCallbacks = new();
    private readonly ConcurrentDictionary<ulong, Delegate> _delegateStore = new();
    private readonly ConcurrentDictionary<(ulong Handle, string Event, Delegate Handler), RemoteHandleId> _eventCallbackHandles = new();
    private readonly Dictionary<ulong, Task> _referenceOperationTails = new();
    private readonly object _referenceOperationGate = new();
    private readonly ConditionalWeakTable<Delegate, RemoteHandleLease> _remoteDelegateLeases = new();
    private readonly Dictionary<RemoteHandleId, int> _inboundRetains = new();
    private readonly object _inboundRetainGate = new();

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // Event accessors on DispatchProxy are synchronous. Keep their frames ordered
    // with the next method call without blocking the caller (or a read-loop thread).
    private readonly object _eventSendGate = new();
    private Task _eventSendTail = Task.CompletedTask;
    private readonly object _eventDispatchGate = new();
    private Task _eventDispatchTail = Task.CompletedTask;
    private readonly object _inboundEventBindingGate = new();
    private Task _inboundEventBindingTail = Task.CompletedTask;
    private readonly TaskCompletionSource<VirtualEnvironmentInfo> _remoteEnvironmentReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _localEnvironmentAcknowledged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _localEnvironmentDescriptionSent = Task.CompletedTask;
    private uint _nextMessageId = 1;
    private bool _disposed;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private TaskCompletionSource<bool>? _disconnectAck;
    private VirtualEnvironmentInfo _localEnvironment = VirtualEnvironmentContext.Current;
    private int _remoteRequestedDisconnect;
    private int _connectionCleanupStarted;

    public event EventHandler<(string EventName, object?[] Args)>? LocalEventFired;
    public event Action? PongReceived;
    public event Action<Exception?>? Closed;

    public ObjectChannel(
        IConnection connection,
        RemoteObjectManager localManager,
        FastSerializer? serializer = null,
        TypeClassifier? classifier = null)
    {
        _connection = connection;
        _localManager = localManager;
        _remoteManager = new RemoteObjectManager(serializer);
        _serializer = serializer ?? new FastSerializer();
        _classifier = classifier ?? TypeClassifier.Default;
        _proxyGenerator = new ProxyGenerator(localManager, this, serializer, classifier);
    }

    public RemoteObjectManager LocalManager => _localManager;
    public RemoteObjectManager RemoteManager => _remoteManager;
    public ProxyGenerator ProxyGenerator => _proxyGenerator;
    public VirtualEnvironmentInfo RemoteEnvironment { get; private set; } = new();
    public PathConverter RemotePathConverter => new(RemoteEnvironment);
    public bool RemoteRequestedDisconnect => Volatile.Read(ref _remoteRequestedDisconnect) != 0;
    public Task<VirtualEnvironmentInfo> RemoteEnvironmentReady => _remoteEnvironmentReady.Task;
    public Task LocalEnvironmentDescriptionSent => _localEnvironmentDescriptionSent;
    public Task LocalEnvironmentAcknowledged => _localEnvironmentAcknowledged.Task;

    public void StartReading()
    {
        if (_readTask != null)
            return;
        Volatile.Write(ref _remoteRequestedDisconnect, 0);
        _readCts = new CancellationTokenSource();
        _readTask = ReadLoopAsync(_readCts.Token);
        _localEnvironmentDescriptionSent = SendLocalEnvironmentAsync().AsTask();
        _ = ObserveInitialEnvironmentSendAsync(_localEnvironmentDescriptionSent);
    }

    public async ValueTask<VirtualEnvironmentInfo> WaitRemoteEnvironmentAsync(
        CancellationToken cancellationToken = default) =>
        await _remoteEnvironmentReady.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    public void SetLocalEnvironment(VirtualEnvironmentInfo environment) => _localEnvironment = environment;

    private ValueTask SendLocalEnvironmentAsync() => SendAsync(MessageType.EnvironmentDescribe, 0,
        System.Text.Encoding.UTF8.GetBytes(VirtualEnvironmentContext.Encode(_localEnvironment)),
        CancellationToken.None);

    private async Task ObserveInitialEnvironmentSendAsync(Task sendTask)
    {
        try
        {
            await sendTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _remoteEnvironmentReady.TrySetException(ex);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_connection is IFrameLeaseConnection frameConnection)
                await ReadFrameLeaseLoopAsync(frameConnection, ct).ConfigureAwait(false);
            else
                await ReadPipeLoopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) when (!_connection.IsConnected) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ObjectChannel] Read error: {ex.Message}");
        }
        finally
        {
            CleanupConnectionState();
            _remoteEnvironmentReady.TrySetException(
                new EndOfStreamException("The connection closed before remote environment negotiation completed."));
            _localEnvironmentAcknowledged.TrySetException(
                new EndOfStreamException("The connection closed before local environment acknowledgement."));
            if (!_disposed)
                Closed?.Invoke(null);
        }
    }

    private async Task ReadPipeLoopAsync(CancellationToken ct)
    {
        var reader = _connection.Input;
        while (!ct.IsCancellationRequested)
        {
            var result = await reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = result.Buffer;
            while (MessageFramer.TryParseFrame(buffer, out var type, out var msgId, out var payload))
            {
                var payloadBytes = payload.ToArray();
                buffer = buffer.Slice(payload.End);
                TraceProtocol("RECV", type, msgId, payloadBytes.Length);
                DispatchFrame(type, msgId, payloadBytes, ct);
                if (!RunsInBackground(type))
                    await HandleMessageAsync(type, msgId, payloadBytes, ct).ConfigureAwait(false);
            }
            reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted || result.IsCanceled)
                break;
        }
    }

    private async Task ReadFrameLeaseLoopAsync(IFrameLeaseConnection connection, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var lease = await connection.AcquireFrameReadLeaseAsync(ct).ConfigureAwait(false);
            MessageType type;
            uint msgId;
            byte[]? backgroundPayload = null;
            try
            {
                var frame = new ReadOnlySequence<byte>(lease.Memory);
                if (!MessageFramer.TryParseFrame(frame, out type, out msgId, out var payload) ||
                    payload.Length + MessageFramer.HeaderSize != frame.Length)
                    throw new InvalidDataException("The shared-memory lease did not contain one complete frame.");

                if (RunsInBackground(type))
                    backgroundPayload = payload.ToArray();
                else
                    await HandleMessageAsync(type, msgId, payload.First, ct).ConfigureAwait(false);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            if (backgroundPayload != null)
                DispatchFrame(type, msgId, backgroundPayload, ct);
        }
    }

    private static bool RunsInBackground(MessageType type) =>
        type is MessageType.Ping or MessageType.EnvironmentDescribe or
            MessageType.Disconnect or MessageType.MethodInvoke or
            MessageType.DelegateInvoke or MessageType.ServiceLookup or
            MessageType.EventBind or MessageType.EventUnbind or MessageType.EventFire;

    private void DispatchFrame(MessageType type, uint msgId, byte[] payload, CancellationToken ct)
    {
        if (type == MessageType.EventFire)
        {
            QueueInboundEvent(payload);
            return;
        }
        if (type is MessageType.EventBind or MessageType.EventUnbind)
        {
            QueueInboundEventBinding(type, msgId, payload, ct);
            return;
        }
        if (RunsInBackground(type))
        {
            var bindingBarrier = type is MessageType.MethodInvoke or MessageType.DelegateInvoke
                ? GetInboundEventBindingBarrier()
                : Task.CompletedTask;
            var work = Task.Run(async () =>
            {
                await bindingBarrier.ConfigureAwait(false);
                await HandleMessageAsync(type, msgId, payload, ct).ConfigureAwait(false);
            }, ct);
            _ = work.ContinueWith(
                completed =>
                {
                    if (completed.IsFaulted && completed.Exception != null)
                        LogBackgroundFailure(
                            type, completed.Exception.GetBaseException(), ct);
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void QueueInboundEventBinding(
        MessageType type, uint msgId, byte[] payload, CancellationToken ct)
    {
        lock (_inboundEventBindingGate)
        {
            var previous = _inboundEventBindingTail;
            _inboundEventBindingTail = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    await HandleMessageAsync(type, msgId, payload, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogBackgroundFailure(type, ex, ct);
                }
            });
        }
    }

    private void LogBackgroundFailure(
        MessageType type, Exception exception, CancellationToken cancellationToken)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || !_connection.IsConnected)
            return;
        Console.Error.WriteLine(
            $"[ObjectChannel] Background {type} handling failed: {exception.Message}");
    }

    private Task GetInboundEventBindingBarrier()
    {
        lock (_inboundEventBindingGate)
            return _inboundEventBindingTail;
    }

    private void QueueInboundEvent(byte[] payload)
    {
        lock (_eventDispatchGate)
        {
            var previous = _eventDispatchTail;
            _eventDispatchTail = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    await HandleEventFire(payload).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[ObjectChannel] Event dispatch error: {ex.Message}");
                }
            });
        }
    }

    private async ValueTask HandleMessageAsync(
        MessageType type, uint msgId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        switch (type)
        {
            case MessageType.Ping:
                await SendAsync(MessageType.Pong, 0, Array.Empty<byte>(), ct).ConfigureAwait(false);
                break;

            case MessageType.Pong:
                PongReceived?.Invoke();
                break;

            case MessageType.MethodInvoke:
                await HandleMethodInvoke(payload, msgId, ct).ConfigureAwait(false);
                break;

            case MessageType.MethodResult:
                HandleMethodResult(msgId, payload);
                break;

            case MessageType.DelegateResult:
                HandleMethodResult(msgId, payload);
                break;

            case MessageType.MethodError:
                HandleMethodError(msgId, payload);
                break;

            case MessageType.EventBind:
                await HandleEventBindWithAcknowledgementAsync(msgId, payload, ct)
                    .ConfigureAwait(false);
                break;

            case MessageType.EventUnbind:
                await HandleEventUnbindWithAcknowledgementAsync(msgId, payload, ct)
                    .ConfigureAwait(false);
                break;

            case MessageType.EventFire:
                QueueInboundEvent(payload.ToArray());
                break;

            case MessageType.DelegateInvoke:
                await HandleDelegateInvoke(payload, msgId, ct).ConfigureAwait(false);
                break;

            case MessageType.ServiceLookup:
                await HandleServiceLookup(payload, msgId, ct).ConfigureAwait(false);
                break;

            case MessageType.ServiceLookupResult:
                HandleServiceLookupResult(msgId, payload);
                break;

            case MessageType.ObjectDestroy:
                await HandleObjectDestroy(payload).ConfigureAwait(false);
                break;

            case MessageType.ObjectRetain:
                HandleObjectRetain(payload);
                break;

            case MessageType.EnvironmentDescribe:
                RemoteEnvironment = VirtualEnvironmentContext.Decode(
                    System.Text.Encoding.UTF8.GetString(payload.Span));
                await SendAsync(MessageType.EnvironmentDescribeAck, 0, Array.Empty<byte>(), ct)
                    .ConfigureAwait(false);
                _remoteEnvironmentReady.TrySetResult(RemoteEnvironment);
                break;

            case MessageType.EnvironmentDescribeAck:
                _localEnvironmentAcknowledged.TrySetResult(true);
                break;

            case MessageType.Disconnect:
                await SendAsync(MessageType.DisconnectAck, msgId, Array.Empty<byte>(), ct)
                    .ConfigureAwait(false);
                Volatile.Write(ref _remoteRequestedDisconnect, 1);
                _readCts?.Cancel();
                break;

            case MessageType.DisconnectAck:
                Volatile.Read(ref _disconnectAck)?.TrySetResult(true);
                break;
        }
    }

    private async Task HandleMethodInvoke(ReadOnlyMemory<byte> payload, uint msgId, CancellationToken ct)
    {
        var packet = _serializer.Deserialize<MethodInvokePacket>(payload.Span);
        var handleId = new RemoteHandleId(packet.ObjectHandleId);
        var obj = _localManager.Resolve(handleId);

        if (packet.MethodName.StartsWith("$tf.", StringComparison.Ordinal))
        {
            try
            {
                var result = await InvokeReflectionOperationAsync(handleId, obj, packet)
                    .ConfigureAwait(false);
                if (result is InvocationOutcome outcome)
                    await SendMethodResult(msgId, outcome.Result, ct, allowProtocolSnapshot: true,
                        outcome.Parameters, outcome.Arguments).ConfigureAwait(false);
                else
                    await SendMethodResult(msgId, result, ct, allowProtocolSnapshot: true)
                        .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendError(msgId, (ex.InnerException ?? ex).Message, ct).ConfigureAwait(false);
            }
            return;
        }

        if (obj == null)
        {
            await SendError(msgId,
                $"Object not found: handle 0x{packet.ObjectHandleId:X16}", ct).ConfigureAwait(false);
            return;
        }

        var objType = obj.GetType();
        var method = FindMethod(objType, packet);
        if (method == null)
        {
            await SendError(msgId, $"Method not found: {packet.MethodName}", ct).ConfigureAwait(false);
            return;
        }
        var args = DeserializeArguments(packet, method);

        try
        {
            var result = await AwaitInvocationResult(method.Invoke(obj, args), method.ReturnType)
                .ConfigureAwait(false);
            await SendMethodResult(msgId, result, ct, parameters: method.GetParameters(),
                invocationArguments: args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var innerEx = ex.InnerException ?? ex;
            await SendError(msgId, innerEx.Message, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask<object?> InvokeReflectionOperationAsync(
        RemoteHandleId handleId, object? target, MethodInvokePacket packet)
    {
        if (packet.MethodName is "$tf.create" or "$tf.create.v2")
        {
            if (!handleId.IsRegistry || packet.Arguments.Length == 0)
                throw new InvalidOperationException("Invalid remote create request.");
            var typeName = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
            var type = Type.GetType(typeName ?? "", throwOnError: true)!;
            var isV2 = packet.MethodName == "$tf.create.v2";
            var flags = isV2
                ? (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0)
                : BindingFlags.Instance | BindingFlags.Public;
            var argumentOffset = isV2 ? 2 : 1;
            var constructors = type.GetConstructors(flags);
            var suppliedTypes = packet.ParameterTypeNames.Skip(argumentOffset)
                .Select(ResolveType).ToArray();
            var constructor = constructors
                .Select(candidate => (Constructor: candidate,
                    Score: ScoreParameters(candidate.GetParameters(), suppliedTypes,
                        allowOptionalAndParams: true)))
                .Where(static candidate => candidate.Score >= 0)
                .OrderBy(static candidate => candidate.Score)
                .Select(static candidate => candidate.Constructor)
                .FirstOrDefault()
                ?? throw new MissingMethodException(type.FullName, ".ctor");
            var parameters = constructor.GetParameters();
            var values = DeserializeArguments(packet.Arguments[argumentOffset..],
                packet.ParameterTypeNames[argumentOffset..], parameters);
            return constructor.Invoke(values);
        }

        if (target == null)
            throw new InvalidOperationException($"Object not found: {handleId}");

        return packet.MethodName switch
        {
            "$tf.type-name" => target.GetType().AssemblyQualifiedName ?? target.GetType().FullName ?? target.GetType().Name,
            "$tf.types" => EnumerateTypeNames(target.GetType()),
            "$tf.type-info" => RemoteReflectionDescriptorFactory.DescribeType(target.GetType()),
            "$tf.assembly-info" => RemoteReflectionDescriptorFactory.DescribeAssembly(target.GetType().Assembly),
            "$tf.module-info" => RemoteReflectionDescriptorFactory.DescribeModule(target.GetType().Module),
            "$tf.interface-maps" => RemoteReflectionDescriptorFactory.DescribeInterfaceMaps(target.GetType()),
            "$tf.members" => RemoteReflectionDescriptorFactory.DescribeMembers(target.GetType(),
                (BindingFlags)(int)(DeserializeArgument(packet.Arguments[0], typeof(int)) ?? 0)),
            "$tf.attributes" => DescribeTypeAttributes(target.GetType(),
                (bool)(DeserializeArgument(packet.Arguments[0], typeof(bool)) ?? false)),
            "$tf.attributes.typed" => DescribeTypeAttributes(target.GetType(),
                    (bool)(DeserializeArgument(packet.Arguments[1], typeof(bool)) ?? false))
                .Where(attribute => attribute.AttributeTypeName ==
                    (string?)DeserializeArgument(packet.Arguments[0], typeof(string)))
                .ToArray(),
            "$tf.member-attributes" => DescribeMemberAttributes(target.GetType(), packet),
            "$tf.member-attributes.typed" => DescribeTypedMemberAttributes(target.GetType(), packet),
            "$tf.get-field" => GetField(target, packet),
            "$tf.set-field" => SetField(target, packet),
            "$tf.get-property" => GetProperty(target, packet),
            "$tf.set-property" => SetProperty(target, packet),
            "$tf.get-property.v2" => GetProperty(target, packet),
            "$tf.set-property.v2" => SetProperty(target, packet),
            "$tf.get-indexed-property" => GetIndexedProperty(target, packet),
            "$tf.set-indexed-property" => SetIndexedProperty(target, packet),
            "$tf.invoke" => await InvokeExplicitMethodAsync(target, packet),
            "$tf.create-delegate" => CreateMethodDelegate(target, packet),
            _ => throw new MissingMethodException($"Unknown reflection operation: {packet.MethodName}"),
        };
    }

    private async ValueTask<InvocationOutcome> InvokeExplicitMethodAsync(
        object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string))
            ?? throw new ArgumentException("Method name is required.");
        var parameterTypeNames = (string[]?)DeserializeArgument(packet.Arguments[1], typeof(string[]))
            ?? Array.Empty<string>();
        var genericTypeNames = (string[]?)DeserializeArgument(packet.Arguments[2], typeof(string[]))
            ?? Array.Empty<string>();
        var parameterTypes = parameterTypeNames.Select(ResolveType).ToArray();
        var genericTypes = genericTypeNames.Select(ResolveType).ToArray();
        var method = ResolveInvocationMethod(target.GetType(), name, parameterTypes, genericTypes);
        var parameters = method.GetParameters();
        var values = DeserializeArguments(packet.Arguments[3..], parameterTypeNames, parameters);
        var result = await AwaitInvocationResult(method.Invoke(target, values), method.ReturnType)
            .ConfigureAwait(false);
        return new InvocationOutcome(result, parameters, values);
    }

    private Delegate CreateMethodDelegate(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string))
            ?? throw new ArgumentException("Method name is required.");
        var parameterTypes = ((string[]?)DeserializeArgument(packet.Arguments[1], typeof(string[]))
            ?? Array.Empty<string>()).Select(ResolveType).ToArray();
        var genericTypes = ((string[]?)DeserializeArgument(packet.Arguments[2], typeof(string[]))
            ?? Array.Empty<string>()).Select(ResolveType).ToArray();
        var delegateTypeName = (string?)DeserializeArgument(packet.Arguments[3], typeof(string))
            ?? throw new ArgumentException("Delegate type is required.");
        var delegateType = ResolveType(delegateTypeName);
        if (!typeof(Delegate).IsAssignableFrom(delegateType))
            throw new ArgumentException($"{delegateType} is not a delegate type.");
        var method = ResolveExplicitMethod(target.GetType(), name, parameterTypes, genericTypes);
        return method.CreateDelegate(delegateType, method.IsStatic ? null : target);
    }

    private object? GetField(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var flags = packet.Arguments.Length > 1
            ? (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0)
            : BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var field = target.GetType().GetField(name!, flags)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        return field.GetValue(target);
    }

    private object? SetField(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var hasFlags = packet.Arguments.Length > 2;
        var flags = hasFlags
            ? (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0)
            : BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var field = target.GetType().GetField(name!, flags)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        field.SetValue(target, DeserializeArgument(packet.Arguments[hasFlags ? 2 : 1], field.FieldType));
        return null;
    }

    private object? GetProperty(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var flags = packet.Arguments.Length > 1
            ? (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0)
            : BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var property = target.GetType().GetProperty(name!, flags)
            ?? throw new MissingMemberException(target.GetType().FullName, name);
        return property.GetValue(target);
    }

    private object? SetProperty(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var hasFlags = packet.Arguments.Length > 2;
        var flags = hasFlags
            ? (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0)
            : BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var property = target.GetType().GetProperty(name!, flags)
            ?? throw new MissingMemberException(target.GetType().FullName, name);
        property.SetValue(target, DeserializeArgument(packet.Arguments[hasFlags ? 2 : 1], property.PropertyType));
        return null;
    }

    private object? GetIndexedProperty(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var flags = (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0);
        var indexTypeNames = (string[]?)DeserializeArgument(packet.Arguments[2], typeof(string[]))
            ?? Array.Empty<string>();
        var indexTypes = indexTypeNames.Select(ResolveType).ToArray();
        var property = ResolveIndexedProperty(target.GetType(), name!, indexTypes, flags);
        var parameters = property.GetIndexParameters();
        var indexes = new object?[parameters.Length];
        for (var i = 0; i < indexes.Length; i++)
            indexes[i] = DeserializeArgument(packet.Arguments[i + 3], parameters[i].ParameterType);
        return property.GetValue(target, indexes);
    }

    private object? SetIndexedProperty(object target, MethodInvokePacket packet)
    {
        var name = (string?)DeserializeArgument(packet.Arguments[0], typeof(string));
        var flags = (BindingFlags)(int)(DeserializeArgument(packet.Arguments[1], typeof(int)) ?? 0);
        var indexTypeNames = (string[]?)DeserializeArgument(packet.Arguments[2], typeof(string[]))
            ?? Array.Empty<string>();
        var indexTypes = indexTypeNames.Select(ResolveType).ToArray();
        var property = ResolveIndexedProperty(target.GetType(), name!, indexTypes, flags);
        var parameters = property.GetIndexParameters();
        var value = DeserializeArgument(packet.Arguments[3], property.PropertyType);
        var indexes = new object?[parameters.Length];
        for (var i = 0; i < indexes.Length; i++)
            indexes[i] = DeserializeArgument(packet.Arguments[i + 4], parameters[i].ParameterType);
        property.SetValue(target, value, indexes);
        return null;
    }

    private static PropertyInfo ResolveIndexedProperty(
        Type type, string name, Type[] indexTypes, BindingFlags flags)
    {
        return type.GetProperties(flags).FirstOrDefault(property =>
                   property.Name == name &&
                   property.GetIndexParameters().Select(parameter => parameter.ParameterType)
                       .SequenceEqual(indexTypes))
               ?? throw new MissingMemberException(type.FullName, name);
    }

    private static MethodInfo ResolveExplicitMethod(
        Type type, string name, Type[] parameterTypes, Type[] genericTypes)
    {
        var candidates = type.GetMethods(BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => method.Name == name &&
                method.GetParameters().Length == parameterTypes.Length)
            .ToArray();

        foreach (var candidate in candidates)
        {
            MethodInfo closed;
            if (genericTypes.Length == 0)
            {
                if (candidate.IsGenericMethodDefinition)
                    continue;
                closed = candidate;
            }
            else
            {
                if (!candidate.IsGenericMethodDefinition ||
                    candidate.GetGenericArguments().Length != genericTypes.Length)
                    continue;
                try { closed = candidate.MakeGenericMethod(genericTypes); }
                catch (ArgumentException) { continue; }
            }

            if (closed.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(parameterTypes))
                return closed;
        }

        throw new MissingMethodException(type.FullName, name);
    }

    private static MethodInfo ResolveInvocationMethod(
        Type type, string name, Type[] suppliedTypes, Type[] genericTypes)
    {
        return type.GetMethods(BindingFlags.Instance | BindingFlags.Static |
                    BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => method.Name == name)
            .Select(method => CloseGenericCandidate(method, genericTypes))
            .Where(static method => method != null)
            .Select(method => (Method: method!, Score: ScoreCandidate(
                method!, suppliedTypes, allowOptionalAndParams: true)))
            .Where(static candidate => candidate.Score >= 0)
            .OrderBy(static candidate => candidate.Score)
            .ThenBy(static candidate => candidate.Method.MetadataToken)
            .Select(static candidate => candidate.Method)
            .FirstOrDefault()
            ?? throw new MissingMethodException(type.FullName, name);
    }

    private static Type ResolveType(string typeName) =>
        Type.GetType(typeName, throwOnError: true)!;

    private static string[] EnumerateTypeNames(Type type)
    {
        var types = new List<Type>();
        for (var current = type; current != null; current = current.BaseType)
            types.Add(current);
        types.AddRange(type.GetInterfaces());
        return types.Distinct().Select(RemoteReflectionDescriptorFactory.TypeName).ToArray();
    }

    private static RemoteAttributeDescriptor[] DescribeTypeAttributes(Type type, bool inherit)
    {
        var attributes = new List<CustomAttributeData>();
        var seenSingle = new HashSet<Type>();
        for (var current = type; current != null; current = inherit ? current.BaseType : null)
        {
            foreach (var attribute in current.CustomAttributes)
            {
                var usage = attribute.AttributeType.GetCustomAttribute<AttributeUsageAttribute>()
                    ?? new AttributeUsageAttribute(AttributeTargets.All);
                if (current != type && !usage.Inherited)
                    continue;
                if (!usage.AllowMultiple && !seenSingle.Add(attribute.AttributeType))
                    continue;
                attributes.Add(attribute);
            }
        }
        return RemoteReflectionDescriptorFactory.DescribeAttributes(attributes);
    }

    private RemoteAttributeDescriptor[] DescribeMemberAttributes(
        Type targetType, MethodInvokePacket packet)
    {
        var memberId = (string?)DeserializeArgument(packet.Arguments[0], typeof(string))
            ?? throw new ArgumentException("Member id is required.");
        var inherit = packet.Arguments.Length > 1 &&
            (bool)(DeserializeArgument(packet.Arguments[1], typeof(bool)) ?? false);
        return RemoteReflectionDescriptorFactory.DescribeMemberAttributes(targetType, memberId, inherit);
    }

    private RemoteAttributeDescriptor[] DescribeTypedMemberAttributes(
        Type targetType, MethodInvokePacket packet)
    {
        var memberId = (string?)DeserializeArgument(packet.Arguments[0], typeof(string))
            ?? throw new ArgumentException("Member id is required.");
        var attributeTypeName = (string?)DeserializeArgument(packet.Arguments[1], typeof(string))
            ?? throw new ArgumentException("Attribute type is required.");
        var inherit = packet.Arguments.Length > 2 &&
            (bool)(DeserializeArgument(packet.Arguments[2], typeof(bool)) ?? false);
        return RemoteReflectionDescriptorFactory.DescribeMemberAttributes(targetType, memberId, inherit)
            .Where(attribute => attribute.AttributeTypeName == attributeTypeName)
            .ToArray();
    }

    private static async ValueTask<object?> AwaitInvocationResult(object? result, Type returnType)
    {
        if (returnType == typeof(Task))
        {
            await (Task)result!;
            return null;
        }
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            return await (dynamic)result!;
        if (returnType == typeof(ValueTask))
        {
            await (ValueTask)result!;
            return null;
        }
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            return await (dynamic)result!;
        return result;
    }

    private object? DeserializeArgument(RemoteCallArgument argument, Type targetType)
    {
        targetType = NormalizeWireType(targetType);
        RemoteContract.ValidateWireType(targetType, "RPC argument");
        if (argument.Data.Length == 0)
            return null;
        if (!argument.IsRemoteHandle)
        {
            var runtimeType = argument.RuntimeTypeName == null
                ? null
                : Type.GetType(argument.RuntimeTypeName, throwOnError: false);
            var deserializeType = runtimeType != null && targetType.IsAssignableFrom(runtimeType)
                ? runtimeType
                : targetType;
            return _serializer.Deserialize(argument.Data, deserializeType);
        }
        var handle = _serializer.Deserialize<RemoteHandleId>(argument.Data);
        var local = _localManager.Resolve(handle);
        if (local != null)
        {
            if (targetType == typeof(object) || targetType.IsInstanceOfType(local))
                return local;
            throw RemoteContract.ConcreteHandle(targetType, "RPC argument");
        }
        if (typeof(Delegate).IsAssignableFrom(targetType))
            return CreateRemoteDelegateProxy(targetType, handle, retain: !argument.ReferenceRetained);
        if (targetType == typeof(RemoteObjectReference))
            return new RemoteObjectReference(this, handle, argument.ReferenceRetained);
        if (targetType == typeof(object) || targetType == typeof(DummyObject) ||
            targetType == typeof(IRemoteProxy))
            return new DummyObject(this, handle, argument.ReferenceRetained);
        if (targetType.IsInterface)
            return typeof(ProxyGenerator)
                .GetMethod(nameof(ProxyGenerator.CreateProxy), [typeof(RemoteHandleId), typeof(bool)])!
                .MakeGenericMethod(targetType)
                .Invoke(_proxyGenerator, [handle, !argument.ReferenceRetained]);
        if (argument.ReferenceRetained)
            _ = ReleaseRemoteAsync(handle);
        throw RemoteContract.ConcreteHandle(targetType, "RPC argument");
    }

    private async Task SendMethodResult(
        uint msgId, object? result, CancellationToken ct,
        bool allowProtocolSnapshot = false,
        ParameterInfo[]? parameters = null,
        object?[]? invocationArguments = null)
    {
        byte[] resultData;
        byte resultKind;
        string? runtimeTypeName = null;
        var resultReferenceRetained = false;
        var resultHandle = RemoteHandleId.None;
        var updatedIndices = Array.Empty<int>();
        var updatedArguments = Array.Empty<RemoteCallArgument>();

        try
        {
            if (result == null)
            {
                resultData = Array.Empty<byte>();
                resultKind = 0;
            }
            else if (result is IRemoteProxy proxy)
            {
                resultData = _serializer.Serialize(proxy.HandleId);
                resultKind = 2;
            }
            else if (_classifier.IsSnapshotType(result.GetType()))
            {
                resultData = _serializer.SerializeSnapshot(result);
                resultKind = 1;
                runtimeTypeName = result.GetType().AssemblyQualifiedName;
            }
            else if (allowProtocolSnapshot && IsProtocolSnapshotType(result.GetType()))
            {
                resultData = FastSerializer.SerializeObject(result);
                resultKind = 1;
                runtimeTypeName = result.GetType().AssemblyQualifiedName;
            }
            else
            {
                resultHandle = _localManager.Register(result);
                ReservePeerReference(resultHandle);
                resultReferenceRetained = true;
                if (result is Delegate callback)
                    BindDelegate(resultHandle, callback);
                resultData = _serializer.Serialize(resultHandle);
                resultKind = 2;
            }

            (updatedIndices, updatedArguments) = SerializeUpdatedArguments(parameters, invocationArguments);

            var packet = new MethodResultPacket(true, resultData, resultKind: resultKind,
                runtimeTypeName: runtimeTypeName, referenceRetained: resultReferenceRetained,
                updatedArgumentIndices: updatedIndices, updatedArguments: updatedArguments);
            var payload = _serializer.Serialize(packet);
            await SendAsync(MessageType.MethodResult, msgId, payload, ct).ConfigureAwait(false);
        }
        catch
        {
            if (resultReferenceRetained)
                RollbackPeerReference(resultHandle);
            RollbackTransferredReferences(updatedArguments);
            throw;
        }
    }

    private (int[] Indices, RemoteCallArgument[] Arguments) SerializeUpdatedArguments(
        ParameterInfo[]? parameters, object?[]? invocationArguments)
    {
        if (parameters == null || invocationArguments == null)
            return (Array.Empty<int>(), Array.Empty<RemoteCallArgument>());
        var indices = new List<int>();
        var arguments = new List<RemoteCallArgument>();
        try
        {
            for (var i = 0; i < parameters.Length; i++)
            {
                if (!parameters[i].ParameterType.IsByRef && !parameters[i].IsOut)
                    continue;
                indices.Add(i);
                arguments.Add(SerializeArgument(
                    NormalizeWireType(parameters[i].ParameterType), invocationArguments[i],
                    protocolSnapshot: false));
            }
            return (indices.ToArray(), arguments.ToArray());
        }
        catch
        {
            RollbackTransferredReferences(arguments);
            throw;
        }
    }

    private static bool IsProtocolSnapshotType(Type type)
    {
        if (!type.IsArray || type.GetArrayRank() != 1)
            return false;
        var elementType = type.GetElementType()!;
        return elementType == typeof(string) ||
               elementType == typeof(RemoteTypeDescriptor) ||
               elementType == typeof(RemoteMemberDescriptor) ||
               elementType == typeof(RemoteAttributeDescriptor) ||
               elementType == typeof(RemoteParameterDescriptor) ||
               elementType == typeof(RemoteInterfaceMapDescriptor) ||
               elementType == typeof(RemoteGenericParameterDescriptor);
    }

    private async Task SendError(uint msgId, string error, CancellationToken ct)
    {
        var packet = new MethodResultPacket(false, Array.Empty<byte>(), error);
        var payload = _serializer.Serialize(packet);
        await SendAsync(MessageType.MethodError, msgId, payload, ct);
    }

    private object?[] DeserializeArguments(MethodInvokePacket packet, MethodInfo method)
        => DeserializeArguments(packet.Arguments, packet.ParameterTypeNames, method.GetParameters());

    private object?[] DeserializeArguments(
        RemoteCallArgument[] args, string[] suppliedTypeNames, ParameterInfo[] parameters)
    {
        var result = new object?[parameters.Length];
        var hasParamArray = parameters.Length > 0 &&
            parameters[^1].GetCustomAttribute<ParamArrayAttribute>() != null;
        var fixedCount = hasParamArray ? parameters.Length - 1 : parameters.Length;
        var suppliedFixed = Math.Min(args.Length, fixedCount);
        for (var i = 0; i < suppliedFixed; i++)
            result[i] = DeserializeArgument(args[i], parameters[i].ParameterType);

        for (var i = suppliedFixed; i < fixedCount; i++)
        {
            if (!parameters[i].IsOptional)
                throw new TargetParameterCountException(
                    $"Required parameter '{parameters[i].Name}' was not supplied.");
            result[i] = parameters[i].DefaultValue;
        }

        if (hasParamArray)
        {
            var arrayType = parameters[^1].ParameterType;
            var elementType = arrayType.GetElementType()!;
            var suppliedAsArray = args.Length == parameters.Length &&
                suppliedTypeNames.Length == args.Length &&
                ResolveType(suppliedTypeNames[^1]) == arrayType;
            if (suppliedAsArray)
            {
                result[^1] = DeserializeArgument(args[^1], arrayType);
            }
            else
            {
                var expandedCount = Math.Max(0, args.Length - fixedCount);
                var expanded = Array.CreateInstance(elementType, expandedCount);
                for (var i = 0; i < expandedCount; i++)
                    expanded.SetValue(DeserializeArgument(args[fixedCount + i], elementType), i);
                result[^1] = expanded;
            }
        }

        return result;
    }

    internal Delegate CreateRemoteDelegateProxy(Type delegateType, RemoteHandleId handle, bool retain)
    {
        var lease = retain ? new RemoteHandleLease(this, handle) : null;
        var invoke = delegateType.GetMethod("Invoke") ?? throw new InvalidOperationException("Invalid delegate type.");
        var parameters = invoke.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var values = System.Linq.Expressions.Expression.NewArrayInit(typeof(object), parameters.Select(p =>
            System.Linq.Expressions.Expression.Convert(p, typeof(object))));
        var invocationTarget = new RemoteDelegateProxyTarget(this);
        var call = System.Linq.Expressions.Expression.Call(
            System.Linq.Expressions.Expression.Constant(invocationTarget),
            nameof(RemoteDelegateProxyTarget.Invoke), null,
            System.Linq.Expressions.Expression.Constant(handle),
            System.Linq.Expressions.Expression.Constant(invoke.ReturnType), values);
        System.Linq.Expressions.Expression body = invoke.ReturnType == typeof(void)
            ? System.Linq.Expressions.Expression.Block(call, System.Linq.Expressions.Expression.Empty())
            : System.Linq.Expressions.Expression.Convert(call, invoke.ReturnType);
        var proxy = System.Linq.Expressions.Expression.Lambda(delegateType, body, parameters).Compile();
        if (lease != null)
            _remoteDelegateLeases.Add(proxy, lease);
        return proxy;
    }

    private static MethodInfo? FindMethod(Type objectType, MethodInvokePacket packet)
    {
        var flags = packet.BindingFlags == 0
            ? BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
            : (BindingFlags)packet.BindingFlags;
        var suppliedTypes = packet.ParameterTypeNames.Select(ResolveType).ToArray();
        var genericTypes = packet.GenericTypeArgumentNames.Select(ResolveType).ToArray();
        var candidates = new List<MethodInfo>();
        candidates.AddRange(objectType.GetMethods(flags).Where(method => method.Name == packet.MethodName));
        foreach (var contract in objectType.GetInterfaces())
        {
            var map = objectType.GetInterfaceMap(contract);
            for (var i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i].Name == packet.MethodName)
                    candidates.Add(map.TargetMethods[i]);
            }
        }

        return candidates
            .Select(candidate => CloseGenericCandidate(candidate, genericTypes))
            .Where(static candidate => candidate != null)
            .Select(candidate => (Method: candidate!, Score: ScoreCandidate(
                candidate!, suppliedTypes, packet.AllowOptionalAndParamArray)))
            .Where(static candidate => candidate.Score >= 0)
            .OrderBy(static candidate => candidate.Score)
            .ThenBy(static candidate => candidate.Method.MetadataToken)
            .Select(static candidate => candidate.Method)
            .FirstOrDefault();
    }

    private static MethodInfo? CloseGenericCandidate(MethodInfo method, Type[] genericTypes)
    {
        if (genericTypes.Length == 0)
            return method.IsGenericMethodDefinition ? null : method;
        if (!method.IsGenericMethodDefinition || method.GetGenericArguments().Length != genericTypes.Length)
            return null;
        try { return method.MakeGenericMethod(genericTypes); }
        catch (ArgumentException) { return null; }
    }

    private static int ScoreCandidate(MethodInfo method, Type[] suppliedTypes, bool allowOptionalAndParams) =>
        ScoreParameters(method.GetParameters(), suppliedTypes, allowOptionalAndParams);

    private static int ScoreParameters(
        ParameterInfo[] parameters, Type[] suppliedTypes, bool allowOptionalAndParams)
    {
        var hasParams = parameters.Length > 0 &&
            parameters[^1].GetCustomAttribute<ParamArrayAttribute>() != null;
        var fixedCount = hasParams ? parameters.Length - 1 : parameters.Length;
        var requiredCount = parameters.Take(fixedCount).Count(parameter => !parameter.IsOptional);
        if (suppliedTypes.Length < requiredCount ||
            (!hasParams && suppliedTypes.Length > parameters.Length) ||
            (!allowOptionalAndParams && suppliedTypes.Length != parameters.Length))
            return -1;

        var score = Math.Max(0, parameters.Length - suppliedTypes.Length) * 4;
        var fixedSupplied = Math.Min(suppliedTypes.Length, fixedCount);
        for (var i = 0; i < fixedSupplied; i++)
        {
            var match = ScoreTypeMatch(parameters[i].ParameterType, suppliedTypes[i]);
            if (match < 0)
                return -1;
            score += match;
        }

        if (!hasParams)
        {
            if (parameters.Skip(suppliedTypes.Length).Any(parameter => !parameter.IsOptional))
                return -1;
            return score;
        }

        if (suppliedTypes.Length == parameters.Length &&
            ScoreTypeMatch(parameters[^1].ParameterType, suppliedTypes[^1]) >= 0)
            return score;

        var elementType = parameters[^1].ParameterType.GetElementType()!;
        for (var i = fixedCount; i < suppliedTypes.Length; i++)
        {
            var match = ScoreTypeMatch(elementType, suppliedTypes[i]);
            if (match < 0)
                return -1;
            score += match + 2;
        }
        return score + 1;
    }

    private static int ScoreTypeMatch(Type parameterType, Type suppliedType)
    {
        parameterType = NormalizeWireType(parameterType);
        suppliedType = NormalizeWireType(suppliedType);
        if (parameterType == suppliedType)
            return 0;
        if (suppliedType == typeof(object))
            return parameterType.IsValueType ? -1 : 3;
        return parameterType.IsAssignableFrom(suppliedType) ? 1 : -1;
    }

    private void HandleMethodResult(uint msgId, ReadOnlyMemory<byte> payload)
    {
        if (_pendingCalls.TryRemove(msgId, out var entry))
        {
            var packet = _serializer.Deserialize<MethodResultPacket>(payload.Span);
            if (packet.Success)
            {
                try
                {
                    ApplyUpdatedArguments(entry, packet);
                }
                catch (Exception ex)
                {
                    entry.Tcs.TrySetException(ex);
                    return;
                }
                if (packet.ResultKind == 1 && packet.ResultData.Length > 0)
                {
                    var runtimeType = packet.RuntimeTypeName == null ? null : Type.GetType(packet.RuntimeTypeName, throwOnError: false);
                    var targetType = runtimeType ?? entry.ReturnType ?? typeof(object);
                    entry.Tcs.TrySetResult(FastSerializer.DeserializeObject(packet.ResultData, targetType));
                }
                else if (packet.ResultKind == 2 && packet.ResultData.Length > 0)
                {
                    entry.Tcs.TrySetResult(new RemoteHandleResult(
                        _serializer.Deserialize<RemoteHandleId>(packet.ResultData),
                        packet.ReferenceRetained));
                }
                else
                {
                    entry.Tcs.TrySetResult(null);
                }
            }
            else
            {
                entry.Tcs.TrySetException(new RemoteException(packet.ErrorMessage ?? "Unknown error"));
            }
        }
    }

    private void ApplyUpdatedArguments(PendingCall entry, MethodResultPacket packet)
    {
        if (entry.ArgumentValues == null || entry.ParameterTypes == null)
            return;
        if (packet.UpdatedArgumentIndices.Length != packet.UpdatedArguments.Length)
            throw new RemoteException("The remote peer returned malformed ref/out argument updates.");

        for (var i = 0; i < packet.UpdatedArgumentIndices.Length; i++)
        {
            var index = packet.UpdatedArgumentIndices[i];
            if ((uint)index >= (uint)entry.ArgumentValues.Length ||
                (uint)index >= (uint)entry.ParameterTypes.Length)
                throw new RemoteException("The remote peer returned an invalid ref/out argument index.");
            var targetType = NormalizeWireType(entry.ParameterTypes[index]);
            entry.ArgumentValues[index] = DeserializeArgument(packet.UpdatedArguments[i], targetType);
        }
    }

    private void HandleMethodError(uint msgId, ReadOnlyMemory<byte> payload)
    {
        if (_pendingCalls.TryRemove(msgId, out var entry))
        {
            var packet = _serializer.Deserialize<MethodResultPacket>(payload.Span);
            entry.Tcs.TrySetException(new RemoteException(packet.ErrorMessage ?? "Remote method error"));
        }
    }

    private Task HandleEventBind(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var packet = _serializer.Deserialize<EventBindPacket>(payload.Span);
        var handleId = new RemoteHandleId(packet.ObjectHandleId);
        var obj = _localManager.Resolve(handleId);

        if (obj == null)
            throw new KeyNotFoundException(
                $"Object not found: handle 0x{packet.ObjectHandleId:X16}");

        var bindingFlags = packet.BindingFlags == 0
            ? BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
            : (BindingFlags)packet.BindingFlags;
        var eventField = obj.GetType().GetEvent(packet.EventName, bindingFlags);
        if (eventField == null)
            throw new MissingMemberException(obj.GetType().FullName, packet.EventName);

        var callbackHandleId = new RemoteHandleId(packet.CallbackHandleId);

        // Create a wrapper delegate that, when invoked, sends EventFire
        var handlerType = eventField.EventHandlerType;
        var invokeMethod = handlerType!.GetMethod("Invoke")!;
        var paramTypes = invokeMethod.GetParameters().Select(p => p.ParameterType).ToArray();

        var delegateInstance = CreateEventWrapper(handlerType, packet.EventName, callbackHandleId, paramTypes, ct);

        AddEventHandler(eventField, obj, delegateInstance);

        var key = $"{packet.ObjectHandleId:X16}:{packet.EventName}";
        if (!_eventCallbacks.ContainsKey(key))
            _eventCallbacks[key] = new List<(Delegate, RemoteHandleId)>();
        _eventCallbacks[key].Add((delegateInstance, callbackHandleId));
        return Task.CompletedTask;
    }

    private async Task HandleEventBindWithAcknowledgementAsync(
        uint msgId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        try
        {
            await HandleEventBind(payload, ct).ConfigureAwait(false);
            if (msgId != 0)
                await SendEventAcknowledgementAsync(msgId, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (msgId != 0)
                await SendError(msgId, (exception.InnerException ?? exception).Message, ct)
                    .ConfigureAwait(false);
            else
                throw;
        }
    }

    private Delegate CreateEventWrapper(Type handlerType, string eventName, RemoteHandleId callbackHandleId,
        Type[] paramTypes, CancellationToken ct)
    {
        // Create an Action<...> or Func<...> that serializes args and sends EventFire
        var method = new Func<object?[], Task>(async (args) =>
        {
            RemoteCallArgument[] argData = [];
            var sent = false;
            try
            {
                argData = SerializeArguments(paramTypes, args);
                var firePacket = new EventFirePacket(callbackHandleId.Value, eventName, argData);
                var payload = _serializer.Serialize(firePacket);
                await QueueEventFrameAsync(MessageType.EventFire, payload).ConfigureAwait(false);
                sent = true;
            }
            catch { }
            finally
            {
                if (!sent)
                    RollbackTransferredReferences(argData);
            }
        });

        var parameters = paramTypes.Select((t, i) => Expression.Parameter(t, $"arg{i}")).ToArray();
        var array = Expression.NewArrayInit(typeof(object), parameters.Select(p => Expression.Convert(p, typeof(object))));
        var invoke = Expression.Call(Expression.Constant(method), method.GetType().GetMethod("Invoke")!, array);
        var body = Expression.Block(invoke, Expression.Empty());
        return Expression.Lambda(handlerType, body, parameters).Compile();
    }

    private void HandleEventUnbind(ReadOnlyMemory<byte> payload)
    {
        var packet = _serializer.Deserialize<EventBindPacket>(payload.Span);
        var handleId = new RemoteHandleId(packet.ObjectHandleId);
        var key = $"{packet.ObjectHandleId:X16}:{packet.EventName}";

        if (_eventCallbacks.TryGetValue(key, out var handlers))
        {
            var obj = _localManager.Resolve(handleId);
            if (obj != null)
            {
                var bindingFlags = packet.BindingFlags == 0
                    ? BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                    : (BindingFlags)packet.BindingFlags;
                var eventField = obj.GetType().GetEvent(packet.EventName, bindingFlags);
                if (eventField != null)
                {
                    var selected = packet.CallbackHandleId == 0
                        ? handlers.ToArray()
                        : handlers.Where(x => x.Handle.Value == packet.CallbackHandleId).ToArray();
                    foreach (var (handler, _) in selected)
                    {
                        RemoveEventHandler(eventField, obj, handler);
                        handlers.RemoveAll(x => ReferenceEquals(x.Handler, handler));
                    }
                }
            }
            // Keep the remaining subscriptions tracked so a later unbind can remove
            // exactly that handler. Remove the entry only after the final wrapper is gone.
            if (handlers.Count == 0)
                _eventCallbacks.TryRemove(key, out _);
        }
    }

    private async Task HandleEventUnbindWithAcknowledgementAsync(
        uint msgId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        try
        {
            HandleEventUnbind(payload);
            if (msgId != 0)
                await SendEventAcknowledgementAsync(msgId, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (msgId != 0)
                await SendError(msgId, (exception.InnerException ?? exception).Message, ct)
                    .ConfigureAwait(false);
            else
                throw;
        }
    }

    private ValueTask SendEventAcknowledgementAsync(uint msgId, CancellationToken ct)
    {
        var payload = _serializer.Serialize(new MethodResultPacket(true,
            Array.Empty<byte>(), resultKind: 0));
        return SendAsync(MessageType.MethodResult, msgId, payload, ct);
    }

    private ValueTask HandleEventFire(ReadOnlyMemory<byte> payload)
    {
        var packet = _serializer.Deserialize<EventFirePacket>(payload.Span);
        var callbackHandle = new RemoteHandleId(packet.ObjectHandleId);

        if (_delegateStore.TryGetValue(callbackHandle.Value, out var d))
        {
            var invokeMethod = d.GetType().GetMethod("Invoke")!;
            var parameters = invokeMethod.GetParameters();
            var args = new object?[packet.Args.Length];

            for (int i = 0; i < packet.Args.Length; i++)
            {
                if (packet.Args[i].Data.Length == 0)
                {
                    args[i] = null;
                }
                else if (packet.Args[i].IsRemoteHandle)
                {
                    args[i] = DeserializeArgument(packet.Args[i], parameters[i].ParameterType);
                }
                else
                {
                    args[i] = DeserializeArgument(packet.Args[i], parameters[i].ParameterType);
                }
            }

            d.DynamicInvoke(args);
            LocalEventFired?.Invoke(this, (packet.EventName, args));
        }
        return ValueTask.CompletedTask;
    }

    private async Task HandleDelegateInvoke(ReadOnlyMemory<byte> payload, uint msgId, CancellationToken ct)
    {
        var packet = _serializer.Deserialize<MethodInvokePacket>(payload.Span);
        var callbackHandle = new RemoteHandleId(packet.ObjectHandleId);

        if (_delegateStore.TryGetValue(callbackHandle.Value, out var d))
        {
            var invokeMethod = d.GetType().GetMethod("Invoke")!;
            var args = DeserializeArguments(packet, invokeMethod);
            try
            {
                var result = await AwaitInvocationResult(d.DynamicInvoke(args), invokeMethod.ReturnType)
                    .ConfigureAwait(false);
                await SendMethodResult(msgId, result, ct, parameters: invokeMethod.GetParameters(),
                    invocationArguments: args).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var resultPacket = new MethodResultPacket(false, Array.Empty<byte>(), ex.Message);
                var respPayload = _serializer.Serialize(resultPacket);
                await SendAsync(MessageType.MethodError, msgId, respPayload, ct)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            await SendError(msgId, $"Delegate not found: {callbackHandle}", ct)
                .ConfigureAwait(false);
        }
    }

    private async Task HandleServiceLookup(ReadOnlyMemory<byte> payload, uint msgId, CancellationToken ct)
    {
        var packet = _serializer.Deserialize<ServiceLookupPacket>(payload.Span);
        var found = _localManager.TryGetServiceHandle(packet.ServiceName, out var handle);
        var result = new ServiceLookupResultPacket(found, found ? handle.Value : 0);
        var respPayload = _serializer.Serialize(result);
        await SendAsync(MessageType.ServiceLookupResult, msgId, respPayload, ct);
    }

    private void HandleServiceLookupResult(uint msgId, ReadOnlyMemory<byte> payload)
    {
        if (_pendingCalls.TryRemove(msgId, out var entry))
        {
            var packet = _serializer.Deserialize<ServiceLookupResultPacket>(payload.Span);
            entry.Tcs.TrySetResult(packet.Found ? new RemoteHandleId(packet.HandleId) : null);
        }
    }

    private async Task HandleObjectDestroy(ReadOnlyMemory<byte> payload)
    {
        var handle = _serializer.Deserialize<RemoteHandleId>(payload.Span);
        lock (_inboundRetainGate)
        {
            if (!_inboundRetains.TryGetValue(handle, out var count) || count <= 0)
                return;
            if (count == 1)
                _inboundRetains.Remove(handle);
            else
                _inboundRetains[handle] = count - 1;
            if (count == 1)
                _delegateStore.TryRemove(handle.Value, out _);
        }
        await _localManager.ReleaseAsync(handle).ConfigureAwait(false);
    }

    private void HandleObjectRetain(ReadOnlyMemory<byte> payload)
    {
        var handle = _serializer.Deserialize<RemoteHandleId>(payload.Span);
        lock (_inboundRetainGate)
        {
            if (Volatile.Read(ref _connectionCleanupStarted) != 0)
                return;
            if (_localManager.Resolve(handle) == null)
                return;
            _localManager.Retain(handle);
            _inboundRetains[handle] = _inboundRetains.GetValueOrDefault(handle) + 1;
        }
    }

    private void CleanupConnectionState()
    {
        if (Interlocked.Exchange(ref _connectionCleanupStarted, 1) != 0)
            return;

        CleanupEventCallbacks();
        _eventCallbackHandles.Clear();
        _delegateStore.Clear();
        _remoteDelegateLeases.Clear();

        lock (_inboundRetainGate)
        {
            foreach (var (handle, count) in _inboundRetains)
            {
                for (var i = 0; i < count; i++)
                    _localManager.Release(handle);
            }
            _inboundRetains.Clear();
        }
    }

    private void CleanupEventCallbacks()
    {
        foreach (var (key, handlers) in _eventCallbacks)
        {
            var separator = key.IndexOf(':');
            if (separator <= 0 ||
                !ulong.TryParse(key.AsSpan(0, separator),
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var handleValue))
                continue;
            var target = _localManager.Resolve(new RemoteHandleId(handleValue));
            var eventName = key[(separator + 1)..];
            var eventInfo = target?.GetType().GetEvent(eventName,
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (eventInfo == null)
                continue;
            foreach (var (handler, _) in handlers.ToArray())
            {
                try { RemoveEventHandler(eventInfo, target, handler); }
                catch { }
            }
        }
        _eventCallbacks.Clear();
    }

    private static void AddEventHandler(EventInfo eventInfo, object target, Delegate handler)
    {
        var accessor = eventInfo.GetAddMethod(nonPublic: true)
            ?? throw new MissingMethodException(eventInfo.DeclaringType?.FullName, $"add_{eventInfo.Name}");
        accessor.Invoke(accessor.IsStatic ? null : target, [handler]);
    }

    private static void RemoveEventHandler(EventInfo eventInfo, object? target, Delegate handler)
    {
        var accessor = eventInfo.GetRemoveMethod(nonPublic: true)
            ?? throw new MissingMethodException(eventInfo.DeclaringType?.FullName, $"remove_{eventInfo.Name}");
        accessor.Invoke(accessor.IsStatic ? null : target, [handler]);
    }

    public ValueTask RetainRemoteAsync(RemoteHandleId handle)
    {
        return new ValueTask(QueueReferenceOperation(handle, MessageType.ObjectRetain));
    }

    public ValueTask ReleaseRemoteAsync(RemoteHandleId handle)
    {
        return new ValueTask(QueueReferenceOperation(handle, MessageType.ObjectDestroy));
    }

    private Task QueueReferenceOperation(RemoteHandleId handle, MessageType messageType)
    {
        lock (_referenceOperationGate)
        {
            var previous = _referenceOperationTails.GetValueOrDefault(handle.Value, Task.CompletedTask);
            var current = SendReferenceOperationAfterAsync(previous, handle, messageType);
            _referenceOperationTails[handle.Value] = current;
            _ = RemoveReferenceOperationTailAsync(handle.Value, current);
            return current;
        }
    }

    private async Task SendReferenceOperationAfterAsync(
        Task previous, RemoteHandleId handle, MessageType messageType)
    {
        await previous.ConfigureAwait(false);
        await SendAsync(messageType, 0, _serializer.Serialize(handle), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task RemoveReferenceOperationTailAsync(ulong handle, Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch { }
        lock (_referenceOperationGate)
        {
            if (_referenceOperationTails.TryGetValue(handle, out var current) &&
                ReferenceEquals(current, operation))
                _referenceOperationTails.Remove(handle);
        }
    }

    internal void QueueFinalizedRelease(RemoteHandleId handle, Task retainTask)
    {
        _ = ReleaseFinalizedHandleAsync(handle, retainTask);
    }

    private async Task ReleaseFinalizedHandleAsync(RemoteHandleId handle, Task retainTask)
    {
        try
        {
            await retainTask.ConfigureAwait(false);
            if (!_disposed)
                await ReleaseRemoteAsync(handle).ConfigureAwait(false);
        }
        catch
        {
            // Finalizers cannot provide delivery guarantees; channel teardown clears state.
        }
    }

    // Public API: Invoke remote method and wait for result
    public async ValueTask<object?> InvokeRemoteMethodAsync(
        RemoteHandleId handleId, string methodName,
        RemoteCallArgument[] args, Type returnType, Type[]? parameterTypes = null,
        object?[]? argumentValues = null, Type[]? argumentValueTypes = null,
        Type[]? genericTypeArguments = null,
        BindingFlags bindingFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
    {
        var msgId = Interlocked.Increment(ref _nextMessageId);
        var wireReturnType = UnwrapReturnType(returnType);
        RemoteContract.ValidateWireType(wireReturnType, $"Return type of '{methodName}'");
        if (parameterTypes != null)
        {
            foreach (var parameterType in parameterTypes)
                RemoteContract.ValidateWireType(parameterType, $"Parameter of '{methodName}'");
        }
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[msgId] = new PendingCall(
            tcs, wireReturnType, argumentValueTypes ?? parameterTypes, argumentValues);

        var sent = false;
        try
        {
            var packet = new MethodInvokePacket(handleId.Value, methodName, args,
                parameterTypes?.Select(t => t.AssemblyQualifiedName ?? t.FullName ?? t.Name).ToArray(),
                genericTypeArguments?.Select(t => t.AssemblyQualifiedName ?? t.FullName ?? t.Name).ToArray(),
                (int)bindingFlags);
            var payload = _serializer.Serialize(packet);
            await AwaitEventSendBarrierAsync().ConfigureAwait(false);
            await SendAsync(MessageType.MethodInvoke, msgId, payload, CancellationToken.None)
                .ConfigureAwait(false);
            sent = true;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var registration = cts.Token.Register(() => tcs.TrySetCanceled());

            var result = await tcs.Task.ConfigureAwait(false);

            if (result is RemoteHandleResult remoteHandle)
                return MaterializeRemoteHandle(remoteHandle, wireReturnType);

            return result;
        }
        catch (RemoteContractNotSupportedException)
        {
            _pendingCalls.TryRemove(msgId, out _);
            throw;
        }
        catch (Exception ex)
        {
            _pendingCalls.TryRemove(msgId, out _);
            throw new RemoteException($"Remote call failed: {methodName}", ex);
        }
        finally
        {
            if (!sent)
                RollbackTransferredReferences(args);
        }
    }

    public object? InvokeRemoteDelegateForReturn(RemoteHandleId handle, Type returnType, object?[] args)
    {
        if (returnType == typeof(void))
        {
            InvokeRemoteDelegateCoreAsync(handle, args, typeof(void)).AsTask().GetAwaiter().GetResult();
            return null;
        }
        if (returnType == typeof(Task))
            return InvokeRemoteDelegateCoreAsync(handle, args, typeof(void)).AsTask();
        if (returnType == typeof(ValueTask))
            return new ValueTask(InvokeRemoteDelegateCoreAsync(handle, args, typeof(void)).AsTask());
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            return GetType().GetMethod(nameof(InvokeRemoteDelegateTaskAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0]).Invoke(this, [handle, args]);
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            return GetType().GetMethod(nameof(InvokeRemoteDelegateValueTaskAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0]).Invoke(this, [handle, args]);
        return InvokeRemoteDelegateCoreAsync(handle, args, returnType).AsTask().GetAwaiter().GetResult();
    }

    private async Task<T?> InvokeRemoteDelegateTaskAsync<T>(RemoteHandleId handle, object?[] args) =>
        (T?)await InvokeRemoteDelegateCoreAsync(handle, args, typeof(T));

    private async ValueTask<T?> InvokeRemoteDelegateValueTaskAsync<T>(RemoteHandleId handle, object?[] args) =>
        (T?)await InvokeRemoteDelegateCoreAsync(handle, args, typeof(T));

    private async ValueTask<object?> InvokeRemoteDelegateCoreAsync(RemoteHandleId handle, object?[] args, Type returnType)
    {
        _delegateStore.TryGetValue(handle.Value, out var callback);
        var invoke = callback?.GetType().GetMethod("Invoke");
        var parameterTypes = invoke?.GetParameters().Select(p => p.ParameterType).ToArray()
            ?? args.Select(a => a?.GetType() ?? typeof(object)).ToArray();
        var serialized = SerializeArguments(parameterTypes, args);
        var msgId = Interlocked.Increment(ref _nextMessageId);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[msgId] = new PendingCall(tcs, returnType, parameterTypes, args);
        var packet = new MethodInvokePacket(handle.Value, "Invoke", serialized,
            parameterTypes.Select(t => t.AssemblyQualifiedName ?? t.FullName ?? t.Name).ToArray());
        await AwaitEventSendBarrierAsync().ConfigureAwait(false);
        var sent = false;
        try
        {
            await SendAsync(MessageType.DelegateInvoke, msgId, _serializer.Serialize(packet), CancellationToken.None)
                .ConfigureAwait(false);
            sent = true;
            var result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            return result is RemoteHandleResult remoteHandle
                ? MaterializeRemoteHandle(remoteHandle, returnType)
                : result;
        }
        finally
        {
            if (!sent)
                RollbackTransferredReferences(serialized);
        }
    }

    internal RemoteCallArgument[] SerializeArguments(Type[] parameterTypes, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        if (args != null && args.Length != parameterTypes.Length)
            throw new ArgumentException("Argument and parameter-type counts must match.", nameof(args));
        var result = new RemoteCallArgument[parameterTypes.Length];
        try
        {
            for (var i = 0; i < result.Length; i++)
                result[i] = SerializeArgument(parameterTypes[i], args?[i], protocolSnapshot: false);
            return result;
        }
        catch
        {
            RollbackTransferredReferences(result);
            throw;
        }
    }

    internal RemoteCallArgument[] SerializeProtocolArguments(Type[] parameterTypes, object?[] args)
    {
        if (parameterTypes.Length != args.Length)
            throw new ArgumentException("Argument and parameter-type counts must match.", nameof(args));
        var result = new RemoteCallArgument[parameterTypes.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = SerializeArgument(parameterTypes[i], args[i], protocolSnapshot: true);
        return result;
    }

    private RemoteCallArgument SerializeArgument(Type declaredType, object? value, bool protocolSnapshot)
    {
        var wireType = NormalizeWireType(declaredType);
        RemoteContract.ValidateWireType(wireType, "RPC argument");
        if (value == null)
            return new RemoteCallArgument(protocolSnapshot ? (byte)2 : (byte)0, Array.Empty<byte>());

        if (value is IRemoteProxy proxy)
            return new RemoteCallArgument(1, _serializer.Serialize(proxy.HandleId));

        if (protocolSnapshot)
            return new RemoteCallArgument(2, FastSerializer.SerializeObject(value),
                RemoteReflectionDescriptorFactory.TypeName(value.GetType()));

        if (_classifier.IsSnapshotType(value.GetType()))
            return new RemoteCallArgument(0, _serializer.SerializeSnapshot(value),
                RemoteReflectionDescriptorFactory.TypeName(value.GetType()));

        var handle = _localManager.Register(value);
        ReservePeerReference(handle);
        try
        {
            if (value is Delegate callback)
            {
                BindDelegate(handle, callback);
            }
            return new RemoteCallArgument(1, _serializer.Serialize(handle),
                referenceRetained: true);
        }
        catch
        {
            RollbackPeerReference(handle);
            throw;
        }
    }

    private void ReservePeerReference(RemoteHandleId handle)
    {
        lock (_inboundRetainGate)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _connectionCleanupStarted) != 0 || _disposed, this);
            if (_localManager.Retain(handle) == 0)
                throw new InvalidOperationException($"Cannot export missing local handle {handle}.");
            _inboundRetains[handle] = _inboundRetains.GetValueOrDefault(handle) + 1;
        }
    }

    private void RollbackTransferredReferences(IEnumerable<RemoteCallArgument> arguments)
    {
        foreach (var argument in arguments)
        {
            if (!argument.IsRemoteHandle || !argument.ReferenceRetained || argument.Data.Length == 0)
                continue;
            RollbackPeerReference(_serializer.Deserialize<RemoteHandleId>(argument.Data));
        }
    }

    private void RollbackPeerReference(RemoteHandleId handle)
    {
        var release = false;
        lock (_inboundRetainGate)
        {
            if (_inboundRetains.TryGetValue(handle, out var count) && count > 0)
            {
                release = true;
                if (count == 1)
                    _inboundRetains.Remove(handle);
                else
                    _inboundRetains[handle] = count - 1;
            }
        }
        if (release && _localManager.Release(handle) == 0)
            _delegateStore.TryRemove(handle.Value, out _);
    }

    private object? MaterializeRemoteHandle(RemoteHandleResult result, Type returnType)
    {
        var local = _localManager.Resolve(result.Handle);
        if (local != null)
        {
            if (returnType == typeof(object) || returnType.IsInstanceOfType(local))
                return local;
            throw RemoteContract.ConcreteHandle(returnType, "RPC result");
        }

        if (typeof(Delegate).IsAssignableFrom(returnType))
            return CreateRemoteDelegateProxy(returnType, result.Handle, retain: !result.ReferenceRetained);
        if (returnType == typeof(RemoteObjectReference))
            return new RemoteObjectReference(this, result.Handle, result.ReferenceRetained);
        if (returnType == typeof(object) || returnType == typeof(DummyObject) ||
            returnType == typeof(IRemoteProxy))
            return new DummyObject(this, result.Handle, result.ReferenceRetained);
        if (returnType.IsInterface && returnType != typeof(void))
        {
            var createMethod = typeof(ProxyGenerator)
                .GetMethod(nameof(ProxyGenerator.CreateProxy), [typeof(RemoteHandleId), typeof(bool)])!
                .MakeGenericMethod(returnType);
            return createMethod.Invoke(_proxyGenerator,
                new object[] { result.Handle, !result.ReferenceRetained });
        }

        if (result.ReferenceRetained)
            _ = ReleaseRemoteAsync(result.Handle);
        throw RemoteContract.ConcreteHandle(returnType, "RPC result");
    }

    private static Type NormalizeWireType(Type type) => RemoteContract.Normalize(type);

    private static Type UnwrapReturnType(Type type)
    {
        if (type == typeof(Task) || type == typeof(ValueTask))
            return typeof(void);
        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(Task<>) || type.GetGenericTypeDefinition() == typeof(ValueTask<>)))
            return type.GetGenericArguments()[0];
        return type;
    }

    // Public API: Look up service by name
    public async ValueTask<RemoteHandleId?> LookupServiceAsync(string name)
    {
        var msgId = Interlocked.Increment(ref _nextMessageId);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[msgId] = new PendingCall(tcs, null, null, null);

        var packet = new ServiceLookupPacket(name);
        var payload = _serializer.Serialize(packet);
        try
        {
            await AwaitEventSendBarrierAsync().ConfigureAwait(false);
            await SendAsync(MessageType.ServiceLookup, msgId, payload, CancellationToken.None);
        }
        catch
        {
            _pendingCalls.TryRemove(msgId, out _);
            throw;
        }

        var result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return result as RemoteHandleId?;
    }

    // Event management
    public void BindEvent(RemoteHandleId handleId, string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        _ = BindEventAsync(handleId, eventName, handler, bindingFlags);
    }

    public async ValueTask BindEventAsync(RemoteHandleId handleId, string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        var callbackHandle = RemoteHandleId.New();
        _delegateStore[callbackHandle.Value] = handler;
        _eventCallbackHandles[(handleId.Value, eventName, handler)] = callbackHandle;

        var packet = new EventBindPacket(handleId.Value, eventName, callbackHandle.Value,
            (int)bindingFlags);
        var payload = _serializer.Serialize(packet);
        var msgId = Interlocked.Increment(ref _nextMessageId);
        var tcs = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[msgId] = new PendingCall(tcs, typeof(void), null, null);
        try
        {
            await QueueEventFrameAsync(MessageType.EventBind, payload, msgId)
                .ConfigureAwait(false);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch
        {
            _pendingCalls.TryRemove(msgId, out _);
            _eventCallbackHandles.TryRemove((handleId.Value, eventName, handler), out _);
            _delegateStore.TryRemove(callbackHandle.Value, out _);
            throw;
        }
    }

    public void UnbindEvent(RemoteHandleId handleId, string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        _ = UnbindEventAsync(handleId, eventName, handler, bindingFlags);
    }

    public async ValueTask UnbindEventAsync(RemoteHandleId handleId, string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        _eventCallbackHandles.TryRemove((handleId.Value, eventName, handler), out var callbackHandle);
        if (!callbackHandle.IsNone)
            _delegateStore.TryRemove(callbackHandle.Value, out _);
        var packet = new EventBindPacket(handleId.Value, eventName, callbackHandle.Value,
            (int)bindingFlags);
        var payload = _serializer.Serialize(packet);
        var msgId = Interlocked.Increment(ref _nextMessageId);
        var tcs = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[msgId] = new PendingCall(tcs, typeof(void), null, null);
        try
        {
            await QueueEventFrameAsync(MessageType.EventUnbind, payload, msgId)
                .ConfigureAwait(false);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch
        {
            _pendingCalls.TryRemove(msgId, out _);
            throw;
        }
    }

    private Task QueueEventFrameAsync(MessageType type, byte[] payload, uint msgId = 0)
    {
        lock (_eventSendGate)
        {
            var previous = _eventSendTail;
            var current = SendEventFrameAfterAsync(previous, type, msgId, payload);
            _eventSendTail = current;
            return current;
        }
    }

    private async Task SendEventFrameAfterAsync(
        Task previous, MessageType type, uint msgId, byte[] payload)
    {
        await previous.ConfigureAwait(false);
        await SendAsync(type, msgId, payload, CancellationToken.None).ConfigureAwait(false);
    }

    private Task GetEventSendBarrier()
    {
        lock (_eventSendGate)
            return _eventSendTail;
    }

    private async ValueTask AwaitEventSendBarrierAsync()
    {
        await GetEventSendBarrier().ConfigureAwait(false);
    }

    public void BindDelegate(RemoteHandleId handleId, Delegate handler)
    {
        _delegateStore[handleId.Value] = handler;
    }

    // Send raw message
    public async ValueTask SendAsync(MessageType type, uint msgId, byte[] payload, CancellationToken ct)
    {
        TraceProtocol("SEND-WAIT", type, msgId, payload.Length);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TraceProtocol("SEND", type, msgId, payload.Length);
            if (_connection is IFrameLeaseConnection frameConnection)
            {
                var frameLength = checked(MessageFramer.HeaderSize + payload.Length);
                if (frameLength > frameConnection.MaximumFrameLength)
                    throw new ArgumentOutOfRangeException(nameof(payload),
                        $"Frame length {frameLength} exceeds transport limit {frameConnection.MaximumFrameLength}.");
                await using var lease = await frameConnection
                    .AcquireFrameWriteLeaseAsync(frameLength, ct).ConfigureAwait(false);
                MessageFramer.WriteFrame(lease.Memory.Span, type, msgId, payload);
                await lease.CommitAsync().ConfigureAwait(false);
            }
            else
            {
                var framed = MessageFramer.Encode(type, msgId, payload);
                await _connection.Output.WriteAsync(framed, ct).ConfigureAwait(false);
                await _connection.FlushAsync(ct).ConfigureAwait(false);
            }
            TraceProtocol("SENT", type, msgId, payload.Length);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void TraceProtocol(string operation, MessageType type, uint msgId, int payloadLength)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("TASKFORKER_TRACE_PROTOCOL"),
                "1", StringComparison.Ordinal))
            return;
        Console.Error.WriteLine(
            $"[ObjectChannel:{_connection.ConnectionId}] {operation} {type} #{msgId} ({payloadLength} bytes)");
    }

    /// <summary>
    /// Requests an orderly peer disconnect and waits for protocol acknowledgement. A false
    /// result means the bounded wait elapsed; callers may still dispose the transport.
    /// </summary>
    public async ValueTask<bool> DisconnectAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(timeout);
        var timeoutToken = timeoutCancellation.Token;

        var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgement = Interlocked.CompareExchange(ref _disconnectAck, created, null) ?? created;
        try
        {
            await SendAsync(MessageType.Disconnect, 0, Array.Empty<byte>(), timeoutToken)
                .ConfigureAwait(false);
            return await acknowledgement.Task.WaitAsync(timeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public ValueTask<bool> DisconnectAsync(CancellationToken cancellationToken = default) =>
        DisconnectAsync(TimeSpan.FromSeconds(1), cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _readCts?.Cancel();
        if (_connection is not IFrameLeaseConnection)
        {
            _connection.Input.CancelPendingRead();
            _connection.Output.CancelPendingFlush();
        }
        if (_readTask != null)
        {
            try { await _readTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _readCts?.Dispose();
        CleanupConnectionState();

        // Cancel all pending calls
        foreach (var (_, entry) in _pendingCalls)
            entry.Tcs.TrySetCanceled();
        _pendingCalls.Clear();
        Interlocked.Exchange(ref _disconnectAck, null)?.TrySetCanceled();

        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class PendingCall
    {
        public PendingCall(TaskCompletionSource<object?> tcs, Type? returnType,
            Type[]? parameterTypes, object?[]? argumentValues)
        {
            Tcs = tcs;
            ReturnType = returnType;
            ParameterTypes = parameterTypes;
            ArgumentValues = argumentValues;
        }

        public TaskCompletionSource<object?> Tcs { get; }
        public Type? ReturnType { get; }
        public Type[]? ParameterTypes { get; }
        public object?[]? ArgumentValues { get; }
    }

    private readonly record struct RemoteHandleResult(
        RemoteHandleId Handle, bool ReferenceRetained);

    private readonly record struct InvocationOutcome(
        object? Result, ParameterInfo[] Parameters, object?[] Arguments);

    private sealed class RemoteDelegateProxyTarget
    {
        private readonly WeakReference<ObjectChannel> _channel;

        public RemoteDelegateProxyTarget(ObjectChannel channel)
        {
            _channel = new WeakReference<ObjectChannel>(channel);
        }

        public object? Invoke(RemoteHandleId handle, Type returnType, object?[] args)
        {
            if (!_channel.TryGetTarget(out var channel) || channel._disposed)
                throw new ObjectDisposedException(nameof(ObjectChannel));
            return channel.InvokeRemoteDelegateForReturn(handle, returnType, args);
        }
    }
}

public class RemoteException : Exception
{
    public RemoteException(string message) : base(message) { }
    public RemoteException(string message, Exception inner) : base(message, inner) { }
}
