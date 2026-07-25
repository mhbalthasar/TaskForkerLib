// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public enum PeerLostReason
{
    ConnectionClosed,
    HeartbeatTimeout,
    GracefulDisconnect,
    TransportError,
}

public sealed record ClientRestartEvent(
    string ClientId,
    int Attempt,
    TimeSpan Delay,
    bool WillRetry = false,
    string? Error = null);

public interface IGuardian : IAsyncDisposable
{
    bool IsRunning { get; }
    TimeSpan HeartbeatInterval { get; set; }
    TimeSpan DeadThreshold { get; set; }
    event EventHandler<PeerLostReason>? PeerLost;
    ValueTask StartAsync(CancellationToken ct = default);
    ValueTask StopAsync();
}

public interface IServerGuardian : IGuardian
{
    string Endpoint { get; }
    IReadOnlyCollection<string> ConnectedClients { get; }
    event EventHandler<string>? ClientConnected;
    event EventHandler<(string ClientId, PeerLostReason Reason)>? ClientDisconnected;
    event EventHandler<(string Name, RemoteHandleId Handle)>? ServiceRegistered;
    bool RestartClientOnLoss { get; set; }
    event EventHandler<ClientRestartEvent>? ClientRestarting;
    event EventHandler<ClientRestartEvent>? ClientRestarted;
    event EventHandler<ClientRestartEvent>? ClientRestartFailed;
}

public interface IClientGuardian : IGuardian
{
    string ServerEndpoint { get; }
    bool AutoTerminateOnLost { get; set; }
    event EventHandler? Connected;
    ValueTask ConnectAsync(string endpoint, CancellationToken ct = default);
}
