// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public class PipeConnection : IConnection
{
    private readonly IDisposable? _disposable1;
    private readonly IDisposable? _disposable2;
    private readonly Stream? _stream;
    private bool _disposed;

    public string ConnectionId { get; }
    public PipeReader Input { get; }
    public PipeWriter Output { get; }
    public bool IsConnected => !_disposed;
    public event EventHandler<string>? Disconnected;

    public PipeConnection(string connectionId, PipeReader input, PipeWriter output,
        params IDisposable[] disposables)
    {
        ConnectionId = connectionId;
        Input = input;
        Output = output;
        _disposable1 = disposables.Length > 0 ? disposables[0] : null;
        _disposable2 = disposables.Length > 1 ? disposables[1] : null;
        _stream = disposables.OfType<Stream>().FirstOrDefault();
    }

    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        await Output.FlushAsync(ct);
        if (_stream != null)
            await _stream.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Output.CompleteAsync();
        await Input.CompleteAsync();
        _disposable1?.Dispose();
        _disposable2?.Dispose();
        Disconnected?.Invoke(this, "Connection disposed");
    }
}
