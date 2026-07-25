using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

internal sealed class UdpFaultRelay : IAsyncDisposable
{
    private const byte DataPacketType = 3;
    private const byte ClosePacketType = 5;
    private const byte CloseAckPacketType = 6;
    private readonly Socket _clientFacing;
    private readonly Socket _serverFacing;
    private readonly IPEndPoint _serverEndpoint;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _clientLoop;
    private readonly Task _serverLoop;
    private IPEndPoint? _clientEndpoint;
    private int _droppedClientDataPackets;
    private int _duplicatedClientDataPackets;
    private int _droppedClientClosePackets;
    private int _droppedServerCloseAckPackets;
    private byte[]? _lastClientDataPacket;

    public UdpFaultRelay(int listenPort, int serverPort)
    {
        _serverEndpoint = new IPEndPoint(IPAddress.Loopback, serverPort);
        _clientFacing = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _clientFacing.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
        _serverFacing = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _serverFacing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _clientLoop = ForwardClientPacketsAsync(_cts.Token);
        _serverLoop = ForwardServerPacketsAsync(_cts.Token);
    }

    public int DroppedClientDataPackets => Volatile.Read(ref _droppedClientDataPackets);
    public int DuplicatedClientDataPackets => Volatile.Read(ref _duplicatedClientDataPackets);
    public int DroppedClientClosePackets => Volatile.Read(ref _droppedClientClosePackets);
    public int DroppedServerCloseAckPackets => Volatile.Read(ref _droppedServerCloseAckPackets);

    public async Task InjectFutureClientMessagesAsync(int count)
    {
        var template = Volatile.Read(ref _lastClientDataPacket) ??
            throw new InvalidOperationException("No client data packet has passed through the relay.");
        for (var index = 0; index < count; index++)
        {
            var packet = template.ToArray();
            BinaryPrimitives.WriteUInt64LittleEndian(
                packet.AsSpan(24, 8), 1_000_000UL + (ulong)index);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(32, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(34, 2), 1);
            await _serverFacing.SendToAsync(
                packet, SocketFlags.None, _serverEndpoint, _cts.Token);
        }
    }

    private async Task ForwardClientPacketsAsync(CancellationToken ct)
    {
        var buffer = new byte[65_507];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var received = await _clientFacing.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
                _clientEndpoint = (IPEndPoint)received.RemoteEndPoint;
                var packet = buffer.AsMemory(0, received.ReceivedBytes);
                var packetType = packet.Length > 5 ? packet.Span[5] : (byte)0;
                var isData = packetType == DataPacketType;
                if (isData)
                    Volatile.Write(ref _lastClientDataPacket, packet.ToArray());
                if (isData && Interlocked.CompareExchange(
                    ref _droppedClientDataPackets, 1, 0) == 0)
                    continue;
                if (packetType == ClosePacketType && Interlocked.CompareExchange(
                    ref _droppedClientClosePackets, 1, 0) == 0)
                    continue;

                await _serverFacing.SendToAsync(packet, SocketFlags.None, _serverEndpoint, ct);
                if (isData && Interlocked.CompareExchange(
                    ref _duplicatedClientDataPackets, 1, 0) == 0)
                    await _serverFacing.SendToAsync(packet, SocketFlags.None, _serverEndpoint, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
    }

    private async Task ForwardServerPacketsAsync(CancellationToken ct)
    {
        var buffer = new byte[65_507];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var received = await _serverFacing.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
                var client = _clientEndpoint;
                var packet = buffer.AsMemory(0, received.ReceivedBytes);
                if (packet.Length > 5 && packet.Span[5] == CloseAckPacketType &&
                    Interlocked.CompareExchange(ref _droppedServerCloseAckPackets, 1, 0) == 0)
                    continue;
                if (client != null)
                    await _clientFacing.SendToAsync(
                        packet, SocketFlags.None, client, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _clientFacing.Dispose();
        _serverFacing.Dispose();
        try { await Task.WhenAll(_clientLoop, _serverLoop); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
