using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Sockets;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Configuration;
using TaskForkerLib.Launcher;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;

var tests = new (string Name, Func<Task> Run)[]
{
    ("named pipe channel probe", NamedPipeProbeScenarios.RunAsync),
    ("guardian and transport completion", GuardianTransportCompletionScenarios.RunAsync),
    ("remoting contract completion", RemotingCompletionScenarios.RunAllAsync),
    ("path conversion and config", TestPathAndConfig),
    ("framing validation", TestFraming),
    ("bidirectional rpc and nested callback", TestRpc),
    ("remote reflection and lifetime", TestReflection),
    ("disconnect cleanup and disposed guards", TestDisconnectCleanup),
    ("reliable ordered UDP transport", TestReliableUdp),
    ("shared memory transport", TestSharedMemory),
    ("guardian multi-client lifecycle", TestGuardian),
    ("guardian restart policy", GuardianRestartScenarios.RunAsync),
    ("environment virtualization completion", EnvironmentCompletionScenarios.RunAsync),
    ("environment handshake publication", EnvironmentHandshakeScenarios.RunAsync),
};

var testFilters = args
    .Where(argument => argument.StartsWith("--test=", StringComparison.OrdinalIgnoreCase))
    .Select(argument => argument["--test=".Length..])
    .Where(filter => filter.Length > 0)
    .ToArray();
foreach (var test in tests.Where(test => testFilters.Length == 0 ||
             testFilters.Any(filter => test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))))
{
    Console.WriteLine($"RUN  {test.Name}");
    await test.Run().WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine($"PASS {test.Name}");
}

static Task TestPathAndConfig()
{
    var native = new PathConverter(new VirtualEnvironmentInfo());
    Assert(native.ToHost("/tmp/a") == "/tmp/a");
    var wine = new PathConverter(new VirtualEnvironmentInfo { Kind = VirtualEnvironmentKind.Wine });
    Assert(wine.ToHost("Z:\\tmp\\a") == "/tmp/a");
    Assert(wine.ToGuest("/tmp/a") == "Z:\\tmp\\a");
    var winePrefix = Path.Combine(Path.GetTempPath(), "taskforker-wine");
    var prefixedWine = new PathConverter(new VirtualEnvironmentInfo
    {
        Kind = VirtualEnvironmentKind.Wine,
        WinePrefix = winePrefix,
    });
    var wineHostPath = Path.Combine(winePrefix, "drive_c", "work", "a.txt");
    Assert(prefixedWine.ToHost("C:\\work\\a.txt") == wineHostPath);
    Assert(prefixedWine.ToGuest(wineHostPath) == "C:\\work\\a.txt");
    var wsl = new PathConverter(new VirtualEnvironmentInfo { Kind = VirtualEnvironmentKind.Wsl });
    Assert(wsl.ToHost("/mnt/c/work/a") == "C:\\work\\a");
    Assert(wsl.ToGuest("C:\\work\\a") == "/mnt/c/work/a");
    var distroWsl = new PathConverter(new VirtualEnvironmentInfo
    {
        Kind = VirtualEnvironmentKind.Wsl,
        WslDistribution = "Ubuntu-24.04",
    });
    var wslHostPath = "\\\\wsl.localhost\\Ubuntu-24.04\\home\\demo\\a.txt";
    Assert(distroWsl.ToHost("/home/demo/a.txt") == wslHostPath);
    Assert(distroWsl.ToGuest(wslHostPath) == "/home/demo/a.txt");
    var box = new VirtualEnvironmentInfo
    {
        Kind = VirtualEnvironmentKind.Box64,
        Box64Path = "box64",
        Box64Args = "--trace 0",
    };
    Assert(box.BuildInvocation("client", "--arg").Arguments.SequenceEqual(["--trace", "0", "client", "--arg"]));

    var launchConfig = new GuardConfig();
    launchConfig.Launcher.ClientExecutable = Environment.ProcessPath
        ?? throw new InvalidOperationException("The current host executable is unavailable.");
    var launchPlan = new ProcessSpawner(launchConfig).CreateClientLaunchPlan();
    Assert(Path.IsPathFullyQualified(launchPlan.FileName) && File.Exists(launchPlan.FileName));
    launchConfig.Launcher.ClientExecutable = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}");
    try
    {
        _ = new ProcessSpawner(launchConfig).CreateClientLaunchPlan();
        throw new InvalidOperationException("Missing client executable passed launch validation.");
    }
    catch (FileNotFoundException) { }

    var json = Path.Combine(Path.GetTempPath(), $"taskforker-{Guid.NewGuid():N}.config");
    File.WriteAllText(json, "{\"client\":{\"needs_windows_vm\":true},\"launcher\":{\"env_vars\":{\"X\":\"1\"}}}");
    try
    {
        var config = ConfigLoader.LoadOrDefault(json);
        Assert(config.Client.NeedsWindowsVm && config.Launcher.EnvVars["X"] == "1");
    }
    finally { File.Delete(json); }

    var xml = Path.Combine(Path.GetTempPath(), $"taskforker-{Guid.NewGuid():N}.config");
    File.WriteAllText(xml, """
        <configuration>
          <taskforker>
            <server endpoint="taskforker://localhost/xml" max_clients="3">
              <runtime_paths><add key="wine" value="/opt/wine/bin/wine" /></runtime_paths>
            </server>
            <client needs_linux_vm="true" needs_x86_vm="true" />
            <launcher>
              <env_vars><add key="Y" value="2" /></env_vars>
              <server_runtime_paths><add key="box86" value="/opt/box86" /></server_runtime_paths>
            </launcher>
            <guardian environment_handshake_timeout_ms="250"
                      heartbeat_interval_ms="25" dead_threshold_ms="100"
                      restart_max_attempts="4" restart_initial_delay_ms="10"
                      restart_max_delay_ms="80" restart_backoff_factor="1.5"
                      restart_startup_grace_ms="75" />
          </taskforker>
        </configuration>
        """);
    try
    {
        var config = ConfigLoader.LoadOrDefault(xml);
        Assert(config.Server.Endpoint.EndsWith("/xml", StringComparison.Ordinal));
        Assert(config.Server.MaxClients == 3 && config.Server.RuntimePaths["wine"] == "/opt/wine/bin/wine");
        Assert(config.Client.NeedsLinuxVm && config.Client.NeedsX86Vm);
        Assert(config.Launcher.EnvVars["Y"] == "2" && config.Launcher.ServerRuntimePaths["box86"] == "/opt/box86");
        Assert(config.Guardian.EnvironmentHandshakeTimeoutMs == 250);
        Assert(config.Guardian.HeartbeatIntervalMs == 25 && config.Guardian.DeadThresholdMs == 100);
        Assert(config.Guardian.RestartMaxAttempts == 4 && config.Guardian.RestartInitialDelayMs == 10);
        Assert(config.Guardian.RestartMaxDelayMs == 80 && config.Guardian.RestartBackoffFactor == 1.5);
        Assert(config.Guardian.RestartStartupGraceMs == 75);
    }
    finally { File.Delete(xml); }
    return Task.CompletedTask;
}

