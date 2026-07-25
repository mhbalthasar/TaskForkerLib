// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using System.Reflection;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;

namespace TaskForkerLib.Remoting;

public class ProxyGenerator
{
    private static readonly ConcurrentDictionary<Type, Type> _proxyTypeCache = new();

    private readonly RemoteObjectManager _objectManager;
    private readonly ObjectChannel _objectChannel;
    private readonly FastSerializer _serializer;
    private readonly TypeClassifier _classifier;

    public ProxyGenerator(
        RemoteObjectManager objectManager,
        ObjectChannel objectChannel,
        FastSerializer? serializer = null,
        TypeClassifier? classifier = null)
    {
        _objectManager = objectManager;
        _objectChannel = objectChannel;
        _serializer = serializer ?? new FastSerializer();
        _classifier = classifier ?? TypeClassifier.Default;
    }

    public T CreateProxy<T>(RemoteHandleId handle) where T : class
        => CreateProxy<T>(handle, retain: true);

    public T CreateProxy<T>(RemoteHandleId handle, bool retain) where T : class
    {
        if (!typeof(T).IsInterface)
            throw new ArgumentException("T must be an interface type", nameof(T));

        var proxy = DispatchProxy.Create<T, ProxyImpl>();
        var impl = (ProxyImpl)(object)proxy;
        impl.Initialize(this, _objectChannel, _serializer, _classifier, _objectManager,
            handle, typeof(T), retain);

        _objectManager.TrackRemoteProxy(handle, typeof(T));
        return proxy;
    }

    public void BindEvent(RemoteHandleId handleId, string eventName, Delegate handler)
    {
        _objectChannel.BindEvent(handleId, eventName, handler);
    }

    public void UnbindEvent(RemoteHandleId handleId, string eventName, Delegate handler)
    {
        _objectChannel.UnbindEvent(handleId, eventName, handler);
    }

    public object? RemoteFieldAccess(RemoteHandleId handleId, string fieldName, bool isGet, object? value, Type fieldType)
    {
        var methodName = isGet ? $"get_{fieldName}" : $"set_{fieldName}";
        var values = isGet ? Array.Empty<object?>() : new[] { value };
        var parameterTypes = isGet ? Array.Empty<Type>() : new[] { fieldType };
        var args = _objectChannel.SerializeArguments(parameterTypes, values);

        var result = _objectChannel.InvokeRemoteMethodAsync(handleId, methodName, args,
                isGet ? fieldType : typeof(void), parameterTypes, values)
            .GetAwaiter().GetResult();
        return result;
    }

    public async ValueTask<object?> InvokeRemoteMethodAsync(
        RemoteHandleId handleId, string methodName, RemoteCallArgument[] args, Type returnType,
        Type[]? parameterTypes = null, object?[]? argumentValues = null,
        Type[]? genericTypeArguments = null)
    {
        return await _objectChannel.InvokeRemoteMethodAsync(
            handleId, methodName, args, returnType, parameterTypes, argumentValues,
            genericTypeArguments: genericTypeArguments)
            .ConfigureAwait(false);
    }

    public bool IsProxyType(Type type) => typeof(IRemoteProxy).IsAssignableFrom(type);
    public static void ClearCache() => _proxyTypeCache.Clear();
}

public class ProxyImpl : DispatchProxy, IRemoteProxy
{
    private ProxyGenerator? _generator;
    private ObjectChannel? _channel;
    private FastSerializer? _serializer;
    private TypeClassifier? _classifier;
    private IRemoteObjectManager? _objectManager;
    private RemoteHandleId _handleId;
    private Type? _interfaceType;
    private RemoteHandleLease? _lease;
    private readonly ConcurrentDictionary<(string Event, Delegate Handler), byte> _boundEvents = new();
    private int _disposeStarted;

    internal void Initialize(ProxyGenerator generator, ObjectChannel channel,
        FastSerializer serializer, TypeClassifier classifier,
        IRemoteObjectManager objectManager, RemoteHandleId handleId, Type interfaceType)
        => Initialize(generator, channel, serializer, classifier, objectManager, handleId,
            interfaceType, retain: true);

    internal void Initialize(ProxyGenerator generator, ObjectChannel channel,
        FastSerializer serializer, TypeClassifier classifier,
        IRemoteObjectManager objectManager, RemoteHandleId handleId, Type interfaceType,
        bool retain)
    {
        _generator = generator;
        _channel = channel;
        _serializer = serializer;
        _classifier = classifier;
        _objectManager = objectManager;
        _handleId = handleId;
        _lease = new RemoteHandleLease(channel, handleId, referenceAlreadyRetained: !retain);
        _interfaceType = interfaceType;
    }

