// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;

namespace TaskForkerLib.Guardian;

public abstract class GuardianBase : IGuardian
{
    protected readonly IConnection _connection;
    protected readonly FastSerializer _serializer;
    protected CancellationTokenSource? _cts;
    protected TimeSpan _heartbeatInterval = TimeSpan.FromSeconds(1);
    protected TimeSpan _deadThreshold = TimeSpan.FromSeconds(3);

    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public TimeSpan HeartbeatInterval { get => _heartbeatInterval; set => _heartbeatInterval = value; }
    public TimeSpan DeadThreshold { get => _deadThreshold; set => _deadThreshold = value; }
    public event EventHandler<PeerLostReason>? PeerLost;

    protected GuardianBase(IConnection connection, FastSerializer? serializer = null)
    {
        _connection = connection;
        _serializer = serializer ?? new FastSerializer();
    }

    public virtual async ValueTask StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = HeartbeatSenderAsync(_cts.Token);
        _ = HeartbeatReceiverAsync(_cts.Token);
        await Task.CompletedTask;
    }

    public virtual async ValueTask StopAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        await Task.CompletedTask;
    }

    protected abstract Task HeartbeatSenderAsync(CancellationToken ct);
    protected abstract Task HeartbeatReceiverAsync(CancellationToken ct);

    protected void OnPeerLost(PeerLostReason reason)
    {
        PeerLost?.Invoke(this, reason);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _connection.DisposeAsync();
    }
}

public interface IGuardianConfigurable
{
    TimeSpan HeartbeatInterval { get; set; }
    TimeSpan DeadThreshold { get; set; }
}