static Task TestFraming()
{
    var frame = MessageFramer.Encode(MessageType.Ping, 7, [1, 2]);
    var sequence = new System.Buffers.ReadOnlySequence<byte>(frame);
    Assert(MessageFramer.TryParseFrame(sequence, out var type, out var id, out var payload));
    Assert(type == MessageType.Ping && id == 7 && payload.Length == 2);
    var malformed = frame.ToArray();
    BitConverter.GetBytes(99).CopyTo(malformed, 9);
    Assert(!MessageFramer.TryParseFrame(new System.Buffers.ReadOnlySequence<byte>(malformed), out _, out _, out _));
    return Task.CompletedTask;
}

static async Task TestRpc()
{
    var (left, right) = InMemoryConnection.Pair();
    var serverManager = new RemoteObjectManager();
    serverManager.RegisterService("calc", new Calculator());
    await using var server = new ObjectChannel(left, serverManager);
    await using var client = new ObjectChannel(right, new RemoteObjectManager());
    server.StartReading();
    client.StartReading();

    var handle = await client.LookupServiceAsync("calc");
    Assert(handle.HasValue);
    var proxy = client.ProxyGenerator.CreateProxy<ICalculator>(handle!.Value);
    Assert(((IRemoteProxy)proxy).InterfaceType == typeof(ICalculator));
    Assert(proxy.Add(2, 3) == 5);
    Assert(await proxy.AddAsync(4, 5) == 9);
    var concurrent = await Task.WhenAll(Enumerable.Range(0, 128)
        .Select(value => proxy.AddAsync(value, value + 1)));
    Assert(concurrent.Select((result, index) => result == index * 2 + 1).All(static valid => valid));
    Assert(proxy.Value == 10);
    proxy.Value = 12;
    Assert(proxy.Value == 12);
    Assert(proxy.Apply(3, x => x + 4) == 7);
    Assert(proxy.IsDummy(new Reflectable()));
    Assert(proxy.IsDummy(new SerializableButMutable { Value = 5 }));
    Assert(proxy.DescribeObject(new ImmutableSnapshot(5)) == nameof(ImmutableSnapshot));
    Assert((string)proxy.EchoObject(false) == "inline-object");
    await using (var remoteObject = (DummyObject)proxy.EchoObject(true))
        Assert((await remoteObject.GetRemoteTypeNameAsync()).Contains(nameof(Reflectable), StringComparison.Ordinal));

    var eventResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    void Handler(int value) => eventResult.TrySetResult(value);
    proxy.Changed += Handler;
    proxy.Raise(42);
    Assert(await eventResult.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 42);
    proxy.Changed -= Handler;

    var callbackCount = 0;
    void FirstHandler(int _) => Interlocked.Increment(ref callbackCount);
    void SecondHandler(int _) => Interlocked.Increment(ref callbackCount);
    proxy.Changed += FirstHandler;
    proxy.Changed += SecondHandler;
    proxy.Changed -= FirstHandler;
    proxy.Raise(43);
    await WaitUntil(() => Volatile.Read(ref callbackCount) == 1, TimeSpan.FromSeconds(2));
    proxy.Changed -= SecondHandler;
    proxy.Raise(44);
    await Task.Delay(100);
    Assert(Volatile.Read(ref callbackCount) == 1);

    var counter = proxy.CreateCounter(5);
    Assert(counter.Increment() == 6);
    var counterHandle = ((IRemoteProxy)counter).HandleId;
    await ((IRemoteProxy)counter).DisposeAsync();
    await Task.Delay(50);
    Assert(serverManager.Resolve(counterHandle) == null);

    var localProxy = server.ProxyGenerator.CreateProxy<ICalculator>(handle.Value);
    Assert(localProxy.Add(1, 1) == 2);
}

