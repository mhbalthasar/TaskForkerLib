using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Launcher;
using ExampleDemo.Contracts;

// Scenario 8: Wine/Box64 Launcher Demo
// Demonstrates:
//  - Auto-detection of Wine and Box64 on Linux/macOS
//  - Config-driven virtual environment resolution
//  - Command-line and environment construction for virtualization chains
//  - Detection from inside the environment (via IEnvironmentInfoService)

if (args.Length > 0 && args[0] == "--client")
{
    // Client mode — runs inside virtual environment
    await RunClient();
}
else if (args.Length > 0 && args[0] == "--server")
{
    // Server mode — runs on native OS
    await RunServer();
}
else
{
    // Launcher mode — detects and spawns
    await RunLauncher();
}

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IEnvironmentInfoService>("envInfo", new EnvInfoService())
        .Build();

    await server.StartAsync();
    Console.WriteLine("[S8-Server] Ready. Press Ctrl+C to exit.");
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s8");
    Console.WriteLine("[S8-Client] Connected.\n");

    var envHandle = await client.Channel!.LookupServiceAsync("envInfo");
    var env = client.Channel.ProxyGenerator.CreateProxy<IEnvironmentInfoService>(envHandle!.Value);

    Console.WriteLine("=== Environment Detection ===");
    Console.WriteLine($"  OS:         {env.GetOSDescription()}");
    Console.WriteLine($"  Arch:       {env.GetArchitecture()}");
    Console.WriteLine($"  Under Wine: {env.IsRunningUnderWine()}");
    Console.WriteLine($"  Under Box64:{env.IsRunningUnderBox64()}");
    Console.WriteLine($"  Full info:  {env.GetFullEnvironmentInfo()}");

    await Task.Delay(2000);
    await client.StopAsync();
    Console.WriteLine("[S8-Client] Done.");
}

async Task RunLauncher()
{
    Console.WriteLine("=== Scenario 8: Wine/Box64 Launcher ===");

    var launcher = TaskForker.CreateLauncher("s8-config.json");
    var info = launcher.GetInfo();

    Console.WriteLine($"  Wine:     {info.Wine.Executable ?? "N/A"}");
    Console.WriteLine($"  Box64:    {info.Box64.Executable ?? "N/A"}");
    Console.WriteLine($"  Env kind: {info.VirtualEnv.Kind}");

    if (info.VirtualEnv.Kind != VirtualEnvironmentKind.None)
    {
        Console.WriteLine($"\n  Spawn command: {info.VirtualEnv.BuildCommandLine("dotnet", "Client.dll --client")}");
        Console.WriteLine("\n  Environment:");
        foreach (var (k, v) in info.VirtualEnv.BuildEnvironment())
            Console.WriteLine($"    {k}={v}");

        Console.WriteLine("\n  Launching...");
        try
        {
            var exitCode = await launcher.LaunchAndWaitAsync();
            Console.WriteLine($"  Client exited with code {exitCode}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  Launch failed: {ex.Message}");
        }
    }
    else
    {
        Console.WriteLine("\n  No virtualization needed. Running natively.");
    }
}

class EnvInfoService : IEnvironmentInfoService
{
    public string GetOSDescription() =>
        System.Runtime.InteropServices.RuntimeInformation.OSDescription;

    public string GetArchitecture() =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();

    public bool IsRunningUnderWine()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("CurrentVersion") is string v && v.Contains("Wine"))
                return true;
        }
        catch { }
        return false;
    }

    public bool IsRunningUnderBox64() =>
        Environment.GetEnvironmentVariable("BOX64_PATH") != null;

    public string GetFullEnvironmentInfo()
    {
        var parts = new List<string>
        {
            $"OS: {GetOSDescription()}",
            $"Arch: {GetArchitecture()}"
        };
        if (IsRunningUnderWine()) parts.Add("(under Wine)");
        if (IsRunningUnderBox64()) parts.Add("(under Box64)");
        return string.Join(" ", parts);
    }
}
