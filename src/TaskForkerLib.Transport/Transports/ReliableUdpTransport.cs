// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public sealed class ReliableUdpOptions
{
    public int MaxDatagramSize { get; init; } = 1200;
    public int MaxMessageSize { get; init; } = 16 * 1024 * 1024;
    public int AcceptBacklog { get; init; } = 128;
    public int MaxPendingHandshakes { get; init; } = 256;
    public int MaxPendingReassemblies { get; init; } = 128;
    public int MaxBufferedReceiveBytes { get; init; } = 32 * 1024 * 1024;
    public TimeSpan RetransmitInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    internal int FragmentPayloadSize => MaxDatagramSize - ReliableUdpPacketCodec.HeaderSize;

    internal void Validate()
    {
        if (MaxDatagramSize is <= ReliableUdpPacketCodec.HeaderSize or > 65_507)
            throw new ArgumentOutOfRangeException(nameof(MaxDatagramSize));
        if (MaxMessageSize <= 0 || MaxMessageSize > FragmentPayloadSize * ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(MaxMessageSize));
        if (AcceptBacklog <= 0)
            throw new ArgumentOutOfRangeException(nameof(AcceptBacklog));
        if (MaxPendingHandshakes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPendingHandshakes));
        if (MaxPendingReassemblies <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPendingReassemblies));
        if (MaxBufferedReceiveBytes < MaxMessageSize)
            throw new ArgumentOutOfRangeException(nameof(MaxBufferedReceiveBytes),
                "The receive budget must hold at least one maximum-size message.");
        if (RetransmitInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetransmitInterval));
        if (HandshakeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout));
        if (SendTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SendTimeout));
        if (CloseTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(CloseTimeout));
    }
}

public sealed class ReliableUdpTransportFactory : ITransportFactory
{
    public TransportType TransportType => TransportType.ReliableUdp;
    public int Priority => 40;
    public bool IsSupportedOnCurrentPlatform => true;
    public TransportCapabilities Capabilities =>
        TransportCapabilities.Bidirectional | TransportCapabilities.Reliable |
        TransportCapabilities.Ordered | TransportCapabilities.LocalMachine |
        TransportCapabilities.MultiClient | TransportCapabilities.Datagram |
        TransportCapabilities.Network;

    public ITransport Create() => new ReliableUdpTransport();
}

/// <summary>
/// An ordered, reliable byte stream over loopback UDP. Messages written between
/// <see cref="IConnection.FlushAsync"/> calls are fragmented to a conservative
/// MTU, acknowledged after complete reassembly, and retransmitted on loss.
/// </summary>
public sealed class ReliableUdpTransport : ITransport
{
    private readonly ReliableUdpOptions _options;
    private readonly object _listenerGate = new();
    private readonly ConcurrentDictionary<Guid, ReliableUdpConnection> _clientConnections = new();
    private ReliableUdpListener? _listener;
    private string? _listenEndpoint;
    private int _disposed;

    public ReliableUdpTransport(ReliableUdpOptions? options = null)
    {
        _options = options ?? new ReliableUdpOptions();
        _options.Validate();
    }

    public string Name => "ReliableUdp";
    public TransportType TransportType => TransportType.ReliableUdp;
    public bool IsSupported => true;

    public async ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var remote = ParseEndpoint(endpoint);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Connect(remote);
        var sessionId = Guid.NewGuid();