static async Task TestSharedMemory()
{
    var factory = TransportFactory.CreateDefault();
    await using (var defaultTransport = factory.CreateBest())
        Assert(defaultTransport.TransportType != TransportType.SharedMemory);
    await using (var singleClient = factory.CreateBestForSingleClient())
        Assert(singleClient.TransportType == TransportType.SharedMemory);
    await using (var zeroCopy = factory.CreateBestZeroCopy())
        Assert(zeroCopy.TransportType == TransportType.SharedMemory);

    var leaseEndpoint = $"taskforker://localhost/lease-{Guid.NewGuid():N}";
    await using (var leaseTransportA = new SharedMemoryTransport())
    await using (var leaseTransportB = new SharedMemoryTransport())
    await using (var leaseLeft = await leaseTransportA.ListenAsync(leaseEndpoint))
    await using (var leaseRight = await leaseTransportB.ConnectAsync(leaseEndpoint))
    {
        var leftLeases = (ISharedMemoryLeaseConnection)leaseLeft;
        var rightLeases = (ISharedMemoryLeaseConnection)leaseRight;
        var payload = Enumerable.Range(0, 32 * 1024)
            .Select(index => (byte)(index * 31)).ToArray();

        var readTask = leftLeases.AcquireReadLeaseAsync().AsTask();
        await using (var write = await rightLeases.AcquireWriteLeaseAsync(payload.Length))
        {
            payload.CopyTo(write.Memory);
            await write.CommitAsync();
        }
        await using (var read = await readTask.WaitAsync(TimeSpan.FromSeconds(2)))
            Assert(read.Memory.Span.SequenceEqual(payload));

        var reply = payload.AsSpan(0, 4096).ToArray();
        reply.AsSpan().Reverse();
        var replyReadTask = rightLeases.AcquireReadLeaseAsync().AsTask();
        await using (var write = await leftLeases.AcquireWriteLeaseAsync(reply.Length))
        {
            reply.CopyTo(write.Memory);
            await write.CommitAsync();
        }
        await using var replyRead = await replyReadTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(replyRead.Memory.Span.SequenceEqual(reply));
    }

    var endpoint = $"taskforker://localhost/test-{Guid.NewGuid():N}";
    await using var transportA = new SharedMemoryTransport();
    await using var transportB = new SharedMemoryTransport();
    await using var left = await transportA.ListenAsync(endpoint);
    await using var right = await transportB.ConnectAsync(endpoint);
    var manager = new RemoteObjectManager();
    manager.RegisterService("calc", new Calculator());
    await using var server = new ObjectChannel(left, manager);
    await using var client = new ObjectChannel(right, new RemoteObjectManager());
    server.StartReading();
    client.StartReading();
    var handle = await client.LookupServiceAsync("calc").AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(handle.HasValue);
    var sum = await Task.Run(() => client.ProxyGenerator.CreateProxy<ICalculator>(handle!.Value).Add(7, 8))
        .WaitAsync(TimeSpan.FromSeconds(3));
    Assert(sum == 15);
}

