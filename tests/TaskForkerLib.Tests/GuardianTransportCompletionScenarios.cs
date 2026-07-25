using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Guardian;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;

internal static class GuardianTransportCompletionScenarios
{
    public static async Task RunAsync()
    {
        await VerifyClientTerminationIsIndependentOfEventsAsync();
        await VerifyBuilderAutoProfilesAsync();
        await VerifyTransportNegotiationAndFallbackAsync();
        await VerifyAutoClientFallbackAsync();
        await VerifyAutoNegotiatingTransportAsync();
        await VerifySharedMemoryLifecycleAsync();
        await VerifyReliableUdpConfirmedHandshakeAsync();
    }

    private static async Task VerifyBuilderAutoProfilesAsync()
    {
        var singleClientConfig = new TaskForkerLib.Configuration.GuardConfig();
        singleClientConfig.Server.Transport = "auto";
        singleClientConfig.Server.MaxClients = 1;
        singleClientConfig.Client.Transport = "auto";

        await using var singleClientServer = TaskForkerLib.TaskForker.CreateServer()
            .LoadConfig(singleClientConfig)
            .Build();
        await using var autoClient = TaskForkerLib.TaskForker.CreateClient()
            .LoadConfig(singleClientConfig)
            .Build();

        var expectedClientCandidates = TransportFactory.CreateDefault()
            .GetCandidates()
            .Select(candidate => candidate.TransportType)
            .ToArray();
        Assert(GetAutoCandidateTypes(singleClientServer).SequenceEqual(expectedClientCandidates),
            "A single-client auto server did not retain the complete transport candidate set.");
        Assert(GetAutoCandidateTypes(autoClient).SequenceEqual(expectedClientCandidates),
            "The auto client discarded candidates required for connection fallback.");
        Assert(expectedClientCandidates.Contains(TransportType.SharedMemory),
            "The complete client candidate set did not include shared memory.");

        var multiClientConfig = new TaskForkerLib.Configuration.GuardConfig();
        multiClientConfig.Server.Transport = nameof(TransportType.TcpLoopback);
        multiClientConfig.Server.MaxClients = 2;
        await using var multiClientServer = TaskForkerLib.TaskForker.CreateServer()
            .LoadConfig(multiClientConfig)
            .UseTransport(TransportType.Auto)
            .Build();

        var expectedServerCandidates = TransportFactory.CreateDefault()
            .GetCandidates(new TransportSelectionOptions { RequireMultiClient = true })
            .Select(candidate => candidate.TransportType)
            .ToArray();
        var actualServerCandidates = GetAutoCandidateTypes(multiClientServer);
        Assert(actualServerCandidates.SequenceEqual(expectedServerCandidates),
            "A multi-client auto server retained a transport without MultiClient capability.");
        Assert(actualServerCandidates.Length >= 2,
            "The current platform did not expose enough server transports to negotiate protocols.");
        Assert(!actualServerCandidates.Contains(TransportType.SharedMemory),
            "The multi-client server selected the single-client shared-memory transport.");
    }