    public RemoteHandleId HandleId => _handleId;
    public Type InterfaceType => _interfaceType!;
    public bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        await UnbindTrackedEventsAsync().ConfigureAwait(false);
        if (_lease != null)
            await _lease.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod == null) return null;

        if (targetMethod.DeclaringType == typeof(IRemoteProxy))
            return InvokeLocal(targetMethod);

        if (targetMethod.Name == nameof(IDisposable.Dispose) && targetMethod.GetParameters().Length == 0)
        {
            Dispose();
            return null;
        }
        if (targetMethod.Name == nameof(IAsyncDisposable.DisposeAsync))
            return DisposeAsync();

        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var localTarget = _objectManager?.Resolve(_handleId);
        if (localTarget != null)
            return targetMethod.Invoke(localTarget, args);

        if (targetMethod.Name.StartsWith("add_") || targetMethod.Name.StartsWith("remove_"))
            return HandleEvent(targetMethod, args);

        if (targetMethod.IsSpecialName && (targetMethod.Name.StartsWith("get_") || targetMethod.Name.StartsWith("set_")))
            return HandleProperty(targetMethod, args);

        if (targetMethod.ReturnType == typeof(Task))
            return InvokeRemoteAsync(targetMethod, args).AsTask();
        if (targetMethod.ReturnType == typeof(ValueTask))
            return new ValueTask(InvokeRemoteAsync(targetMethod, args).AsTask());
        if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(ProxyImpl).GetMethod(nameof(InvokeTaskAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(this, [targetMethod, args]);
        if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            return typeof(ProxyImpl).GetMethod(nameof(InvokeValueTaskAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(this, [targetMethod, args]);
        return InvokeRemoteAsync(targetMethod, args).AsTask().GetAwaiter().GetResult();
    }

    private object? InvokeLocal(MethodInfo method)
    {
        if (method.Name == nameof(HandleId)) return _handleId;
        if (method.Name == nameof(InterfaceType)) return _interfaceType;
        if (method.Name == nameof(IsDisposed)) return IsDisposed;
        return null;
    }

    private object? HandleEvent(MethodInfo method, object?[]? args)
    {
        var isAdd = method.Name.StartsWith("add_");
        var eventName = isAdd
            ? method.Name["add_".Length..]
            : method.Name["remove_".Length..];
        if (args?[0] is Delegate handler)
        {
            if (isAdd)
            {
                _generator!.BindEvent(_handleId, eventName, handler);
                _boundEvents[(eventName, handler)] = 0;
            }
            else
            {
                _generator!.UnbindEvent(_handleId, eventName, handler);
                _boundEvents.TryRemove((eventName, handler), out _);
            }
        }
        return null;
    }

    private object? HandleProperty(MethodInfo method, object?[]? args)
    {
        var isGet = method.Name.StartsWith("get_");
        var propName = method.Name.Substring(4);
        var propertyType = isGet ? method.ReturnType : method.GetParameters()[0].ParameterType;
        return _generator!.RemoteFieldAccess(_handleId, propName, isGet, isGet ? null : args![0], propertyType);
    }

    private async ValueTask<object?> InvokeRemoteAsync(MethodInfo method, object?[]? args)
    {
        if (_generator == null || _channel == null || _serializer == null || _classifier == null)
            return null;

        var methodParams = method.GetParameters();
        var parameterTypes = methodParams.Select(p => p.ParameterType).ToArray();
        foreach (var parameter in methodParams)
            RemoteContract.ValidateWireType(parameter.ParameterType,
                $"Parameter '{parameter.Name}' on {method.DeclaringType?.FullName}.{method.Name}");
        RemoteContract.ValidateWireType(method.ReturnType,
            $"Return type of {method.DeclaringType?.FullName}.{method.Name}");
        var serializedArgs = _channel.SerializeArguments(parameterTypes, args);

        var result = await _generator.InvokeRemoteMethodAsync(
            _handleId, method.Name, serializedArgs, method.ReturnType, parameterTypes, args,
            method.IsGenericMethod ? method.GetGenericArguments() : null)
            .ConfigureAwait(false);

        if (result == null)
            return method.ReturnType == typeof(void)
                ? null
                : method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;

        if (result is RemoteHandleId resultHandle && !resultHandle.IsNone)
        {
            if (method.ReturnType.IsInterface && method.ReturnType != typeof(void))
            {
                var createMethod = typeof(ProxyGenerator)
                    .GetMethod(nameof(ProxyGenerator.CreateProxy))!
                    .MakeGenericMethod(method.ReturnType);
                return createMethod.Invoke(_generator, new object[] { resultHandle });
            }
        }

        return result;
    }

    private async ValueTask UnbindTrackedEventsAsync()
    {
        if (_channel == null)
            return;
        foreach (var entry in _boundEvents.Keys)
        {
            if (!_boundEvents.TryRemove(entry, out _))
                continue;
            try
            {
                await _channel.UnbindEventAsync(_handleId, entry.Event, entry.Handler)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Handle release still has to run after a broken connection.
            }
        }
    }

    private async Task<T?> InvokeTaskAsync<T>(MethodInfo method, object?[]? args) =>
        (T?)await InvokeRemoteAsync(method, args);

    private async ValueTask<T?> InvokeValueTaskAsync<T>(MethodInfo method, object?[]? args) =>
        (T?)await InvokeRemoteAsync(method, args);
}