static async Task TestReliableUdp()
{
    var serverPort = ReserveUdpPort();
    var relayPort = ReserveUdpPort();
    while (relayPort == serverPort)
        relayPort = ReserveUdpPort();

    var options = new ReliableUdpOptions
    {
        RetransmitInterval = TimeSpan.FromMilliseconds(25),
        HandshakeTimeout = TimeSpan.FromSeconds(2),
        SendTimeout = TimeSpan.FromSeconds(2),
    };
    var serverEndpoint = $"udp://127.0.0.1:{serverPort}";
    var relayEndpoint = $"udp://127.0.0.1:{relayPort}";
    await using var serverTransport = new ReliableUdpTransport(options);
    await using var clientTransport = new ReliableUdpTransport(options);
    var acceptTask = serverTransport.ListenAsync(serverEndpoint).AsTask();
    await using var relay = new UdpFaultRelay(relayPort, serverPort);
    await using var client = await clientTransport.ConnectAsync(relayEndpoint);
    await using var server = await acceptTask.WaitAsync(TimeSpan.FromSeconds(2));

    var fragmented = Enumerable.Range(0, 64 * 1024)
        .Select(index => (byte)(index * 17 + 3)).ToArray();
    var fragmentedRead = ReadExactlyAsync(server.Input, fragmented.Length);
    await client.Output.WriteAsync(fragmented);
    await client.FlushAsync();
    Assert((await fragmentedRead.WaitAsync(TimeSpan.FromSeconds(2))).SequenceEqual(fragmented));
    Assert(relay.DroppedClientDataPackets == 1);
    Assert(relay.DuplicatedClientDataPackets == 1);
    await relay.InjectFutureClientMessagesAsync(options.MaxPendingReassemblies * 4);
    await Task.Delay(100);
    Assert(((ReliableUdpConnection)server).BufferedReceiveMessageCount == 0);

    var clientMessages = CreateOrderedMessages(0x31, 12, 2048);
    var serverMessages = CreateOrderedMessages(0xA7, 12, 3072);
    var expectedAtServer = clientMessages.SelectMany(value => value).ToArray();
    var expectedAtClient = serverMessages.SelectMany(value => value).ToArray();
    var readAtServer = ReadExactlyAsync(server.Input, expectedAtServer.Length);
    var readAtClient = ReadExactlyAsync(client.Input, expectedAtClient.Length);
    await Task.WhenAll(
        SendMessagesAsync(client, clientMessages),
        SendMessagesAsync(server, serverMessages),
        readAtServer,
        readAtClient);
    Assert(readAtServer.Result.SequenceEqual(expectedAtServer));
    Assert(readAtClient.Result.SequenceEqual(expectedAtClient));

    var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Disconnected += (_, _) => disconnected.TrySetResult(true);
    await client.DisposeAsync();
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!server.IsConnected);
    Assert(relay.DroppedClientClosePackets == 1);
    Assert(relay.DroppedServerCloseAckPackets == 1);

    await using var secondClientTransport = new ReliableUdpTransport(options);
    await using var thirdClientTransport = new ReliableUdpTransport(options);
    var secondAccept = serverTransport.ListenAsync(serverEndpoint).AsTask();
    var thirdAccept = serverTransport.ListenAsync(serverEndpoint).AsTask();
    var secondConnect = secondClientTransport.ConnectAsync(serverEndpoint).AsTask();
    var thirdConnect = thirdClientTransport.ConnectAsync(serverEndpoint).AsTask();
    await Task.WhenAll(secondConnect, thirdConnect, secondAccept, thirdAccept);
    await using var secondClient = secondConnect.Result;
    await using var thirdClient = thirdConnect.Result;
    await using var acceptedA = secondAccept.Result;
    await using var acceptedB = thirdAccept.Result;
    Assert(ConnectionSession(secondClient) != ConnectionSession(thirdClient));
    var secondServer = ConnectionSession(acceptedA) == ConnectionSession(secondClient)
        ? acceptedA : acceptedB;
    var thirdServer = ReferenceEquals(secondServer, acceptedA) ? acceptedB : acceptedA;
    Assert(ConnectionSession(secondServer) == ConnectionSession(secondClient));
    Assert(ConnectionSession(thirdServer) == ConnectionSession(thirdClient));

    var secondPayload = CreateOrderedMessages(0x11, 1, 8192)[0];
    var thirdPayload = CreateOrderedMessages(0x77, 1, 9216)[0];
    var secondRead = ReadExactlyAsync(secondServer.Input, secondPayload.Length);
    var thirdRead = ReadExactlyAsync(thirdServer.Input, thirdPayload.Length);
    await Task.WhenAll(
        SendMessagesAsync(secondClient, [secondPayload]),
        SendMessagesAsync(thirdClient, [thirdPayload]),
        secondRead,
        thirdRead);
    Assert(secondRead.Result.SequenceEqual(secondPayload));
    Assert(thirdRead.Result.SequenceEqual(thirdPayload));

    var unavailablePort = ReserveUdpPort();
    await using var timeoutTransport = new ReliableUdpTransport(new ReliableUdpOptions
    {
        RetransmitInterval = TimeSpan.FromMilliseconds(20),
        HandshakeTimeout = TimeSpan.FromMilliseconds(150),
    });
    var timedOut = false;
    try
    {
        await timeoutTransport.ConnectAsync($"udp://127.0.0.1:{unavailablePort}");
    }
    catch (TimeoutException)
    {
        timedOut = true;
    }
    Assert(timedOut);
}

static string ConnectionSession(IConnection connection) =>
    connection.ConnectionId.Split(':', StringSplitOptions.RemoveEmptyEntries)[1];

