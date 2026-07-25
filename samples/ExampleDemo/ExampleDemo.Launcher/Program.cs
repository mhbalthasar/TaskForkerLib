using TaskForkerLib;
using TaskForkerLib.Launcher;
using TaskForkerLib.Configuration;

Console.WriteLine("==================================================");
Console.WriteLine("  TaskForkerLib — Wine/Box64 Launcher Demo");
Console.WriteLine("==================================================\n");

// Load config (auto-detect from path or defaults)
var launcher = TaskForker.CreateLauncher("launcher-config.json");
var info = launcher.GetInfo();

Console.WriteLine("=== System Detection ===");
Console.WriteLine($"  Wine installed:    {info.Wine.IsInstalled}");
Console.WriteLine($"  Wine executable:   {info.Wine.Executable ?? "(not found)"}");
Console.WriteLine($"  Wine prefix:       {info.Wine.Prefix ?? "(not found)"}");
Console.WriteLine($"  Box64 installed:   {info.Box64.IsInstalled}");
Console.WriteLine($"  Box64 executable:  {info.Box64.Executable ?? "(not found)"}");
Console.WriteLine($"  Box64 binfmt:      {info.Box64.IsBinfmtConfigured}");
Console.WriteLine();

Console.WriteLine("=== Virtual Environment Resolution ===");
Console.WriteLine($"  Config needs_windows_vm: {info.Config.Client.NeedsWindowsVm}");
Console.WriteLine($"  Config needs_x64_vm:     {info.Config.Client.NeedsX64Vm}");
Console.WriteLine($"  Resolved kind:           {info.VirtualEnv.Kind}");

if (info.VirtualEnv.Kind != VirtualEnvironmentKind.None)
{
    Console.WriteLine();
    Console.WriteLine("=== Spawn Command ===");
    var cmdLine = info.VirtualEnv.BuildCommandLine(
        info.Config.Launcher.ClientExecutable,
        info.Config.Launcher.ClientArgs);
    Console.WriteLine($"  {cmdLine}");

    Console.WriteLine("\n  Environment variables:");
    foreach (var envEntry in info.VirtualEnv.BuildEnvironment())
        Console.WriteLine($"    {envEntry.Key}={envEntry.Value}");

    Console.WriteLine();
    Console.Write("Launch client process? (y/N): ");
    var input = Console.ReadLine()?.Trim().ToLower();
    if (input == "y" || input == "yes")
    {
        try
        {
            var exitCode = await launcher.LaunchAndWaitAsync();
            Console.WriteLine($"\nClient exited with code: {exitCode}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"\nLaunch failed: {ex.Message}");
            Console.Error.WriteLine("This is expected if running on Windows or without Wine/Box64.");
        }
    }
}
else
{
    Console.WriteLine("\n  No virtualization needed. Client will run natively.");
}

Console.WriteLine("\nPress any key to exit.");
if (!Console.KeyAvailable)
{
    try { Console.ReadKey(true); }
    catch { await Task.Delay(2000); }
}
