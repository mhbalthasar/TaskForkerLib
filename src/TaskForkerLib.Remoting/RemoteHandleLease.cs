// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Remoting;

/// <summary>
/// Owns one remote reference-count entry for a handle. Explicit disposal is deterministic;
/// the finalizer only provides an eventually-consistent best-effort fallback.
/// </summary>
public sealed class RemoteHandleLease : IAsyncDisposable, IDisposable
{
    private readonly ObjectChannel _channel;
    private readonly bool _isRemote;
    private readonly bool _ownsReference;
    private readonly Task _retainTask;
    private int _releaseStarted;

    public RemoteHandleLease(ObjectChannel channel, RemoteHandleId handleId,
        bool referenceAlreadyRetained = false)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (handleId.IsNone || handleId.IsRegistry)
            throw new ArgumentOutOfRangeException(nameof(handleId), "A lease requires an object handle.");

        _channel = channel;
        HandleId = handleId;
        _isRemote = !channel.LocalManager.IsLocalObject(handleId);
        _ownsReference = true;
        if (_isRemote)
            _retainTask = referenceAlreadyRetained
                ? Task.CompletedTask
                : channel.RetainRemoteAsync(handleId).AsTask();
        else
        {
            channel.LocalManager.Retain(handleId);
            _retainTask = Task.CompletedTask;
        }
    }

    ~RemoteHandleLease()
    {
        if (_ownsReference && Interlocked.Exchange(ref _releaseStarted, 1) == 0)
        {
            if (_isRemote)
                _channel.QueueFinalizedRelease(HandleId, _retainTask);
            else
                _channel.LocalManager.Release(HandleId);
        }
    }

    public RemoteHandleId HandleId { get; }
    public bool IsRemote => _isRemote;
    public bool IsReleased => Volatile.Read(ref _releaseStarted) != 0;
    public ValueTask ReadyAsync() => new(_retainTask);

    public RemoteHandleLease Keep()
    {
        ThrowIfReleased();
        return new RemoteHandleLease(_channel, HandleId);
    }

    public async ValueTask<RemoteHandleLease> KeepAsync()
    {
        var lease = Keep();
        await lease.ReadyAsync().ConfigureAwait(false);
        return lease;
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _releaseStarted, 1) != 0)
            return;
        GC.SuppressFinalize(this);
        try
        {
            await _retainTask.ConfigureAwait(false);
            if (_isRemote)
                await _channel.ReleaseRemoteAsync(HandleId).ConfigureAwait(false);
            else
                await _channel.LocalManager.ReleaseAsync(HandleId).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The channel already owns cleanup after shutdown.
        }
    }

    internal void ThrowIfReleased()
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
    }
}
