using System.Net;
using System.Net.Sockets;
using TaskForkerLib.Configuration;
using TaskForkerLib.Guardian;
using TaskForkerLib.Launcher;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;

internal static class EnvironmentHandshakeScenarios
{
    public static async Task RunAsync()
    {
        var previousDescriptor = Environment.GetEnvironmentVariable(
            VirtualEnvironmentContext.DescriptorVariable);
        var clientEnvironment = new VirtualEnvironmentInfo
        {
            Kind = VirtualEnvironmentKind.Wine | VirtualEnvironmentKind.Box64,
            WinePrefix = "/home/demo/.wine",
            Box64Path = "/opt/box64/bin/box64",
            HostRoot = "/srv/shared",
            GuestRoot = "C:\\shared",
        };
        Environment.SetEnvironmentVariable(
            VirtualEnvironmentContext.DescriptorVariable,
            VirtualEnvironmentContext.Encode(clientEnvironment));

        try
        {
            var endpoint = $"taskforker://127.0.0.1:{GetAvailablePort()}/environment-handshake";
            var config = new GuardConfig();
            config.Server.RuntimePaths["wine"] = "/server/runtime/wine";
            config.Server.RuntimePaths["box64"] = "/server/runtime/box64";
            config.Guardian.HeartbeatIntervalMs = 25;
            config.Guardian.DeadThresholdMs = 1000;

            await using var server = new ServerGuardian(
                new TcpLoopbackTransport(), new RemoteObjectManager(), config: config)
            {
                Endpoint = endpoint,
                RestartClientOnLoss = false,
            };
            await using var client = new ClientGuardian(
                new TcpLoopbackTransport(), new RemoteObjectManager(), config: config)
            {
                AutoTerminateOnLost = false,
            };

            var serverPublished = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, clientId) =>
            {
                try
                {
                    var converter = server.GetPathConverter(clientId);
                    Assert(converter.Environment.Kind == clientEnvironment.Kind,
                        "Server published the client before receiving its environment descriptor.");
                    Assert(converter.ToHost("C:\\shared\\data\\a.txt") ==
                           "/srv/shared/data/a.txt",
                        "Server-side client path conversion used incomplete environment data.");
                    serverPublished.TrySetResult(clientId);
                }
                catch (Exception exception)
                {
                    serverPublished.TrySetException(exception);
                }
            };

            var clientPublished = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.Connected += (_, _) =>
            {
                try
                {
                    Assert(client.RemoteRuntimePaths.GetValueOrDefault("wine") ==
                           "/server/runtime/wine",
                        "Client published Connected before receiving server runtime paths.");
                    clientPublished.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    clientPublished.TrySetException(exception);
                }
            };

            await server.StartAsync();
            await ConnectWithRetryAsync(client, endpoint, TimeSpan.FromSeconds(5));

            Assert(client.RemoteRuntimePaths.GetValueOrDefault("box64") ==
                   "/server/runtime/box64",
                "ConnectAsync returned before server environment negotiation completed.");
            await clientPublished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var connectedClientId = await serverPublished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert(server.ConnectedClients.Contains(connectedClientId),
                "Negotiated client was not retained by the server guardian.");

            await client.StopAsync();
            await server.StopAsync();
            await VerifyClientRejectsSilentServerAsync();
            await VerifyServerRecoversAfterSilentClientAsync(clientEnvironment);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                VirtualEnvironmentContext.DescriptorVariable, previousDescriptor);
        }
    }

    private static async Task VerifyClientRejectsSilentServerAsync()
    {
        var port = GetAvailablePort();
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var accepted = listener.AcceptTcpClientAsync();
        await using var client = new ClientGuardian(
            new TcpLoopbackTransport(), new RemoteObjectManager())
        {
            AutoTerminateOnLost = false,
            EnvironmentHandshakeTimeout = TimeSpan.FromMilliseconds(150),
        };
        var connected = false;
        client.Connected += (_, _) => connected = true;

        var endpoint = $"taskforker://127.0.0.1:{port}/silent-server";
        await AssertThrowsAsync<TimeoutException>(
            () => client.ConnectAsync(endpoint).AsTask(),
            "A server that omitted its environment descriptor was published as connected.");
        using var silentPeer = await accepted.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(!connected && !client.IsRunning && client.Channel == null,
            "Failed client environment negotiation left a published or running connection.");
    }

    private static async Task VerifyServerRecoversAfterSilentClientAsync(
        VirtualEnvironmentInfo clientEnvironment)
    {
        var port = GetAvailablePort();
        var endpoint = $"taskforker://127.0.0.1:{port}/silent-client";
        var config = new GuardConfig();
        config.Guardian.EnvironmentHandshakeTimeoutMs = 150;
        config.Guardian.HeartbeatIntervalMs = 25;
        config.Guardian.DeadThresholdMs = 1000;
        await using var server = new ServerGuardian(
            new TcpLoopbackTransport(), new RemoteObjectManager(), config: config)
        {
            Endpoint = endpoint,
            RestartClientOnLoss = false,
        };
        var publishCount = 0;
        var published = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientConnected += (_, clientId) =>
        {
            Interlocked.Increment(ref publishCount);
            try
            {
                Assert(server.GetPathConverter(clientId).Environment.Kind == clientEnvironment.Kind,
                    "Recovered server published incomplete client environment data.");
                published.TrySetResult(true);
            }
            catch (Exception exception)
            {
                published.TrySetException(exception);
            }
        };

        await server.StartAsync();
        using var silentClient = new TcpClient();
        await silentClient.ConnectAsync(IPAddress.Loopback, port);
        await using var validClient = new ClientGuardian(
            new TcpLoopbackTransport(), new RemoteObjectManager(), config: config)
        {
            AutoTerminateOnLost = false,
        };
        await ConnectWithRetryAsync(validClient, endpoint, TimeSpan.FromSeconds(3));
        await published.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(Volatile.Read(ref publishCount) == 1,
            "The server published a client that did not complete environment negotiation.");
    }

    private static async Task ConnectWithRetryAsync(
        ClientGuardian client, string endpoint, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await client.ConnectAsync(endpoint);
                return;
            }
            catch (Exception exception)
            {
                lastError = exception;
                await Task.Delay(25);
            }
        }

        throw new TimeoutException($"Could not connect to {endpoint}.", lastError);
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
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
}