        try
        {
            await CompleteHandshakeAsync(socket, sessionId, ct);
            var connection = new ReliableUdpConnection(
                sessionId,
                $"udp:{sessionId:N}:client",
                remote,
                _options,
                (packet, token) => SendConnectedAsync(socket, packet, token),
                socket,
                id => _clientConnections.TryRemove(id, out _));
            if (!_clientConnections.TryAdd(sessionId, connection))
                throw new InvalidOperationException("The generated UDP session identifier is already in use.");
            connection.StartClientReceiveLoop();
            return connection;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ReliableUdpListener listener;
        lock (_listenerGate)
        {
            if (_listener == null)
            {
                _listener = new ReliableUdpListener(ParseEndpoint(endpoint), _options);
                _listenEndpoint = endpoint;
            }
            else if (!string.Equals(_listenEndpoint, endpoint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A transport instance can listen on only one endpoint.");
            }
            listener = _listener;
        }

        return listener.AcceptAsync(ct);
    }

    private async Task CompleteHandshakeAsync(Socket socket, Guid sessionId, CancellationToken ct)
    {
        var hello = ReliableUdpPacketCodec.CreateControl(ReliableUdpPacketType.Hello, sessionId);
        var confirm = ReliableUdpPacketCodec.CreateControl(ReliableUdpPacketType.Confirm, sessionId);
        var response = new byte[_options.MaxDatagramSize];
        var deadline = DateTime.UtcNow + _options.HandshakeTimeout;
        var helloAcknowledged = false;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await SendConnectedAsync(socket, hello, ct);
                if (helloAcknowledged)
                    await SendConnectedAsync(socket, confirm, ct);
            }
            catch (SocketException)
            {
                await Task.Delay(_options.RetransmitInterval, ct);
                continue;
            }
            var remaining = deadline - DateTime.UtcNow;
            var attemptTime = remaining < _options.RetransmitInterval
                ? remaining
                : _options.RetransmitInterval;
            if (attemptTime <= TimeSpan.Zero)
                break;

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(attemptTime);
            try
            {
                var received = await socket.ReceiveAsync(response, SocketFlags.None, attempt.Token);
                if (!ReliableUdpPacketCodec.TryReadHeader(
                        response.AsSpan(0, received), out var header) || header.SessionId != sessionId)
                    continue;
                if (header.Type == ReliableUdpPacketType.HelloAck)
                {
                    helloAcknowledged = true;
                    await SendConnectedAsync(socket, confirm, ct);
                }
                else if (header.Type == ReliableUdpPacketType.ConfirmAck)
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { }
        }

        throw new TimeoutException($"Reliable UDP handshake timed out after {_options.HandshakeTimeout}.");
    }

    private static async ValueTask SendConnectedAsync(
        Socket socket, ReadOnlyMemory<byte> packet, CancellationToken ct)
    {
        var sent = await socket.SendAsync(packet, SocketFlags.None, ct);
        if (sent != packet.Length)
            throw new IOException($"UDP datagram was truncated: sent {sent} of {packet.Length} bytes.");
    }

    internal static IPEndPoint ParseEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            throw new ArgumentException("The UDP endpoint must be an absolute URI.", nameof(endpoint));

        IPAddress address;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.Loopback;
        }
        else if (!IPAddress.TryParse(uri.Host, out address!) || !IPAddress.IsLoopback(address))
        {
            throw new ArgumentException("ReliableUdpTransport accepts loopback endpoints only.", nameof(endpoint));
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            address = IPAddress.Loopback;
        var port = uri.Port;
        if (port <= 0)
            port = 40_000 + Convert.ToUInt16(EndpointName.StableId(endpoint, 2), 16) % 20_000;
        return new IPEndPoint(address, port);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        ReliableUdpListener? listener;
        lock (_listenerGate)
        {
            listener = _listener;
            _listener = null;
        }
        if (listener != null)
            await listener.DisposeAsync();

        await Task.WhenAll(_clientConnections.Values
            .Select(connection => connection.DisposeAsync().AsTask()));
        _clientConnections.Clear();
    }
}

