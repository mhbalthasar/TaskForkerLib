// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public class UnixDomainSocketTransportFactory : ITransportFactory
{
    public TransportType TransportType => TransportType.UnixDomainSocket;
    public int Priority => 100;
    public bool IsSupportedOnCurrentPlatform => PlatformSupport.IsUnix;
    public TransportCapabilities Capabilities =>
        TransportCapabilities.Bidirectional | TransportCapabilities.Reliable |
        TransportCapabilities.Ordered | TransportCapabilities.LocalMachine |
        TransportCapabilities.MultiClient | TransportCapabilities.InterProcessCommunication;

    public ITransport Create() => new UnixDomainSocketTransport();
}

public class UnixDomainSocketTransport : ITransport
{
    private readonly object _listenerGate = new();
    private Socket? _listener;
    private string? _socketPath;
    public string Name => "UnixDomainSocket";
    public TransportType TransportType => TransportType.UnixDomainSocket;
    public bool IsSupported => PlatformSupport.IsUnix;

    public async ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default)
    {
        var path = ParseSocketPath(endpoint);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var ep = new UnixDomainSocketEndPoint(path);
        await socket.ConnectAsync(ep, ct);
        var stream = new NetworkStream(socket, ownsSocket: true);
        return new PipeConnection(
            $"{path}:client:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            socket, stream);
    }

    public async ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default)
    {
        var path = ParseSocketPath(endpoint);
        Socket socket;
        lock (_listenerGate)
        {
            if (_listener == null)
            {
                if (File.Exists(path))
                    File.Delete(path);
                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(path));
                _listener.Listen(128);
                _socketPath = path;
            }
            else if (!string.Equals(_socketPath, path, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A transport instance can listen on only one endpoint.");
            }
            socket = _listener;
        }
        var clientSocket = await socket.AcceptAsync(ct);
        var stream = new NetworkStream(clientSocket, ownsSocket: true);
        return new PipeConnection(
            $"{path}:server:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            clientSocket, stream);
    }

    private static string ParseSocketPath(string endpoint)
    {
        var uri = new Uri(endpoint);
        if (uri.Scheme.Equals("unix", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(uri.LocalPath))
            return uri.LocalPath;
        return Path.Combine(Path.GetTempPath(), $"taskforker-{EndpointName.StableId(endpoint)}.sock");
    }

    public ValueTask DisposeAsync()
    {
        lock (_listenerGate)
        {
            _listener?.Dispose();
            _listener = null;
            if (_socketPath != null && File.Exists(_socketPath))
                File.Delete(_socketPath);
        }
        return ValueTask.CompletedTask;
    }
}