static byte[][] CreateOrderedMessages(byte seed, int count, int length)
{
    return Enumerable.Range(0, count).Select(messageIndex =>
    {
        var message = new byte[length];
        BitConverter.TryWriteBytes(message, messageIndex);
        for (var index = sizeof(int); index < message.Length; index++)
            message[index] = (byte)(seed + messageIndex * 13 + index * 7);
        return message;
    }).ToArray();
}

static async Task SendMessagesAsync(IConnection connection, IEnumerable<byte[]> messages)
{
    foreach (var message in messages)
    {
        await connection.Output.WriteAsync(message);
        await connection.FlushAsync();
    }
}

static async Task<byte[]> ReadExactlyAsync(PipeReader reader, int length)
{
    var result = new byte[length];
    var offset = 0;
    while (offset < length)
    {
        var read = await reader.ReadAsync();
        var buffer = read.Buffer;
        var take = Math.Min(buffer.Length, length - offset);
        var consumed = buffer.GetPosition(take);
        buffer.Slice(0, take).CopyTo(result.AsSpan(offset));
        offset += checked((int)take);
        reader.AdvanceTo(consumed, buffer.End);
        if (read.IsCompleted && take == 0)
            throw new EndOfStreamException($"Connection ended after {offset} of {length} bytes.");
    }
    return result;
}

static int ReserveUdpPort()
{
    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    return ((IPEndPoint)socket.LocalEndPoint!).Port;
}

static async Task TestGuardian()
{
    if (!OperatingSystem.IsWindows()) return;
    var endpoint = $"taskforker://localhost/guardian-{Guid.NewGuid():N}";
    var config = new GuardConfig
    {
        Server = { Endpoint = endpoint, MaxClients = 4 },
        Guardian = { HeartbeatIntervalMs = 50, DeadThresholdMs = 500 },
        Client = { AutoTerminateOnLost = false },
    };
    await using var server = TaskForkerLib.TaskForker.CreateServer()
        .UseTransport(TransportType.NamedPipe).LoadConfig(config)
        .RegisterService<ICalculator>("calc", new Calculator()).Build();
    await using var client1 = TaskForkerLib.TaskForker.CreateClient()
        .UseTransport(TransportType.NamedPipe).LoadConfig(config).Build();
    await using var client2 = TaskForkerLib.TaskForker.CreateClient()
        .UseTransport(TransportType.NamedPipe).LoadConfig(config).Build();
    client1.AutoTerminateOnLost = false;
    client2.AutoTerminateOnLost = false;
    server.ClientDisconnected += (_, item) =>
        Console.WriteLine($"  guardian: server disconnected {item.ClientId} ({item.Reason})");
    client1.PeerLost += (_, reason) =>
        Console.WriteLine($"  guardian: client 1 lost server ({reason})");
    client2.PeerLost += (_, reason) =>
        Console.WriteLine($"  guardian: client 2 lost server ({reason})");

    Console.WriteLine("  guardian: start server");
    await server.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("  guardian: connect client 1");
    await client1.ConnectAsync(endpoint).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Assert((await client1.Channel!.LookupServiceAsync("calc").AsTask()
        .WaitAsync(TimeSpan.FromSeconds(5))).HasValue);
    Console.WriteLine("  guardian: client 1 initial lookup complete");
    Console.WriteLine("  guardian: connect client 2");
    await client2.ConnectAsync(endpoint).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine($"  guardian: both clients connected; server count={server.ConnectedClients.Count}");
    await WaitUntil(() => server.ConnectedClients.Count == 2, TimeSpan.FromSeconds(2));
    Console.WriteLine("  guardian: server published both clients");
    Assert((await client1.Channel!.LookupServiceAsync("calc").AsTask()
        .WaitAsync(TimeSpan.FromSeconds(5))).HasValue);
    Console.WriteLine("  guardian: client 1 lookup complete");
    Assert((await client2.Channel!.LookupServiceAsync("calc").AsTask()
        .WaitAsync(TimeSpan.FromSeconds(5))).HasValue);
    Console.WriteLine("  guardian: client 2 lookup complete");
    await client1.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("  guardian: client 1 stopped");
    await WaitUntil(() => server.ConnectedClients.Count == 1, TimeSpan.FromSeconds(2));
    await client2.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("  guardian: client 2 stopped");
    await server.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("  guardian: server stopped");
}

static async Task WaitUntil(Func<bool> predicate, TimeSpan timeout)
{
    var stop = DateTime.UtcNow + timeout;
    while (!predicate())
    {
        if (DateTime.UtcNow >= stop) throw new TimeoutException("Condition was not reached.");
        await Task.Delay(20);
    }
}

