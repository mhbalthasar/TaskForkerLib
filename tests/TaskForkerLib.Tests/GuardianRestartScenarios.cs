using System.Collections.Concurrent;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Configuration;

internal static class GuardianRestartScenarios
{
    public static async Task RunAsync()
    {
        var endpoint = $"tcp://127.0.0.1/guardian-restart-{Guid.NewGuid():N}";
        var config = new GuardConfig
        {
            Server = { Endpoint = endpoint, MaxClients = 4 },
            Client = { ServerEndpoint = endpoint, AutoTerminateOnLost = false },
            Guardian =
            {
                HeartbeatIntervalMs = 25,
                DeadThresholdMs = 250,
                RestartClientOnLoss = true,
                RestartMaxAttempts = 3,
                RestartInitialDelayMs = 5,
                RestartMaxDelayMs = 20,
                RestartBackoffFactor = 2,
            },
        };

        await using var server = TaskForkerLib.TaskForker.CreateServer()
            .UseTransport(TransportType.TcpLoopback)
            .LoadConfig(config)
            .Build();

        var attempts = new ConcurrentQueue<int>();
        var failures = new ConcurrentQueue<ClientRestartEvent>();
        var restarted = new TaskCompletionSource<ClientRestartEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskForkerLib.Guardian.ClientGuardian? replacement = null;
        server.ClientRestartHandler = async (attempt, cancellationToken) =>
        {
            attempts.Enqueue(attempt);
            if (attempt != 3)
                return false;

            replacement = TaskForkerLib.TaskForker.CreateClient()
                .UseTransport(TransportType.TcpLoopback)
                .LoadConfig(config)
                .Build();
            replacement.AutoTerminateOnLost = false;
            await replacement.ConnectAsync(endpoint, cancellationToken);
            return true;
        };
        server.ClientRestartFailed += (_, item) => failures.Enqueue(item);
        server.ClientRestarted += (_, item) => restarted.TrySetResult(item);

        await server.StartAsync();

        // A protocol-level disconnect is intentional and must not launch a replacement.
        await using (var graceful = TaskForkerLib.TaskForker.CreateClient()
            .UseTransport(TransportType.TcpLoopback)
            .LoadConfig(config)
            .Build())
        {
            graceful.AutoTerminateOnLost = false;
            await graceful.ConnectAsync(endpoint);
            await WaitUntilAsync(() => server.ConnectedClients.Count == 1, TimeSpan.FromSeconds(2));
            await graceful.StopAsync();
            await WaitUntilAsync(() => server.ConnectedClients.Count == 0, TimeSpan.FromSeconds(2));
            await Task.Delay(75);
            Assert(attempts.IsEmpty, "A graceful disconnect triggered client restart.");
        }

        await using (var failed = TaskForkerLib.TaskForker.CreateClient()
            .UseTransport(TransportType.TcpLoopback)
            .LoadConfig(config)
            .Build())
        {
            failed.AutoTerminateOnLost = false;
            await failed.ConnectAsync(endpoint);
            await WaitUntilAsync(() => server.ConnectedClients.Count == 1, TimeSpan.FromSeconds(2));

            // Dispose only the channel: no Disconnect frame is sent, so the server
            // observes the same transport failure as a killed or crashed process.
            await failed.Channel!.DisposeAsync();
            var result = await restarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert(result.Attempt == 3, "The configured successful restart attempt was not reported.");
            Assert(attempts.SequenceEqual([1, 2, 3]), "Restart attempts were not ordered or bounded.");
            await WaitUntilAsync(() => failures.Count == 2, TimeSpan.FromSeconds(1));
            Assert(failures.Count == 2 && failures.All(x => x.WillRetry),
                "Intermediate restart failures were not observable as retryable failures.");
        }

        if (replacement != null)
            await replacement.DisposeAsync();
        await server.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Guardian restart condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
