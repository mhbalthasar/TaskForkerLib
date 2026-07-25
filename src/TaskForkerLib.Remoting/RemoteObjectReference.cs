// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Remoting;

/// <summary>
/// Explicit untyped contract for a remotely owned object. CLR concrete classes cannot be
/// transparently proxied; callers can request this type (or <see cref="DummyObject"/>) and
/// then use reflection or project the handle to an interface.
/// </summary>
public sealed class RemoteObjectReference : IRemoteProxy
{
    private readonly DummyObject _dummy;

    internal RemoteObjectReference(ObjectChannel channel, RemoteHandleId handleId,
        bool referenceAlreadyRetained)
    {
        _dummy = new DummyObject(channel, handleId, referenceAlreadyRetained);
    }

    public RemoteHandleId HandleId => _dummy.HandleId;
    public Type InterfaceType => typeof(object);
    public bool IsDisposed => _dummy.IsDisposed;
    public DummyObject Dummy => _dummy;

    public T As<T>() where T : class => _dummy.As<T>();

    public void Dispose() => _dummy.Dispose();

    public ValueTask DisposeAsync() => _dummy.DisposeAsync();
}