internal sealed class ReliableUdpListener : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly ReliableUdpOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<IConnection> _accepted;
    private readonly ConcurrentDictionary<Guid, ReliableUdpPendingHandshake> _pendingHandshakes = new();
    private readonly ConcurrentDictionary<Guid, ReliableUdpConnection> _connections = new();
    private readonly Task _receiveTask;
    private readonly Task _handshakeCleanupTask;
    private int _disposed;

    public ReliableUdpListener(IPEndPoint localEndpoint, ReliableUdpOptions options)
    {
        _options = options;
        _accepted = Channel.CreateBounded<IConnection>(new BoundedChannelOptions(options.AcceptBacklog)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
        });
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(localEndpoint);
        _receiveTask = ReceiveLoopAsync(_cts.Token);
        _handshakeCleanupTask = HandshakeCleanupLoopAsync(_cts.Token);
    }

    public async ValueTask<IConnection> AcceptAsync(CancellationToken ct) =>
        await _accepted.Reader.ReadAsync(ct);

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[_options.MaxDatagramSize];
        EndPoint anyRemote = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, anyRemote, ct);
                var packet = buffer.AsMemory(0, result.ReceivedBytes);
                if (!ReliableUdpPacketCodec.TryReadHeader(packet.Span, out var header))
                    continue;

                if (header.Type == ReliableUdpPacketType.Hello)
                {
                    try
                    {
                        await HandleHelloAsync(header.SessionId, result.RemoteEndPoint, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (SocketException) { }
                    continue;
                }

                if (header.Type == ReliableUdpPacketType.Confirm)
                {
                    try
                    {
                        await HandleConfirmAsync(header.SessionId, result.RemoteEndPoint, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (SocketException) { }
                    continue;
                }

                if (_connections.TryGetValue(header.SessionId, out var connection) &&
                    connection.RemoteEndPoint.Equals(result.RemoteEndPoint))
                {
                    try
                    {
                        await connection.HandlePacketAsync(packet, header, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        connection.Fail(ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _accepted.Writer.TryComplete(ex);
        }
    }

    private async ValueTask HandleHelloAsync(Guid sessionId, EndPoint remote, CancellationToken ct)
    {
        RemoveExpiredHandshakes();
        if (_connections.TryGetValue(sessionId, out var existing))
        {
            if (existing.RemoteEndPoint.Equals(remote))
                await SendToAsync(ReliableUdpPacketCodec.CreateControl(
                    ReliableUdpPacketType.HelloAck, sessionId), remote, ct);
            return;
        }

        var expiresAt = DateTime.UtcNow + _options.HandshakeTimeout;
        if (_pendingHandshakes.TryGetValue(sessionId, out var pending))
        {
            if (!pending.RemoteEndPoint.Equals(remote))
                return;
            pending.Refresh(expiresAt);
        }
        else
        {
            if (_pendingHandshakes.Count >= _options.MaxPendingHandshakes)
                return;
            pending = new ReliableUdpPendingHandshake(remote, expiresAt);
            if (!_pendingHandshakes.TryAdd(sessionId, pending))
                return;
        }

        await SendToAsync(ReliableUdpPacketCodec.CreateControl(
            ReliableUdpPacketType.HelloAck, sessionId), remote, ct);
    }

    private async ValueTask HandleConfirmAsync(Guid sessionId, EndPoint remote, CancellationToken ct)
    {
        RemoveExpiredHandshakes();
        if (_connections.TryGetValue(sessionId, out var existing))
        {
            if (existing.RemoteEndPoint.Equals(remote))
                await SendToAsync(ReliableUdpPacketCodec.CreateControl(
                    ReliableUdpPacketType.ConfirmAck, sessionId), remote, ct);
            return;
        }

        if (!_pendingHandshakes.TryGetValue(sessionId, out var pending) ||
            !pending.RemoteEndPoint.Equals(remote) || pending.ExpiresAtUtc <= DateTime.UtcNow)
            return;

        var connection = new ReliableUdpConnection(
            sessionId,
            $"udp:{sessionId:N}:server",
            remote,
            _options,
            (packet, token) => SendToAsync(packet, remote, token),
            ownedSocket: null,
            id => _connections.TryRemove(id, out _));
        if (!_connections.TryAdd(sessionId, connection))
        {
            await connection.DisposeAsync();
            return;
        }
        _pendingHandshakes.TryRemove(sessionId, out _);

        try
        {
            await SendToAsync(ReliableUdpPacketCodec.CreateControl(
                ReliableUdpPacketType.ConfirmAck, sessionId), remote, ct);
        }
        catch
        {
            _connections.TryRemove(sessionId, out _);
            await connection.DisposeAsync();
            throw;
        }

        if (!_accepted.Writer.TryWrite(connection))
        {
            _connections.TryRemove(sessionId, out _);
            await connection.DisposeAsync();
        }
    }

    private void RemoveExpiredHandshakes()
    {
        var now = DateTime.UtcNow;
        foreach (var item in _pendingHandshakes)
        {
            if (item.Value.ExpiresAtUtc <= now)
                _pendingHandshakes.TryRemove(item.Key, out _);
        }
    }

    private async Task HandshakeCleanupLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(_options.HandshakeTimeout, cancellationToken);
                RemoveExpiredHandshakes();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async ValueTask SendToAsync(
        ReadOnlyMemory<byte> packet, EndPoint remote, CancellationToken ct)
    {
        var sent = await _socket.SendToAsync(packet, SocketFlags.None, remote, ct);
        if (sent != packet.Length)
            throw new IOException($"UDP datagram was truncated: sent {sent} of {packet.Length} bytes.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cts.Cancel();
        await Task.WhenAll(_connections.Values
            .Select(connection => connection.DisposeAsync().AsTask()));
        _connections.Clear();
        _pendingHandshakes.Clear();
        _socket.Dispose();
        try { await Task.WhenAll(_receiveTask, _handshakeCleanupTask); }
        catch (OperationCanceledException) { }
        _accepted.Writer.TryComplete();
        _cts.Dispose();
    }
}

internal sealed class ReliableUdpPendingHandshake
{
    public ReliableUdpPendingHandshake(EndPoint remoteEndPoint, DateTime expiresAtUtc)
    {
        RemoteEndPoint = remoteEndPoint;
        ExpiresAtUtc = expiresAtUtc;
    }

    public EndPoint RemoteEndPoint { get; }
    public DateTime ExpiresAtUtc { get; private set; }

    public void Refresh(DateTime expiresAtUtc) => ExpiresAtUtc = expiresAtUtc;
}

internal delegate ValueTask ReliableUdpSendAsync(
    ReadOnlyMemory<byte> packet, CancellationToken cancellationToken);

internal sealed class ReliableUdpConnection : IConnection
{
    private readonly Guid _sessionId;
    private readonly ReliableUdpOptions _options;
    private readonly ReliableUdpSendAsync _sendPacket;
    private readonly Socket? _ownedSocket;
    private readonly Action<Guid> _onClosed;
    private readonly Pipe _input;
    private readonly Pipe _output;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<bool>> _pendingAcks = new();
    private readonly TaskCompletionSource<bool> _closeAcknowledged = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _receiveGate = new();
    private readonly Dictionary<ulong, ReliableUdpReassembly> _reassemblies = new();
    private readonly SortedDictionary<ulong, byte[]> _completedMessages = new();
    private readonly Channel<ReliableUdpDelivery> _deliveryQueue =
        Channel.CreateUnbounded<ReliableUdpDelivery>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _deliveryTask;
    private Task? _receiveTask;
    private Task? _lingerTask;
    private ulong _sendSequence;
    private ulong _expectedReceiveSequence = 1;
    private ulong _lastAcknowledgedReceiveSequence;
    private int _bufferedReceiveBytes;
    private int _bufferedReceiveMessages;
    private int _closed;
    private int _cleanupStarted;

    public ReliableUdpConnection(
        Guid sessionId,
        string connectionId,
        EndPoint remoteEndPoint,
        ReliableUdpOptions options,
        ReliableUdpSendAsync sendPacket,
        Socket? ownedSocket,
        Action<Guid> onClosed)
    {
        _sessionId = sessionId;
        ConnectionId = connectionId;
        RemoteEndPoint = remoteEndPoint;
        _options = options;
        _sendPacket = sendPacket;
        _ownedSocket = ownedSocket;
        _onClosed = onClosed;
        var pipeOptions = new PipeOptions(
            pauseWriterThreshold: options.MaxMessageSize * 2L,
            resumeWriterThreshold: options.MaxMessageSize);
        _input = new Pipe(pipeOptions);
        _output = new Pipe(pipeOptions);
        _deliveryTask = DeliveryLoopAsync();
    }

    internal EndPoint RemoteEndPoint { get; }
    internal int BufferedReceiveMessageCount
    {
        get
        {
            lock (_receiveGate)
                return _bufferedReceiveMessages;
        }
    }
    public string ConnectionId { get; }
    public PipeReader Input => _input.Reader;
    public PipeWriter Output => _output.Writer;
    public bool IsConnected => Volatile.Read(ref _closed) == 0;
    public event EventHandler<string>? Disconnected;

    internal void StartClientReceiveLoop()
    {
        if (_ownedSocket == null)
            throw new InvalidOperationException("Only client UDP connections own a receive socket.");
        _receiveTask = ClientReceiveLoopAsync(_ownedSocket, _cts.Token);
    }

    private async Task ClientReceiveLoopAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[_options.MaxDatagramSize];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(buffer, SocketFlags.None, ct);
                var packet = buffer.AsMemory(0, received);
                if (ReliableUdpPacketCodec.TryReadHeader(packet.Span, out var header) &&
                    header.SessionId == _sessionId)
                    await HandlePacketAsync(packet, header, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CloseCore($"UDP receive failed: {ex.Message}", ex);
        }
    }

    internal async ValueTask HandlePacketAsync(
        ReadOnlyMemory<byte> packet, ReliableUdpPacketHeader header, CancellationToken ct)
    {
        switch (header.Type)
        {
            case ReliableUdpPacketType.Ack:
                if (_pendingAcks.TryGetValue(header.Sequence, out var pending))
                    pending.TrySetResult(true);
                return;

            case ReliableUdpPacketType.Data:
                if (IsConnected && HandleData(packet, header))
                    await _sendPacket(ReliableUdpPacketCodec.CreateControl(
                        ReliableUdpPacketType.Ack, _sessionId, header.Sequence), ct);
                return;

            case ReliableUdpPacketType.Close:
                try
                {
                    await _sendPacket(ReliableUdpPacketCodec.CreateControl(
                        ReliableUdpPacketType.CloseAck, _sessionId), ct);
                }
                catch (Exception) { }
                if (IsConnected)
                    CloseCore("Peer closed the UDP connection.", lingerForDuplicateClose: true);
                return;

            case ReliableUdpPacketType.CloseAck:
                _closeAcknowledged.TrySetResult(true);
                return;
        }
    }

    private bool HandleData(ReadOnlyMemory<byte> packet, ReliableUdpPacketHeader header)
    {
        if (header.Sequence == 0 || header.PayloadLength == 0 || header.FragmentCount == 0 ||
            header.FragmentIndex >= header.FragmentCount)
            return false;
        var maxFragments = (_options.MaxMessageSize + _options.FragmentPayloadSize - 1) /
            _options.FragmentPayloadSize;
        if (header.FragmentCount > maxFragments)
            return false;

        List<ReliableUdpDelivery>? ready = null;
        lock (_receiveGate)
        {
            if (header.Sequence < _expectedReceiveSequence)
                return header.Sequence <= _lastAcknowledgedReceiveSequence;
            if (header.Sequence - _expectedReceiveSequence >=
                (ulong)_options.MaxPendingReassemblies)
                return false;

            if (!_reassemblies.TryGetValue(header.Sequence, out var reassembly))
            {
                if (_bufferedReceiveMessages >= _options.MaxPendingReassemblies)
                    return false;
                reassembly = new ReliableUdpReassembly(header.FragmentCount);
                _reassemblies.Add(header.Sequence, reassembly);
                _bufferedReceiveMessages++;
            }
            else if (reassembly.FragmentCount != header.FragmentCount)
            {
                return false;
            }

            if (reassembly.Contains(header.FragmentIndex))
                return false;
            if ((long)_bufferedReceiveBytes + header.PayloadLength > _options.MaxBufferedReceiveBytes)
                return false;
            var payload = packet.Slice(
                ReliableUdpPacketCodec.HeaderSize, header.PayloadLength).ToArray();
            reassembly.Add(header.FragmentIndex, payload);
            _bufferedReceiveBytes += payload.Length;
            if (!reassembly.IsComplete)
                return false;

            var message = reassembly.Combine();
            _reassemblies.Remove(header.Sequence);
            if (message.Length > _options.MaxMessageSize)
            {
                _bufferedReceiveBytes -= reassembly.TotalLength;
                _bufferedReceiveMessages--;
                return false;
            }
            _completedMessages[header.Sequence] = message;

            while (_completedMessages.Remove(_expectedReceiveSequence, out var next))
            {
                ready ??= new List<ReliableUdpDelivery>();
                ready.Add(new ReliableUdpDelivery(_expectedReceiveSequence, next));
                _expectedReceiveSequence++;
            }
        }

        if (ready != null)
        {
            foreach (var delivery in ready)
                _deliveryQueue.Writer.TryWrite(delivery);
        }
        return false;
    }

    private async Task DeliveryLoopAsync()
    {
        try
        {
            await foreach (var delivery in _deliveryQueue.Reader.ReadAllAsync(_cts.Token))
            {
                var flush = await _input.Writer.WriteAsync(delivery.Message, _cts.Token);
                if (flush.IsCanceled || flush.IsCompleted)
                    throw new IOException("The reliable UDP input pipe stopped accepting data.");
                lock (_receiveGate)
                {
                    _bufferedReceiveBytes -= delivery.Message.Length;
                    _bufferedReceiveMessages--;
                    _lastAcknowledgedReceiveSequence = delivery.Sequence;
                }
                await _sendPacket(ReliableUdpPacketCodec.CreateControl(
                    ReliableUdpPacketType.Ack, _sessionId, delivery.Sequence), _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CloseCore($"UDP delivery failed: {ex.Message}", ex);
        }
        finally
        {
            await _input.Writer.CompleteAsync();
        }
    }

    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        ThrowIfClosed();
        await _sendGate.WaitAsync(ct);
        try
        {
            var read = await _output.Reader.ReadAsync(ct);
            var buffer = read.Buffer;
            if (buffer.Length == 0)
            {
                _output.Reader.AdvanceTo(buffer.Start, buffer.End);
                return;
            }
            if (buffer.Length > _options.MaxMessageSize)
                throw new InvalidOperationException(
                    $"Reliable UDP message exceeds {_options.MaxMessageSize} bytes.");

            var data = buffer.ToArray();
            _output.Reader.AdvanceTo(buffer.End);
            var sequence = ++_sendSequence;
            var packets = ReliableUdpPacketCodec.CreateDataPackets(
                _sessionId, sequence, data, _options.FragmentPayloadSize);
            var acknowledged = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pendingAcks.TryAdd(sequence, acknowledged))
                throw new InvalidOperationException("Duplicate reliable UDP send sequence.");

            try
            {
                var deadline = DateTime.UtcNow + _options.SendTimeout;
                while (DateTime.UtcNow < deadline)
                {
                    ThrowIfClosed();
                    foreach (var packet in packets)
                        await _sendPacket(packet, ct);

                    var remaining = deadline - DateTime.UtcNow;
                    var retry = remaining < _options.RetransmitInterval
                        ? remaining
                        : _options.RetransmitInterval;
                    if (retry <= TimeSpan.Zero)
                        break;
                    var completed = await Task.WhenAny(
                        acknowledged.Task, Task.Delay(retry, ct));
                    if (completed == acknowledged.Task)
                    {
                        await acknowledged.Task;
                        return;
                    }
                }

                var timeout = new TimeoutException(
                    $"Reliable UDP send {sequence} was not acknowledged within {_options.SendTimeout}.");
                CloseCore(timeout.Message, timeout);
                throw timeout;
            }
            finally
            {
                _pendingAcks.TryRemove(sequence, out _);
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private void ThrowIfClosed()
    {
        if (!IsConnected)
            throw new IOException("The reliable UDP connection is closed.");
    }

    internal void Fail(Exception error) =>
        CloseCore($"UDP connection failed: {error.Message}", error);

    private void CloseCore(
        string reason,
        Exception? error = null,
        bool lingerForDuplicateClose = false)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        foreach (var pending in _pendingAcks.Values)
            pending.TrySetException(error ?? new IOException(reason));
        _deliveryQueue.Writer.TryComplete(error);
        _output.Writer.Complete(error);
        Disconnected?.Invoke(this, reason);
        if (lingerForDuplicateClose)
            _lingerTask = LingerThenCleanupAsync();
        else
            FinalizeClose();
    }

    private async Task LingerThenCleanupAsync()
    {
        await Task.Delay(_options.CloseTimeout + _options.RetransmitInterval * 2);
        FinalizeClose();
    }

    private void FinalizeClose()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0)
            return;
        _cts.Cancel();
        _ownedSocket?.Dispose();
        _onClosed(_sessionId);
    }

    private async Task SendCloseReliablyAsync()
    {
        var close = ReliableUdpPacketCodec.CreateControl(
            ReliableUdpPacketType.Close, _sessionId);
        var deadline = DateTime.UtcNow + _options.CloseTimeout;
        while (DateTime.UtcNow < deadline && IsConnected)
        {
            try
            {
                await _sendPacket(close, CancellationToken.None);
            }
            catch (Exception)
            {
                if (DateTime.UtcNow >= deadline)
                    break;
            }

            var remaining = deadline - DateTime.UtcNow;
            var retry = remaining < _options.RetransmitInterval
                ? remaining
                : _options.RetransmitInterval;
            if (retry <= TimeSpan.Zero)
                break;
            var completed = await Task.WhenAny(
                _closeAcknowledged.Task, Task.Delay(retry));
            if (completed == _closeAcknowledged.Task)
            {
                await _closeAcknowledged.Task;
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (IsConnected)
        {
            await SendCloseReliablyAsync();
            CloseCore("UDP connection disposed.");
        }

        if (_receiveTask != null)
        {
            try { await _receiveTask; }
            catch (OperationCanceledException) { }
        }
        try { await _deliveryTask; }
        catch (OperationCanceledException) { }
        if (_lingerTask != null)
            await _lingerTask;
        await _output.Reader.CompleteAsync();
        await _input.Reader.CompleteAsync();
        _cts.Dispose();
    }
}

internal sealed class ReliableUdpReassembly
{
    private readonly byte[]?[] _fragments;
    private int _received;

    public ReliableUdpReassembly(ushort fragmentCount) =>
        _fragments = new byte[fragmentCount][];

    public int FragmentCount => _fragments.Length;
    public bool IsComplete => _received == _fragments.Length;
    public int TotalLength { get; private set; }

    public bool Contains(ushort index) => _fragments[index] != null;

    public void Add(ushort index, byte[] payload)
    {
        _fragments[index] = payload;
        _received++;
        TotalLength += payload.Length;
    }

    public byte[] Combine()
    {
        var length = _fragments.Sum(fragment => fragment!.Length);
        var result = new byte[length];
        var offset = 0;
        foreach (var fragment in _fragments)
        {
            fragment!.CopyTo(result, offset);
            offset += fragment.Length;
        }
        return result;
    }
}

internal readonly record struct ReliableUdpDelivery(ulong Sequence, byte[] Message);

internal enum ReliableUdpPacketType : byte
{
    Hello = 1,
    HelloAck = 2,
    Data = 3,
    Ack = 4,
    Close = 5,
    CloseAck = 6,
    Confirm = 7,
    ConfirmAck = 8,
}

internal readonly record struct ReliableUdpPacketHeader(
    ReliableUdpPacketType Type,
    Guid SessionId,
    ulong Sequence,
    ushort FragmentIndex,
    ushort FragmentCount,
    ushort PayloadLength);

internal static class ReliableUdpPacketCodec
{
    private const uint Magic = 0x554C4654; // TFLU on little-endian hosts.
    private const byte Version = 2;
    internal const int HeaderSize = 40;

    public static byte[] CreateControl(
        ReliableUdpPacketType type, Guid sessionId, ulong sequence = 0)
    {
        var packet = new byte[HeaderSize];
        WriteHeader(packet, type, sessionId, sequence, 0, 0, 0);
        return packet;
    }

    public static IReadOnlyList<byte[]> CreateDataPackets(
        Guid sessionId, ulong sequence, ReadOnlySpan<byte> data, int fragmentPayloadSize)
    {
        var count = Math.Max(1, (data.Length + fragmentPayloadSize - 1) / fragmentPayloadSize);
        if (count > ushort.MaxValue)
            throw new InvalidOperationException("Reliable UDP message requires too many fragments.");
        var packets = new byte[count][];
        for (var index = 0; index < count; index++)
        {
            var offset = index * fragmentPayloadSize;
            var length = Math.Min(fragmentPayloadSize, data.Length - offset);
            var packet = new byte[HeaderSize + length];
            WriteHeader(packet, ReliableUdpPacketType.Data, sessionId, sequence,
                checked((ushort)index), checked((ushort)count), checked((ushort)length));
            data.Slice(offset, length).CopyTo(packet.AsSpan(HeaderSize));
            packets[index] = packet;
        }
        return packets;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> packet, out ReliableUdpPacketHeader header)
    {
        header = default;
        if (packet.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(packet) != Magic ||
            packet[4] != Version || !Enum.IsDefined((ReliableUdpPacketType)packet[5]))
            return false;

        var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(36, 2));
        if (packet.Length != HeaderSize + payloadLength)
            return false;
        header = new ReliableUdpPacketHeader(
            (ReliableUdpPacketType)packet[5],
            new Guid(packet.Slice(8, 16)),
            BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(24, 8)),
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(32, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(34, 2)),
            payloadLength);
        return true;
    }

    private static void WriteHeader(
        Span<byte> destination,
        ReliableUdpPacketType type,
        Guid sessionId,
        ulong sequence,
        ushort fragmentIndex,
        ushort fragmentCount,
        ushort payloadLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        destination[4] = Version;
        destination[5] = (byte)type;
        sessionId.TryWriteBytes(destination.Slice(8, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(24, 8), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(32, 2), fragmentIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(34, 2), fragmentCount);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(36, 2), payloadLength);
    }
}