    private static TransportType[] GetAutoCandidateTypes(object guardian)
    {
        var transportField = guardian.GetType().GetField(
            "_transport", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(guardian.GetType().FullName, "_transport");
        var transport = transportField.GetValue(guardian) as AutoNegotiatingTransport
            ?? throw new InvalidOperationException("The builder did not create an auto transport.");
        var candidatesField = typeof(AutoNegotiatingTransport).GetField(
            "_candidateFactories", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(AutoNegotiatingTransport), "_candidateFactories");
        var candidates = (IReadOnlyList<ITransportFactory>?)candidatesField.GetValue(transport)
            ?? throw new InvalidOperationException("The auto transport candidate set was unavailable.");
        return candidates.Select(candidate => candidate.TransportType).ToArray();
    }

    private static async Task VerifyClientTerminationIsIndependentOfEventsAsync()
    {
        var terminatorCalled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHandler = new ManualResetEventSlim();
        await using var guardian = new ClientGuardian(
            new ScriptedTransport(TransportType.TcpLoopback, false, null),
            new RemoteObjectManager())
        {
            AutoTerminateOnLost = true,
            ProcessTerminator = _ => terminatorCalled.TrySetResult(true),
        };
        guardian.PeerLost += (_, _) =>
        {
            handlerEntered.TrySetResult(true);
            releaseHandler.Wait(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("Expected event-handler failure.");
        };

        var onServerLost = typeof(ClientGuardian).GetMethod(
            "OnServerLost", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(ClientGuardian), "OnServerLost");
        var invocation = Task.Run(() =>
            onServerLost.Invoke(guardian, [PeerLostReason.HeartbeatTimeout]));

        await terminatorCalled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await invocation.WaitAsync(TimeSpan.FromSeconds(1));
        releaseHandler.Set();
    }

    private static async Task VerifyTransportNegotiationAndFallbackAsync()
    {
        var attempts = new List<TransportType>();
        var disposed = new List<TransportType>();
        var capabilities = TransportCapabilities.Bidirectional |
            TransportCapabilities.Reliable | TransportCapabilities.Ordered;
        var factory = new TransportFactory()
            .Register(new ScriptedFactory(TransportType.TcpLoopback, 30, capabilities, true,
                () => new ScriptedTransport(TransportType.TcpLoopback, true, attempts, disposed)))
            .Register(new ScriptedFactory(TransportType.ReliableUdp, 40, capabilities, true,
                () => new ScriptedTransport(TransportType.ReliableUdp, false, attempts, disposed)))
            .Register(new ScriptedFactory(TransportType.NamedPipe, 100,
                capabilities | TransportCapabilities.MultiClient, true,
                () => new ScriptedTransport(TransportType.NamedPipe, true, attempts, disposed)))
            .Register(new ScriptedFactory(TransportType.SharedMemory, 120,
                capabilities | TransportCapabilities.ZeroCopyLeases, true,
                () => new ScriptedTransport(TransportType.SharedMemory, true, attempts, disposed)));

        var options = new TransportSelectionOptions { RequiredCapabilities = capabilities };
        Assert(factory.GetCandidates(options).Select(item => item.TransportType).SequenceEqual(
            [TransportType.SharedMemory, TransportType.NamedPipe,
                TransportType.ReliableUdp, TransportType.TcpLoopback]),
            "Transport negotiation order is not deterministic.");
        Assert(factory.GetCandidates(new TransportSelectionOptions
            {
                RequiredCapabilities = capabilities,
                RequireMultiClient = true,
            }).Select(item => item.TransportType).SequenceEqual([TransportType.NamedPipe]),
            "Multi-client negotiation did not exclude single-client shared memory.");

        await using (var selected = await factory.ConnectBestAsync("test://fallback", options))
        {
            Assert(selected.TransportType == TransportType.ReliableUdp,
                "Connection fallback did not select the first working transport.");
            Assert(attempts.SequenceEqual(
                [TransportType.SharedMemory, TransportType.NamedPipe, TransportType.ReliableUdp]),
                "Connection fallback attempts were not made in preference order.");
            Assert(disposed.SequenceEqual([TransportType.SharedMemory, TransportType.NamedPipe]),
                "Failed transport instances were not disposed before fallback.");
        }
        Assert(disposed.LastOrDefault() == TransportType.ReliableUdp,
            "The selected transport was not owned by the negotiated connection.");
    }

    private static async Task VerifyAutoClientFallbackAsync()
    {
        var attempts = new List<TransportType>();
        var disposed = new List<TransportType>();
        var capabilities = TransportCapabilities.Bidirectional |
            TransportCapabilities.Reliable | TransportCapabilities.Ordered;
        var factory = new TransportFactory()
            .Register(new ScriptedFactory(TransportType.SharedMemory, 120, capabilities, true,
                () => new CancellationBlockingTransport(
                    TransportType.SharedMemory, attempts, disposed)))
            .Register(new ScriptedFactory(TransportType.NamedPipe, 100, capabilities, true,
                () => new ScriptedTransport(
                    TransportType.NamedPipe, true, attempts, disposed)))
            .Register(new ScriptedFactory(TransportType.ReliableUdp, 40, capabilities, true,
                () => new ScriptedTransport(
                    TransportType.ReliableUdp, false, attempts, disposed)));
        var options = new TransportSelectionOptions
        {
            RequiredCapabilities = capabilities,
            ConnectionAttemptTimeout = TimeSpan.FromMilliseconds(50),
        };
        var auto = (AutoNegotiatingTransport)factory.CreateAuto(options);
        try
        {
            await using var connection = await auto.ConnectAsync("test://auto-client-fallback")
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            Assert(connection.ConnectionId == TransportType.ReliableUdp.ToString(),
                "The auto client did not return the connection from the successful candidate.");
            Assert(attempts.SequenceEqual(
                [TransportType.SharedMemory, TransportType.NamedPipe, TransportType.ReliableUdp]),
                "The auto client did not retain and try every candidate in preference order.");
            Assert(disposed.SequenceEqual(
                [TransportType.SharedMemory, TransportType.NamedPipe]),
                "The auto client did not dispose timed-out and failed transports before fallback.");
        }
        finally
        {
            await auto.DisposeAsync();
        }

        Assert(disposed.Count(type => type == TransportType.ReliableUdp) == 1,
            "The successful client transport was not disposed exactly once with its auto owner.");
    }

    private static async Task VerifySharedMemoryLifecycleAsync()
    {
        var options = new SharedMemoryOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(1),
            HandshakeTimeout = TimeSpan.FromSeconds(1),
            AcknowledgementTimeout = TimeSpan.FromMilliseconds(100),
            HeartbeatInterval = TimeSpan.FromMilliseconds(15),
            PeerTimeout = TimeSpan.FromMilliseconds(150),
            LeaseDisposeTimeout = TimeSpan.FromMilliseconds(60),
        };

        await VerifySharedMemoryFrameLeaseAndPeerLossAsync(options);
        await VerifySharedMemoryAckTimeoutAsync(options);
        await VerifySharedMemoryLeakedLeaseDisposalAsync(options);
    }

    private static async Task VerifyAutoNegotiatingTransportAsync()
    {
        var endpoint = $"taskforker://localhost/auto-{Guid.NewGuid():N}";
        var selection = new TransportSelectionOptions
        {
            RequireMultiClient = true,
            ConnectionAttemptTimeout = TimeSpan.FromSeconds(1),
        };
        var factory = TransportFactory.CreateDefault();
        await using var serverTransport = (AutoNegotiatingTransport)factory.CreateAuto(selection);
        await using var firstClientTransport = (AutoNegotiatingTransport)factory.CreateAuto(selection);
        var firstAccept = serverTransport.ListenAsync(endpoint).AsTask();
        await using var firstClient = await firstClientTransport.ConnectAsync(endpoint);
        await using var firstServer = await firstAccept.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(serverTransport.SelectedTransportType is
            TransportType.NamedPipe or TransportType.UnixDomainSocket,
            "The auto server did not accept the native IPC candidate first.");
        await VerifyBytesAsync(firstClient, firstServer, 0x31);

        await using var secondClientTransport = new ReliableUdpTransport();
        var secondAccept = serverTransport.ListenAsync(endpoint).AsTask();
        await using var secondClient = await secondClientTransport.ConnectAsync(endpoint);
        await using var secondServer = await secondAccept.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(secondServer is ReliableUdpConnection,
            "The multi-client auto server stopped listening on a lower-priority protocol.");
        await VerifyBytesAsync(secondServer, secondClient, 0xA7);
    }

    private static async Task VerifyBytesAsync(IConnection sender, IConnection receiver, byte seed)
    {
        var payload = Enumerable.Range(0, 2048).Select(index => (byte)(seed + index)).ToArray();
        var read = ReadExactlyAsync(receiver.Input, payload.Length);
        await sender.Output.WriteAsync(payload);
        await sender.FlushAsync();
        Assert((await read.WaitAsync(TimeSpan.FromSeconds(2))).SequenceEqual(payload),
            "The automatically negotiated connection changed payload bytes.");
    }

    private static async Task<byte[]> ReadExactlyAsync(PipeReader reader, int length)
    {
        var result = new byte[length];
        var written = 0;
        while (written < length)
        {
            var read = await reader.ReadAsync();
            var buffer = read.Buffer;
            var take = (int)Math.Min(buffer.Length, length - written);
            buffer.Slice(0, take).CopyTo(result.AsSpan(written, take));
            written += take;
            reader.AdvanceTo(buffer.GetPosition(take));
            if (read.IsCompleted && written < length)
                throw new EndOfStreamException("Negotiated connection closed before the payload arrived.");
        }
        return result;
    }

    private static async Task VerifySharedMemoryFrameLeaseAndPeerLossAsync(
        SharedMemoryOptions options)
    {
        var endpoint = $"taskforker://localhost/frame-{Guid.NewGuid():N}";
        await using var serverTransport = new SharedMemoryTransport(options);
        await using var clientTransport = new SharedMemoryTransport(options);
        await using var server = await serverTransport.ListenAsync(endpoint);
        await using var client = await clientTransport.ConnectAsync(endpoint);
        await ((IPeerPresenceConnection)server).WaitForPeerAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        var payload = Enumerable.Range(0, 4096).Select(value => (byte)(value * 19)).ToArray();
        var serverFrames = (IFrameLeaseConnection)server;
        var clientFrames = (IFrameLeaseConnection)client;
        var readTask = serverFrames.AcquireFrameReadLeaseAsync().AsTask();
        await using (var write = await clientFrames.AcquireFrameWriteLeaseAsync(payload.Length))
        {
            payload.CopyTo(write.Memory);
            await write.CommitAsync();
        }
        await using (var read = await readTask.WaitAsync(TimeSpan.FromSeconds(1)))
            Assert(read.Memory.Span.SequenceEqual(payload),
                "The shared-memory frame lease changed payload bytes.");

        var disconnected = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        server.Disconnected += (_, _) => disconnected.TrySetResult(true);
        await client.DisposeAsync();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(!server.IsConnected, "Shared-memory peer closure was not detected.");
    }

    private static async Task VerifySharedMemoryAckTimeoutAsync(SharedMemoryOptions options)
    {
        var endpoint = $"taskforker://localhost/ack-timeout-{Guid.NewGuid():N}";
        await using var serverTransport = new SharedMemoryTransport(options);
        await using var clientTransport = new SharedMemoryTransport(options);
        await using var server = await serverTransport.ListenAsync(endpoint);
        await using var client = await clientTransport.ConnectAsync(endpoint);
        await ((IPeerPresenceConnection)server).WaitForPeerAsync();

        await client.Output.WriteAsync(new byte[] { 1 });
        await client.FlushAsync();
        await client.Output.WriteAsync(new byte[] { 2 });
        await AssertThrowsAsync<TimeoutException>(
            () => client.FlushAsync().AsTask(),
            "An unresponsive shared-memory reader left FlushAsync waiting indefinitely.");
        Assert(!client.IsConnected, "ACK timeout did not close the shared-memory connection.");
    }

    private static async Task VerifySharedMemoryLeakedLeaseDisposalAsync(
        SharedMemoryOptions options)
    {
        var endpoint = $"taskforker://localhost/leaked-lease-{Guid.NewGuid():N}";
        await using var serverTransport = new SharedMemoryTransport(options);
        await using var clientTransport = new SharedMemoryTransport(options);
        var server = await serverTransport.ListenAsync(endpoint);
        await using var client = await clientTransport.ConnectAsync(endpoint);
        await ((IPeerPresenceConnection)server).WaitForPeerAsync();
        var serverFrames = (IFrameLeaseConnection)server;
        var clientFrames = (IFrameLeaseConnection)client;
        var readTask = serverFrames.AcquireFrameReadLeaseAsync().AsTask();
        await using (var write = await clientFrames.AcquireFrameWriteLeaseAsync(1))
        {
            write.Memory.Span[0] = 0x5A;
            await write.CommitAsync();
        }
        var leakedRead = await readTask.WaitAsync(TimeSpan.FromSeconds(1));

        var stopwatch = Stopwatch.StartNew();
        await server.DisposeAsync();
        stopwatch.Stop();
        Assert(stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            "A leaked frame lease made shared-memory disposal unbounded.");
        await leakedRead.DisposeAsync();
    }

    private static async Task VerifyReliableUdpConfirmedHandshakeAsync()
    {
        var port = ReserveUdpPort();
        var endpoint = $"udp://127.0.0.1:{port}";
        var options = new ReliableUdpOptions
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(400),
            RetransmitInterval = TimeSpan.FromMilliseconds(20),
            MaxPendingHandshakes = 4,
        };
        await using var serverTransport = new ReliableUdpTransport(options);
        using var acceptCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var halfOpenAccept = serverTransport.ListenAsync(endpoint, acceptCancellation.Token).AsTask();

        using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            raw.Connect(new IPEndPoint(IPAddress.Loopback, port));
            var response = new byte[options.MaxDatagramSize];
            for (var index = 0; index < options.MaxPendingHandshakes; index++)
            {
                var session = Guid.NewGuid();
                await raw.SendAsync(
                    ReliableUdpPacketCodec.CreateControl(ReliableUdpPacketType.Hello, session),
                    SocketFlags.None);
                var received = await raw.ReceiveAsync(response, SocketFlags.None)
                    .WaitAsync(TimeSpan.FromSeconds(1));
                Assert(ReliableUdpPacketCodec.TryReadHeader(
                        response.AsSpan(0, received), out var header) &&
                    header.Type == ReliableUdpPacketType.HelloAck && header.SessionId == session,
                    "Reliable UDP did not acknowledge a pending hello.");
            }
        }