static async Task TestReflection()
{
    var (left, right) = InMemoryConnection.Pair();
    var manager = new RemoteObjectManager();
    var target = new Reflectable();
    var handle = manager.Register("target", target);
    await using var server = new ObjectChannel(left, manager);
    await using var client = new ObjectChannel(right, new RemoteObjectManager());
    server.StartReading();
    client.StartReading();

    var dummy = new DummyObject(client, handle);
    Assert((await dummy.GetRemoteTypeNameAsync()).Contains(nameof(Reflectable), StringComparison.Ordinal));
    Assert((await dummy.GetRemoteTypesAsync()).Length > 0);
    Assert(await dummy.IsAsync<ReflectableBase>());
    Assert((int)(await RemoteInvoker.GetFieldAsync(client, handle, nameof(Reflectable.Number), typeof(int)))! == 3);
    await RemoteInvoker.SetFieldAsync(client, handle, nameof(Reflectable.Number), 8);
    Assert(target.Number == 8);

    Assert(!TypeClassifier.Default.IsByValueType(typeof(SerializableButMutable)));
    Assert(TypeClassifier.Default.IsByValueType(typeof(ImmutableSnapshot)));

    var typeInfo = await dummy.GetRemoteTypeInfoAsync();
    Assert(typeInfo.Name == nameof(Reflectable));
    Assert(typeInfo.CustomAttributes.Any(attribute =>
        attribute.AttributeTypeName.Contains(nameof(ReflectionMarkerAttribute), StringComparison.Ordinal)));
    var members = await dummy.GetRemoteMembersAsync(BindingFlags.Instance | BindingFlags.Public);
    var markedMethod = members.Single(member => member.Name == nameof(Reflectable.Marked));
    Assert(markedMethod.Kind == RemoteMemberKind.Method && markedMethod.Parameters.Length == 1);
    var memberAttributes = await dummy.GetRemoteMemberCustomAttributesAsync(markedMethod);
    Assert(memberAttributes.Any(attribute =>
        attribute.AttributeTypeName.Contains(nameof(ReflectionMarkerAttribute), StringComparison.Ordinal)));
    var inheritedMethod = members.Single(member => member.Name == nameof(Reflectable.Inherited));
    var declaredAttributes = await dummy.GetRemoteMemberCustomAttributesAsync(inheritedMethod, inherit: false);
    var inheritedAttributes = await dummy.GetRemoteMemberCustomAttributesAsync(inheritedMethod, inherit: true);
    var localInheritedAttributes = await RemoteInvoker.GetMemberCustomAttributesAsync(
        server, handle, inheritedMethod, inherit: true);
    Assert(!declaredAttributes.Any(IsReflectionMarker));
    Assert(inheritedAttributes.Count(IsReflectionMarker) == 1);
    Assert(localInheritedAttributes.Count(IsReflectionMarker) == 1);
    Assert(inheritedAttributes.Single(IsReflectionMarker).ConstructorArguments[0].Value == "base-method");

    Assert((string)(await dummy.InvokeAsync(nameof(Reflectable.Choose), typeof(string),
        [typeof(string)], null, [null]))! == "string:null");
    Assert((int)(await dummy.InvokeAsync(nameof(Reflectable.EchoGeneric), typeof(int),
        [typeof(int)], [typeof(int)], [37]))! == 37);
    Assert((int)(await RemoteInvoker.InvokeAsync(server, handle, nameof(Reflectable.Double), typeof(int),
        [typeof(int)], null, [4]))! == 8);

    await dummy.SetPropertyAsync(nameof(Reflectable.Label), typeof(string), "changed");
    Assert((string)(await dummy.GetPropertyAsync(nameof(Reflectable.Label), typeof(string)))! == "changed");
    await dummy.SetIndexedPropertyAsync("Item", typeof(string), "seven", [typeof(int)], [7]);
    Assert((string)(await dummy.GetIndexedPropertyAsync("Item", typeof(string), [typeof(int)], [7]))! == "seven");

    var eventResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    void Handler(int value) => eventResult.TrySetResult(value);
    await dummy.AddEventHandlerAsync(nameof(Reflectable.Changed), (Action<int>)Handler);
    await dummy.InvokeAsync(nameof(Reflectable.Raise), typeof(void), [typeof(int)], null, [19]);
    Assert(await eventResult.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 19);
    await dummy.RemoveEventHandlerAsync(nameof(Reflectable.Changed), (Action<int>)Handler);

    await using (var remoteDelegate = await dummy.CreateDelegateAsync<Func<int, int>>(
        nameof(Reflectable.Double), [typeof(int)]))
        Assert(remoteDelegate.Value(21) == 42);

    var created = await RemoteInvoker.CreateAsync(client, typeof(Reflectable),
        [typeof(int), typeof(string)], [11, null]);
    var createdHandle = created.HandleId;
    Assert((int)(await RemoteInvoker.GetFieldAsync(client, createdHandle,
        nameof(Reflectable.Number), typeof(int)))! == 11);
    var kept = await created.KeepAsync();
    await WaitUntil(() => manager.GetReferenceCount(createdHandle) == 2, TimeSpan.FromSeconds(2));
    await created.DisposeAsync();
    await WaitUntil(() => manager.GetReferenceCount(createdHandle) == 1, TimeSpan.FromSeconds(2));
    Assert(manager.Resolve(createdHandle) != null);
    await kept.DisposeAsync();
    await WaitUntil(() => manager.Resolve(createdHandle) == null, TimeSpan.FromSeconds(2));

    var concurrentOwner = await RemoteInvoker.CreateAsync(client, typeof(Reflectable));
    var concurrentHandle = concurrentOwner.HandleId;
    var concurrentKeeps = await Task.WhenAll(Enumerable.Range(0, 32)
        .Select(_ => concurrentOwner.KeepAsync().AsTask()));
    await Task.WhenAll(concurrentKeeps.Select(keep => keep.DisposeAsync().AsTask()));
    await concurrentOwner.DisposeAsync();
    await WaitUntil(() => manager.Resolve(concurrentHandle) == null, TimeSpan.FromSeconds(2));

    var (abandonedHandle, weakLease) = await CreateAbandonedRemoteObject(client);
    for (var attempt = 0; attempt < 5 && weakLease.IsAlive; attempt++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(20);
    }
    await WaitUntil(() => manager.Resolve(abandonedHandle) == null, TimeSpan.FromSeconds(2));
    await dummy.DisposeAsync();
}

