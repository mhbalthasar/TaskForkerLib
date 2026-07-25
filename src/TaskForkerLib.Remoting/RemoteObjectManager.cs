// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;

namespace TaskForkerLib.Remoting;

public enum RemoteObjectDisposalPolicy
{
    Never,
    DisposeOnFinalRelease,
}

/// <summary>
/// Owns local objects exported through remote handles. Transient objects are removed when
/// their final lease is released. Named services remain registered until explicitly removed.
/// </summary>
public class RemoteObjectManager : IRemoteObjectManager
{
    private readonly ConcurrentDictionary<RemoteHandleId, object> _localObjects = new();
    private readonly ConcurrentDictionary<object, RemoteHandleId> _handleByObject =
        new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<RemoteHandleId, Type> _remoteProxyTypes = new();
    private readonly ConcurrentDictionary<string, RemoteHandleId> _serviceNameToHandle = new();
    private readonly ConcurrentDictionary<RemoteHandleId, string> _handleToServiceName = new();
    private readonly ConcurrentDictionary<RemoteHandleId, int> _referenceCounts = new();
    private readonly object _registrationGate = new();

    public RemoteObjectManager(
        FastSerializer? serializer = null,
        RemoteObjectDisposalPolicy disposalPolicy = RemoteObjectDisposalPolicy.DisposeOnFinalRelease)
    {
        _ = serializer;
        DisposalPolicy = disposalPolicy;
    }

    public RemoteObjectDisposalPolicy DisposalPolicy { get; }

