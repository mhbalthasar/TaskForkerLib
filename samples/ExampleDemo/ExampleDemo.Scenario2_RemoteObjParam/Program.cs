using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

const string DemoEndpoint = "taskforker://127.0.0.1:45902/demo-s2";

// Scenario 2: Client passes its own IDataProvider to server.
// Server calls back into client-side code via the remote handle.

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IDataProcessor>("processor", new ServerDataProcessor())
        .Build();

    server.Endpoint = DemoEndpoint;
    await server.StartAsync();
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync(DemoEndpoint);
    Console.WriteLine("[S2-Client] Connected.");

    var procHandle = await client.Channel!.LookupServiceAsync("processor");
    var processor = client.Channel.ProxyGenerator.CreateProxy<IDataProcessor>(procHandle!.Value);

    // Register a CLIENT-SIDE data provider → server will call into it
    var provider = new ClientDataProvider();
    var providerHandle = client.Channel.LocalManager.Register(provider);
    var providerProxy = client.Channel.ProxyGenerator.CreateProxy<IDataProvider>(providerHandle);

    var result = processor.ProcessData(providerProxy, "demo-key");
    Console.WriteLine($"[S2-Client] Result from server: {result}");
    Console.WriteLine($"[S2-Client] Provider was called {provider.TotalFetches} time(s).");

    // Server also creates a remote collector and returns it
    var collector = processor.CreateCollector("s2-collector");
    collector.AddResult("a", BinarySnapshot.CopyFrom([10, 20]));
    Console.WriteLine($"[S2-Client] Collector has {collector.ResultCount} results.");
    Console.WriteLine($"[S2-Client] Stored bytes: [{string.Join(",", collector.GetResult("a").ToArray())}]");

    await client.StopAsync();
    Console.WriteLine("[S2-Client] Done.");
}

class ServerDataProcessor : IDataProcessor
{
    private readonly Dictionary<string, IResultCollector> _collectors = new();
    public string ProcessData(IDataProvider provider, string query)
    {
        var data = provider.FetchData(query).ToArray();
        return $"Server processed query='{query}', len={data.Length}";
    }
    public IResultCollector CreateCollector(string name)
    {
        var c = new MemResultCollector();
        _collectors[name] = c;
        return c;
    }
}

class MemResultCollector : IResultCollector
{
    private readonly Dictionary<string, BinarySnapshot> _d = new();
    public int ResultCount => _d.Count;
    public void AddResult(string key, BinarySnapshot data) { _d[key] = data; }
    public BinarySnapshot GetResult(string key) =>
        _d.GetValueOrDefault(key, BinarySnapshot.Empty);
}

class ClientDataProvider : IDataProvider
{
    public int TotalFetches { get; private set; }
    public event Action<string>? OnDataUpdated;
    public BinarySnapshot FetchData(string key)
    {
        TotalFetches++;
        Console.WriteLine($"[ClientDataProvider] Fetching '{key}' — THIS RUNS ON CLIENT");
        OnDataUpdated?.Invoke(key);
        return BinarySnapshot.CopyFrom([0x41, 0x42, (byte)TotalFetches]);
    }
}