static bool IsReflectionMarker(RemoteAttributeDescriptor attribute) =>
    attribute.AttributeTypeName.Contains(nameof(ReflectionMarkerAttribute), StringComparison.Ordinal);

static async Task TestDisconnectCleanup()
{
    var (ownerConnection, peerConnection) = InMemoryConnection.Pair();
    var ownerManager = new RemoteObjectManager();
    var peerManager = new RemoteObjectManager();
    var target = new Reflectable();
    var handle = ownerManager.Register(target);
    await using var owner = new ObjectChannel(ownerConnection, ownerManager);
    await using var peer = new ObjectChannel(peerConnection, peerManager);
    owner.StartReading();
    peer.StartReading();

    var dummy = new DummyObject(peer, handle);
    await WaitUntil(() => ownerManager.GetReferenceCount(handle) == 1, TimeSpan.FromSeconds(2));
    Action<int> eventHandler = _ => { };
    await dummy.AddEventHandlerAsync(nameof(Reflectable.Changed), eventHandler);
    await WaitUntil(() => target.SubscriberCount == 1, TimeSpan.FromSeconds(2));

    Action<int> callback = _ => { };
    await dummy.InvokeAsync(nameof(Reflectable.StoreCallback), typeof(void),
        [typeof(Action<int>)], null, [callback]);
    Assert(peerManager.TryGetHandle(callback, out var callbackHandle));
    await WaitUntil(() => peerManager.GetReferenceCount(callbackHandle) == 1, TimeSpan.FromSeconds(2));

    // Simulate a transport/process loss: no ObjectDestroy or protocol Disconnect is sent.
    await peerConnection.DisposeAsync();
    await ownerConnection.DisposeAsync();
    await WaitUntil(() => ownerManager.Resolve(handle) == null, TimeSpan.FromSeconds(2));
    await WaitUntil(() => peerManager.Resolve(callbackHandle) == null, TimeSpan.FromSeconds(2));
    Assert(target.SubscriberCount == 0);
    GC.KeepAlive(dummy);
    GC.KeepAlive(callback);

    var (ackOwnerConnection, ackPeerConnection) = InMemoryConnection.Pair();
    await using var ackOwner = new ObjectChannel(ackOwnerConnection, new RemoteObjectManager());
    await using var ackPeer = new ObjectChannel(ackPeerConnection, new RemoteObjectManager());
    ackOwner.StartReading();
    ackPeer.StartReading();
    Assert(await ackPeer.DisconnectAsync(TimeSpan.FromSeconds(1)));
    await WaitUntil(() => ackOwner.RemoteRequestedDisconnect, TimeSpan.FromSeconds(1));

    var (guardOwnerConnection, guardPeerConnection) = InMemoryConnection.Pair();
    var guardManager = new RemoteObjectManager();
    var guardTarget = new Reflectable();
    var guardHandle = guardManager.Register(guardTarget);
    await using var guardOwner = new ObjectChannel(guardOwnerConnection, guardManager);
    await using var guardPeer = new ObjectChannel(guardPeerConnection, new RemoteObjectManager());
    guardOwner.StartReading();
    guardPeer.StartReading();
    var disposedDummy = new DummyObject(guardPeer, guardHandle);
    await WaitUntil(() => guardManager.GetReferenceCount(guardHandle) == 1, TimeSpan.FromSeconds(1));
    await disposedDummy.AddEventHandlerAsync(nameof(Reflectable.Changed), (Action<int>)(_ => { }));
    await WaitUntil(() => guardTarget.SubscriberCount == 1, TimeSpan.FromSeconds(1));
    await disposedDummy.DisposeAsync();
    Assert(disposedDummy.IsDisposed);
    await WaitUntil(() => guardTarget.SubscriberCount == 0, TimeSpan.FromSeconds(1));
    await AssertThrowsAsync<ObjectDisposedException>(
        async () => await disposedDummy.GetRemoteTypeInfoAsync());
    await AssertThrowsAsync<ObjectDisposedException>(
        async () => await disposedDummy.InvokeAsync(nameof(Reflectable.Double), typeof(int), 1));

    var counterHandle = guardManager.Register(new Counter(0));
    var localProxy = guardOwner.ProxyGenerator.CreateProxy<ICounter>(counterHandle);
    await ((IRemoteProxy)localProxy).DisposeAsync();
    Assert(((IRemoteProxy)localProxy).IsDisposed);
    AssertThrows<ObjectDisposedException>(() => localProxy.Increment());
}