    public RemoteHandleId Register(object instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_registrationGate)
        {
            if (_handleByObject.TryGetValue(instance, out var existing))
                return existing;

            var handle = RemoteHandleId.New();
            _localObjects[handle] = instance;
            _handleByObject[instance] = handle;
            _referenceCounts[handle] = 0;
            return handle;
        }
    }

    public RemoteHandleId Register(string name, object instance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var handle = Register(instance);
        object? replaced = null;
        lock (_registrationGate)
        {
            if (_handleToServiceName.TryGetValue(handle, out var existingName) &&
                !string.Equals(existingName, name, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Handle {handle} is already registered as service '{existingName}'. " +
                    "One object cannot be registered under multiple service names.");

            if (_serviceNameToHandle.TryGetValue(name, out var previous) && previous != handle)
            {
                _handleToServiceName.TryRemove(previous, out _);
                if (_referenceCounts.GetValueOrDefault(previous) == 0)
                    replaced = RemoveRegistrationLocked(previous);
            }
            _serviceNameToHandle[name] = handle;
            _handleToServiceName[handle] = name;
        }
        if (replaced != null)
            QueueDisposal(replaced);
        return handle;
    }

    public bool TryGetHandle(object instance, out RemoteHandleId handle) =>
        _handleByObject.TryGetValue(instance, out handle);

    public object? Resolve(RemoteHandleId handle) =>
        _localObjects.TryGetValue(handle, out var value) ? value : null;

    public T Resolve<T>(RemoteHandleId handle) where T : class
    {
        if (Resolve(handle) is T typed)
            return typed;
        throw new InvalidOperationException(
            $"Handle 0x{handle.Value:X16} not found or type mismatch. Expected {typeof(T).Name}.");
    }

    public bool Unregister(RemoteHandleId handle)
    {
        object? removed;
        lock (_registrationGate)
            removed = RemoveRegistrationLocked(handle);
        if (removed == null)
            return false;
        QueueDisposal(removed);
        return true;
    }

    public async ValueTask<bool> UnregisterAsync(RemoteHandleId handle)
    {
        object? removed;
        lock (_registrationGate)
            removed = RemoveRegistrationLocked(handle);
        if (removed == null)
            return false;
        await DisposeObjectAsync(removed).ConfigureAwait(false);
        return true;
    }

    public bool Unregister(object instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        RemoteHandleId handle;
        lock (_registrationGate)
        {
            if (!_handleByObject.TryGetValue(instance, out handle))
                return false;
        }
        return Unregister(handle);
    }

    public RemoteHandleId RegisterService<T>(string name, T instance) where T : class =>
        Register(name, instance);

    public T? GetService<T>(string name) where T : class
    {
        if (_serviceNameToHandle.TryGetValue(name, out var handle) && Resolve(handle) is T typed)
            return typed;
        return null;
    }

    public bool TryGetServiceHandle(string name, out RemoteHandleId handle) =>
        _serviceNameToHandle.TryGetValue(name, out handle);

    public void TrackRemoteProxy(RemoteHandleId handle, Type interfaceType) =>
        _remoteProxyTypes[handle] = interfaceType;

    public Type? GetRemoteProxyType(RemoteHandleId handle) =>
        _remoteProxyTypes.TryGetValue(handle, out var type) ? type : null;

    public bool IsLocalObject(RemoteHandleId handle) => _localObjects.ContainsKey(handle);

    public int Retain(RemoteHandleId handle)
    {
        lock (_registrationGate)
        {
            if (!_localObjects.ContainsKey(handle))
                return 0;
            var next = checked(_referenceCounts.GetValueOrDefault(handle) + 1);
            _referenceCounts[handle] = next;
            return next;
        }
    }

    public int Release(RemoteHandleId handle)
    {
        var (count, removed) = ReleaseCore(handle);
        if (removed != null)
            QueueDisposal(removed);
        return count;
    }

    public async ValueTask<int> ReleaseAsync(RemoteHandleId handle)
    {
        var (count, removed) = ReleaseCore(handle);
        if (removed != null)
            await DisposeObjectAsync(removed).ConfigureAwait(false);
        return count;
    }

    public int GetReferenceCount(RemoteHandleId handle)
    {
        lock (_registrationGate)
            return _referenceCounts.GetValueOrDefault(handle);
    }

    public void Clear()
    {
        object[] removed;
        lock (_registrationGate)
        {
            removed = _localObjects.Values.Distinct(ReferenceEqualityComparer.Instance).ToArray();
            _localObjects.Clear();
            _handleByObject.Clear();
            _remoteProxyTypes.Clear();
            _serviceNameToHandle.Clear();
            _handleToServiceName.Clear();
            _referenceCounts.Clear();
        }
        foreach (var instance in removed)
            QueueDisposal(instance);
    }

    public IReadOnlyCollection<RemoteHandleId> AllLocalHandles => _localObjects.Keys.ToArray();

    public IReadOnlyDictionary<string, RemoteHandleId> RegisteredServices =>
        new Dictionary<string, RemoteHandleId>(_serviceNameToHandle);

    private (int Count, object? Removed) ReleaseCore(RemoteHandleId handle)
    {
        lock (_registrationGate)
        {
            if (!_localObjects.ContainsKey(handle))
                return (0, null);

            var current = _referenceCounts.GetValueOrDefault(handle);
            if (current > 0)
                current--;

            if (_handleToServiceName.ContainsKey(handle))
            {
                _referenceCounts[handle] = current;
                return (current, null);
            }

            if (current > 0)
            {
                _referenceCounts[handle] = current;
                return (current, null);
            }

            return (0, RemoveRegistrationLocked(handle));
        }
    }

    private object? RemoveRegistrationLocked(RemoteHandleId handle)
    {
        if (!_localObjects.TryRemove(handle, out var instance))
            return null;
        if (_handleByObject.TryGetValue(instance, out var mapped) && mapped == handle)
            _handleByObject.TryRemove(instance, out _);
        _referenceCounts.TryRemove(handle, out _);
        _remoteProxyTypes.TryRemove(handle, out _);
        if (_handleToServiceName.TryRemove(handle, out var name))
        {
            if (_serviceNameToHandle.TryGetValue(name, out var serviceHandle) && serviceHandle == handle)
                _serviceNameToHandle.TryRemove(name, out _);
        }
        return instance;
    }

    private void QueueDisposal(object instance)
    {
        if (DisposalPolicy == RemoteObjectDisposalPolicy.Never)
            return;
        if (instance is IAsyncDisposable and not IDisposable)
            _ = Task.Run(async () => await DisposeObjectAsync(instance).ConfigureAwait(false));
        else
            DisposeObjectAsync(instance).AsTask().GetAwaiter().GetResult();
    }

    private async ValueTask DisposeObjectAsync(object instance)
    {
        if (DisposalPolicy == RemoteObjectDisposalPolicy.Never)
            return;
        if (instance is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else if (instance is IDisposable disposable)
            disposable.Dispose();
    }
}
