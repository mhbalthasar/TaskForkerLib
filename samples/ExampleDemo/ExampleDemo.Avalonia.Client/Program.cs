using Avalonia;

namespace ExampleDemo.Avalonia.Client;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--smoke-client", StringComparer.OrdinalIgnoreCase))
            return RunSmokeClientAsync(ArgumentValue(args, "--endpoint") ?? DemoClientSession.DefaultEndpoint)
                .GetAwaiter().GetResult();

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static async Task<int> RunSmokeClientAsync(string endpoint)
    {
        try
        {
            await using var session = new DemoClientSession();
            session.LogEmitted += Console.WriteLine;
            await ConnectWithRetryAsync(session, endpoint, TimeSpan.FromSeconds(15));

            Require(await session.AddAsync(19, 23) == 42, "ordinary RPC Add failed");
            Require(await session.EchoAsync("smoke") == "server:smoke", "ordinary RPC Echo failed");

            var callback = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.CallbackReceived += value => callback.TrySetResult(value);
            Require(await session.RegisterCallbackAsync("smoke-client") == "smoke-client",
                "callback registration failed");
            Require(await session.RoundTripAsync("mixedCase") == "smoke-client:MIXEDCASE",
                "nested bidirectional RPC failed");
            await session.SendCallbackAsync("server-to-client");
            Require(await callback.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "server-to-client",
                "server callback failed");

            await session.SelectServiceTargetAsync();
            var reflectionReport = await session.RunFullReflectionVerificationAsync();
            var expectedChecks = new[]
            {
                "type identity and assignability",
                "fields, properties and indexers",
                "overloads, generic method and ref/out",
                "delegate creation and reverse callback",
                "event add, callback and remove",
                "attributes and type/member metadata",
                "same-side RemoteInvoker fast path",
                "construction, Keep/Release, final Dispose and released guards",
            };
            foreach (var check in expectedChecks)
                Require(reflectionReport.Contains($"PASS {check}", StringComparison.Ordinal),
                    $"reflection verification did not complete: {check}");
            Console.WriteLine(reflectionReport);
            Console.WriteLine($"SMOKE_CLIENT_REFLECTION_PASS_COUNT {expectedChecks.Length}");

            await session.CompleteSmokeTestAsync();
            Console.WriteLine("SMOKE_CLIENT_PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"SMOKE_CLIENT_FAIL {exception}");
            return 1;
        }
    }

    private static async Task ConnectWithRetryAsync(
        DemoClientSession session, string endpoint, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await session.ConnectAsync(endpoint);
                return;
            }
            catch (Exception exception)
            {
                lastError = exception;
                await Task.Delay(150);
            }
        }
        throw new TimeoutException($"Could not connect to {endpoint}.", lastError);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string? ArgumentValue(string[] args, string name)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[index][(name.Length + 1)..];
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
                return args[index + 1];
        }
        return null;
    }
}
