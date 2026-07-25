using ExampleDemo.Unified;

Console.WriteLine("==================================================");
Console.WriteLine("  TaskForkerLib Example Demo — All 8 Scenarios");
Console.WriteLine("==================================================\n");

var cts = new CancellationTokenSource();
var endpoint = "taskforker://localhost/demo-unified";

// Start server in background
var server = new UnifiedDemoServer();
var serverTask = Task.Run(() => server.RunAsync(endpoint, cts.Token));

// Give server time to start
await Task.Delay(1000);

// Run client
var client = new UnifiedDemoClient();
try
{
    await client.RunAsync(endpoint, cts.Token);
}
finally
{
    cts.Cancel();
    await client.DisposeAsync();
    await server.DisposeAsync();
}

Console.WriteLine("\nDemo completed. Press any key to exit.");
if (!Console.IsInputRedirected)
{
    try { Console.ReadKey(true); }
    catch (InvalidOperationException) { }
}
