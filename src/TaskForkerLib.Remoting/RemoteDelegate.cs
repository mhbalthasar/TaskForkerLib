// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Remoting;

/// <summary>
/// Owns the remote handle behind a strongly typed delegate proxy. Dispose the lease after
/// unregistering the delegate from every consumer on the remote side.
/// </summary>
public sealed class RemoteDelegate<TDelegate> : IAsyncDisposable, IDisposable
    where TDelegate : Delegate
{
    private readonly DummyObject _owner;

    internal RemoteDelegate(DummyObject owner, TDelegate value)
    {
        _owner = owner;
        Value = value;
    }

    public TDelegate Value { get; }
    public TDelegate Delegate => Value;
    public bool IsDisposed => _owner.IsDisposed;

    public void Dispose() => _owner.Dispose();

    public ValueTask DisposeAsync() => _owner.DisposeAsync();
}