static async Task AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static void AssertThrows<TException>(Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static async Task<(RemoteHandleId Handle, WeakReference Weak)> CreateAbandonedRemoteObject(ObjectChannel channel)
{
    var value = await RemoteInvoker.CreateAsync(channel, typeof(Reflectable));
    await WaitUntil(() => value.IsDisposed || value.HandleId != RemoteHandleId.None, TimeSpan.FromSeconds(1));
    return (value.HandleId, new WeakReference(value));
}

static void Assert(bool value)
{
    if (!value) throw new InvalidOperationException("Assertion failed.");
}

public interface ICalculator
{
    int Add(int a, int b);
    Task<int> AddAsync(int a, int b);
    int Value { get; set; }
    int Apply(int value, Func<int, int> callback);
    event Action<int>? Changed;
    void Raise(int value);
    bool IsDummy(object value);
    string DescribeObject(object value);
    ICounter CreateCounter(int initial);
    object EchoObject(bool complex);
}

public interface ICounter { int Increment(); }

public sealed class Calculator : ICalculator
{
    public int Value { get; set; } = 10;
    public int Add(int a, int b) => a + b;
    public Task<int> AddAsync(int a, int b) => Task.FromResult(a + b);
    public int Apply(int value, Func<int, int> callback) => callback(value);
    public bool IsDummy(object value) => value is DummyObject;
    public string DescribeObject(object value) => value.GetType().Name;
    public event Action<int>? Changed;
    public void Raise(int value) => Changed?.Invoke(value);
    public ICounter CreateCounter(int initial) => new Counter(initial);
    public object EchoObject(bool complex) => complex ? new Reflectable() : "inline-object";
}

public sealed class Counter(int value) : ICounter
{
    private int _value = value;
    public int Increment() => ++_value;
}

public abstract class ReflectableBase
{
    [ReflectionMarker("base-method", Level = 4)]
    public virtual int Inherited(int value) => value;
}

[ReflectionMarker("type", Level = 2)]
public sealed class Reflectable : ReflectableBase
{
    public int Number = 3;
    private readonly Dictionary<int, string> _items = new();

    public Reflectable()
    {
    }

    public Reflectable(int number, string? label)
    {
        Number = number;
        Label = label ?? "null-label";
    }

    public string Label { get; set; } = "initial";
    public string this[int index]
    {
        get => _items.GetValueOrDefault(index, "missing");
        set => _items[index] = value;
    }

    public event Action<int>? Changed;
    public int SubscriberCount => Changed?.GetInvocationList().Length ?? 0;
    public Action<int>? StoredCallback { get; private set; }

    public string Choose(string? value) => $"string:{value ?? "null"}";
    public string Choose(object? value) => $"object:{value ?? "null"}";
    public T EchoGeneric<T>(T value) => value;
    public int Double(int value) => value * 2;
    public void Raise(int value) => Changed?.Invoke(value);
    public void StoreCallback(Action<int> callback) => StoredCallback = callback;
    public override int Inherited(int value) => value + 1;

    [ReflectionMarker("method", Level = 3)]
    public int Marked(int value) => value;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class ReflectionMarkerAttribute(string name) : Attribute
{
    public string Name { get; } = name;
    public int Level { get; set; }
}

[MemoryPack.MemoryPackable]
public partial class SerializableButMutable
{
    public int Value { get; set; }
}

[MemoryPack.MemoryPackable]
[RemoteByValue]
public readonly partial record struct ImmutableSnapshot(int Value);

internal sealed class InMemoryConnection : IConnection
{
    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private int _disposed;
    public string ConnectionId { get; }
    public PipeReader Input => _input;
    public PipeWriter Output => _output;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0;
    public event EventHandler<string>? Disconnected;

    private InMemoryConnection(string id, PipeReader input, PipeWriter output)
    {
        ConnectionId = id;
        _input = input;
        _output = output;
    }

    public static (InMemoryConnection Left, InMemoryConnection Right) Pair()
    {
        var leftToRight = new Pipe();
        var rightToLeft = new Pipe();
        return (new("left", rightToLeft.Reader, leftToRight.Writer),
            new("right", leftToRight.Reader, rightToLeft.Writer));
    }

    public async ValueTask FlushAsync(CancellationToken ct = default) => await _output.FlushAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _output.CompleteAsync();
        await _input.CompleteAsync();
        Disconnected?.Invoke(this, "disposed");
    }
}
