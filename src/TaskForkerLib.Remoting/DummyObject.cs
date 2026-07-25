// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using System.Dynamic;
using System.Reflection;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Remoting;

public sealed class DummyObject : DynamicObject, IRemoteProxy, IDisposable
{
    private readonly ObjectChannel _channel;
    private readonly RemoteHandleLease _lease;
    private readonly ConcurrentDictionary<(string Event, Delegate Handler, BindingFlags Flags), byte> _boundEvents = new();
    private int _disposeStarted;

    public RemoteHandleId HandleId { get; }
    public Type InterfaceType => typeof(object);
    public bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0 || _lease.IsReleased;

    public DummyObject(ObjectChannel channel, RemoteHandleId handleId)
        : this(channel, handleId, referenceAlreadyRetained: false)
    {
    }

    internal DummyObject(ObjectChannel channel, RemoteHandleId handleId,
        bool referenceAlreadyRetained)
    {
        _channel = channel;
        HandleId = handleId;
        _lease = new RemoteHandleLease(channel, handleId, referenceAlreadyRetained);
    }

    public DummyObject Keep()
    {
        _lease.ThrowIfReleased();
        return new(_channel, HandleId);
    }

    public async ValueTask<DummyObject> KeepAsync()
    {
        var kept = Keep();
        await kept._lease.ReadyAsync().ConfigureAwait(false);
        return kept;
    }

    public T As<T>() where T : class
    {
        _lease.ThrowIfReleased();
        return _channel.ProxyGenerator.CreateProxy<T>(HandleId);
    }

    public ValueTask<object?> InvokeAsync(string methodName, Type returnType, params object?[] args)
    {
        _lease.ThrowIfReleased();
        return RemoteInvoker.InvokeAsync(_channel, HandleId, methodName, returnType, args);
    }

    public ValueTask<object?> InvokeAsync(string methodName, Type returnType,
        Type[] parameterTypes, Type[]? genericTypeArguments, params object?[] args)
    {
        _lease.ThrowIfReleased();
        return RemoteInvoker.InvokeAsync(_channel, HandleId, methodName, returnType,
            parameterTypes, genericTypeArguments, args);
    }

    public object? Invoke(string methodName, Type returnType, params object?[] args) =>
        InvokeAsync(methodName, returnType, args).AsTask().GetAwaiter().GetResult();

    public object? Invoke(string methodName, Type returnType, Type[] parameterTypes,
        Type[]? genericTypeArguments, params object?[] args) =>
        InvokeAsync(methodName, returnType, parameterTypes, genericTypeArguments, args)
            .AsTask().GetAwaiter().GetResult();

