// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public interface ITransport : IAsyncDisposable
{
    string Name { get; }
    TransportType TransportType { get; }
    bool IsSupported { get; }
    ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default);
    ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default);
}
