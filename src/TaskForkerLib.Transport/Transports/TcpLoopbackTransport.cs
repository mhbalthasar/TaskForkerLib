// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public class TcpLoopbackTransportFactory : ITransportFactory
{
    public TransportType TransportType => TransportType.TcpLoopback;
    public int Priority => 30;
    public bool IsSupportedOnCurrentPlatform => true;
    public TransportCapabilities Capabilities =>
        TransportCapabilities.Bidirectional | TransportCapabilities.Reliable |
        TransportCapabilities.Ordered | TransportCapabilities.LocalMachine |
        TransportCapabilities.MultiClient | TransportCapabilities.Network;

    public ITransport Create() => new TcpLoopbackTransport();
}

public class TcpLoopbackTransport : ITransport
{
    private readonly object _listenerGate = new();
    private Socket? _listener;
    private string? _listenEndpoint;
    public string Name => "TcpLoopback";
    public TransportType TransportType => TransportType.TcpLoopback;
    public bool IsSupported => true;

    public async ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default)
    {
        var (host, port) = ParseEndpoint(endpoint);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        await socket.ConnectAsync(host, port, ct);
        var stream = new NetworkStream(socket, ownsSocket: true);
        return new PipeConnection(
            $"{host}:{port}:client:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            socket, stream);
    }

    public async ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default)
    {
        var (host, port) = ParseEndpoint(endpoint);
        Socket listener;
        lock (_listenerGate)
        {
            if (_listener == null)
            {
                _listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
                _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
                _listener.Listen(128);
                _listenEndpoint = endpoint;
            }
            else if (!string.Equals(_listenEndpoint, endpoint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A transport instance can listen on only one endpoint.");
            }
            listener = _listener;
        }
        var clientSocket = await listener.AcceptAsync(ct);
        clientSocket.NoDelay = true;
        var stream = new NetworkStream(clientSocket, ownsSocket: true);
        return new PipeConnection(
            $"{clientSocket.RemoteEndPoint}:server:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            clientSocket, stream);
    }

    private static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var uri = new Uri(endpoint);
        var host = uri.Host;
        var port = uri.Port;
        if (port <= 0)
            port = 40000 + (Convert.ToUInt16(EndpointName.StableId(endpoint, 2), 16) % 20000);
        return (host, port);
    }

    public ValueTask DisposeAsync()
    {
        lock (_listenerGate)
        {
            _listener?.Dispose();
            _listener = null;
        }
        return ValueTask.CompletedTask;
    }
}
