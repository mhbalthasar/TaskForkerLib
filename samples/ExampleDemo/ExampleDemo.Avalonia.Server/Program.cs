using Avalonia;

namespace ExampleDemo.Avalonia.Server;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--smoke-server", StringComparer.OrdinalIgnoreCase))
            return RunSmokeServerAsync(ArgumentValue(args, "--endpoint") ?? DemoServerHost.DefaultEndpoint)
                .GetAwaiter().GetResult();

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static async Task<int> RunSmokeServerAsync(string endpoint)
    {
        try
        {
            await using var host = new DemoServerHost();
            host.LogEmitted += Console.WriteLine;
            await host.StartAsync(endpoint);
            Console.WriteLine($"SMOKE_SERVER_READY {endpoint}");
            await host.SmokeCompleted.WaitAsync(TimeSpan.FromMinutes(3));
            await Task.Delay(300);
            Console.WriteLine("SMOKE_SERVER_PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"SMOKE_SERVER_FAIL {exception}");
            return 1;
        }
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
