// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.IO.Pipelines;

namespace TaskForkerLib.Abstractions;

public interface IConnection : IAsyncDisposable
{
    string ConnectionId { get; }
    PipeReader Input { get; }
    PipeWriter Output { get; }
    bool IsConnected { get; }
    event EventHandler<string>? Disconnected;
    ValueTask FlushAsync(CancellationToken ct = default);
}

/// <summary>
/// Optional capability for transports whose listener can be created before a
/// peer is physically present, such as a file-backed shared-memory endpoint.
/// </summary>
public interface IPeerPresenceConnection
{
    bool IsPeerPresent { get; }
    ValueTask WaitForPeerAsync(CancellationToken cancellationToken = default);
}