    public ValueTask<string> GetRemoteTypeNameAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetTypeNameAsync(_channel, HandleId);
    }

    public ValueTask<string[]> GetRemoteTypesAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetTypesAsync(_channel, HandleId);
    }

    public ValueTask<RemoteTypeDescriptor> GetRemoteTypeInfoAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetTypeInfoAsync(_channel, HandleId);
    }

    public ValueTask<RemoteAssemblyDescriptor> GetRemoteAssemblyInfoAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetAssemblyInfoAsync(_channel, HandleId);
    }

    public ValueTask<RemoteModuleDescriptor> GetRemoteModuleInfoAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetModuleInfoAsync(_channel, HandleId);
    }

    public ValueTask<RemoteInterfaceMapDescriptor[]> GetRemoteInterfaceMapsAsync()
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetInterfaceMapsAsync(_channel, HandleId);
    }

    public ValueTask<RemoteMemberDescriptor[]> GetRemoteMembersAsync(
        BindingFlags bindingFlags = RemoteInvoker.DefaultMemberFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetMembersAsync(_channel, HandleId, bindingFlags);
    }

    public ValueTask<RemoteAttributeDescriptor[]> GetRemoteCustomAttributesAsync(bool inherit = true)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetCustomAttributesAsync(_channel, HandleId, inherit);
    }

    public ValueTask<RemoteAttributeDescriptor[]> GetRemoteCustomAttributesAsync(
        Type attributeType, bool inherit = true)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetCustomAttributesAsync(_channel, HandleId, attributeType, inherit);
    }

    public ValueTask<RemoteAttributeDescriptor[]> GetRemoteMemberCustomAttributesAsync(
        RemoteMemberDescriptor member, bool inherit = true)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetMemberCustomAttributesAsync(_channel, HandleId, member, inherit);
    }

    public ValueTask<RemoteAttributeDescriptor[]> GetRemoteMemberCustomAttributesAsync(
        RemoteMemberDescriptor member, Type attributeType, bool inherit = true)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetMemberCustomAttributesAsync(
            _channel, HandleId, member, attributeType, inherit);
    }

    public async ValueTask<bool> IsAsync<T>() =>
        (await GetRemoteTypesAsync()).Contains(typeof(T).AssemblyQualifiedName, StringComparer.Ordinal);

    public async ValueTask<bool> IsAsync(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var name = type.AssemblyQualifiedName ?? type.FullName ?? type.Name;
        return (await GetRemoteTypesAsync()).Contains(name, StringComparer.Ordinal);
    }

    public ValueTask<object?> GetFieldAsync(string name, Type fieldType,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetFieldAsync(_channel, HandleId, name, fieldType, bindingFlags);
    }

    public ValueTask<object?> SetFieldAsync(string name, Type fieldType, object? value,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.SetFieldAsync(_channel, HandleId, name, fieldType, value, bindingFlags);
    }

    public ValueTask<object?> GetPropertyAsync(string name, Type propertyType,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetPropertyAsync(_channel, HandleId, name, propertyType, bindingFlags);
    }

    public ValueTask<object?> SetPropertyAsync(string name, Type propertyType, object? value,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.SetPropertyAsync(_channel, HandleId, name, propertyType, value, bindingFlags);
    }

    public ValueTask<object?> GetIndexedPropertyAsync(string name, Type propertyType,
        Type[] indexParameterTypes, object?[] indexArguments,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.GetIndexedPropertyAsync(_channel, HandleId, name, propertyType,
            indexParameterTypes, indexArguments, bindingFlags);
    }

    public ValueTask<object?> SetIndexedPropertyAsync(string name, Type propertyType, object? value,
        Type[] indexParameterTypes, object?[] indexArguments,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        return RemoteInvoker.SetIndexedPropertyAsync(_channel, HandleId, name, propertyType, value,
            indexParameterTypes, indexArguments, bindingFlags);
    }

    public ValueTask<RemoteDelegate<TDelegate>> CreateDelegateAsync<TDelegate>(
        string methodName, Type[] parameterTypes, Type[]? genericTypeArguments = null)
        where TDelegate : Delegate
    {
        ThrowIfDisposed();
        return RemoteInvoker.CreateDelegateAsync<TDelegate>(_channel, HandleId, methodName,
            parameterTypes, genericTypeArguments);
    }

    public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
    {
        result = Invoke(binder.Name, typeof(object), args ?? []);
        return true;
    }

    public override bool TryGetMember(GetMemberBinder binder, out object? result)
    {
        ThrowIfDisposed();
        try
        {
            result = RemoteInvoker.GetPropertyAsync(_channel, HandleId, binder.Name, typeof(object))
                .AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is MissingMemberException or RemoteException)
        {
            result = RemoteInvoker.GetFieldAsync(_channel, HandleId, binder.Name, typeof(object))
                .AsTask().GetAwaiter().GetResult();
        }
        return true;
    }

    public override bool TrySetMember(SetMemberBinder binder, object? value)
    {
        ThrowIfDisposed();
        try
        {
            RemoteInvoker.SetPropertyAsync(_channel, HandleId, binder.Name, value)
                .AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is MissingMemberException or RemoteException)
        {
            RemoteInvoker.SetFieldAsync(_channel, HandleId, binder.Name, value)
                .AsTask().GetAwaiter().GetResult();
        }
        return true;
    }

    public async ValueTask AddEventHandlerAsync(string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        await RemoteInvoker.AddEventHandlerAsync(_channel, HandleId, eventName, handler, bindingFlags)
            .ConfigureAwait(false);
        _boundEvents[(eventName, handler, bindingFlags)] = 0;
    }

    public async ValueTask RemoveEventHandlerAsync(string eventName, Delegate handler,
        BindingFlags bindingFlags = RemoteInvoker.DefaultInstanceFlags)
    {
        ThrowIfDisposed();
        await RemoteInvoker.RemoveEventHandlerAsync(_channel, HandleId, eventName, handler, bindingFlags)
            .ConfigureAwait(false);
        _boundEvents.TryRemove((eventName, handler, bindingFlags), out _);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        foreach (var entry in _boundEvents.Keys)
        {
            if (!_boundEvents.TryRemove(entry, out _))
                continue;
            try
            {
                await RemoteInvoker.RemoveEventHandlerAsync(
                    _channel, HandleId, entry.Event, entry.Handler, entry.Flags).ConfigureAwait(false);
            }
            catch
            {
                // Releasing the handle remains mandatory when the transport is already lost.
            }
        }
        await _lease.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);
}