        await AssertThrowsAsync<OperationCanceledException>(
            () => halfOpenAccept,
            "A Hello packet was incorrectly exposed as an accepted UDP connection.");
        await Task.Delay(options.HandshakeTimeout + TimeSpan.FromMilliseconds(50));

        await using var clientTransport = new ReliableUdpTransport(options);
        var accept = serverTransport.ListenAsync(endpoint).AsTask();
        await using var client = await clientTransport.ConnectAsync(endpoint);
        await using var server = await accept.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(client.IsConnected && server.IsConnected,
            "Expired pending UDP handshakes prevented a confirmed connection.");
    }

    private static int ReserveUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task AssertThrowsAsync<T>(Func<Task> action, string message)
        where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ScriptedFactory : ITransportFactory
    {
        private readonly Func<ITransport> _create;

        public ScriptedFactory(
            TransportType type,
            int priority,
            TransportCapabilities capabilities,
            bool supported,
            Func<ITransport> create)
        {
            TransportType = type;
            Priority = priority;
            Capabilities = capabilities;
            IsSupportedOnCurrentPlatform = supported;
            _create = create;
        }

        public TransportType TransportType { get; }
        public int Priority { get; }
        public bool IsSupportedOnCurrentPlatform { get; }
        public TransportCapabilities Capabilities { get; }
        public ITransport Create() => _create();
    }

    private sealed class ScriptedTransport : ITransport
    {
        private readonly bool _failConnect;
        private readonly ICollection<TransportType>? _attempts;
        private readonly ICollection<TransportType>? _disposed;

        public ScriptedTransport(
            TransportType transportType,
            bool failConnect,
            ICollection<TransportType>? attempts,
            ICollection<TransportType>? disposed = null)
        {
            TransportType = transportType;
            _failConnect = failConnect;
            _attempts = attempts;
            _disposed = disposed;
        }

        public string Name => TransportType.ToString();
        public TransportType TransportType { get; }
        public bool IsSupported => true;

        public ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default)
        {
            _attempts?.Add(TransportType);
            if (_failConnect)
                throw new IOException($"Scripted {TransportType} connection failure.");
            return ValueTask.FromResult<IConnection>(new ScriptedConnection(TransportType.ToString()));
        }

        public ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            _disposed?.Add(TransportType);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancellationBlockingTransport : ITransport
    {
        private readonly ICollection<TransportType> _attempts;
        private readonly ICollection<TransportType> _disposed;

        public CancellationBlockingTransport(
            TransportType transportType,
            ICollection<TransportType> attempts,
            ICollection<TransportType> disposed)
        {
            TransportType = transportType;
            _attempts = attempts;
            _disposed = disposed;
        }

        public string Name => TransportType.ToString();
        public TransportType TransportType { get; }
        public bool IsSupported => true;

        public async ValueTask<IConnection> ConnectAsync(
            string endpoint, CancellationToken ct = default)
        {
            _attempts.Add(TransportType);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The scripted timeout transport unexpectedly completed.");
        }

        public ValueTask<IConnection> ListenAsync(
            string endpoint, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            _disposed.Add(TransportType);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedConnection : IConnection
    {
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        private int _disposed;

        public ScriptedConnection(string connectionId) => ConnectionId = connectionId;

        public string ConnectionId { get; }
        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;
        public bool IsConnected => Volatile.Read(ref _disposed) == 0;
        public event EventHandler<string>? Disconnected;
        public ValueTask FlushAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _input.Writer.CompleteAsync();
            await _input.Reader.CompleteAsync();
            await _output.Writer.CompleteAsync();
            await _output.Reader.CompleteAsync();
            Disconnected?.Invoke(this, "Disposed");
        }
    }
}
