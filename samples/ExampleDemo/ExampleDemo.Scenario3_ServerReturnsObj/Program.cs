using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 3: Server creates and returns an ICounter.
// Client calls methods on it that execute on the server.
// Also demonstrates: event binding to server-side event.

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IRemoteObjectFactory>("factory", new ServerFactory())
        .Build();

    await server.StartAsync();
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s3");
    Console.WriteLine("[S3-Client] Connected.");

    var factoryHandle = await client.Channel!.LookupServiceAsync("factory");
    var factory = client.Channel.ProxyGenerator.CreateProxy<IRemoteObjectFactory>(factoryHandle!.Value);

    // Server creates a Counter on the SERVER side; client operates it remotely
    var counter = factory.CreateCounter("demo", 100);
    Console.WriteLine($"[S3-Client] Counter name: {counter.Name}, value: {counter.Value}");

    counter.Increment();
    Console.WriteLine($"[S3-Client] After increment: {counter.Value}");

    // Client subscribes to server-side event
    counter.ValueChanged += (v) =>
        Console.WriteLine($"[S3-Client EVENT] Counter changed to {v} — client-side handler!");
    counter.Decrement();
    Console.WriteLine($"[S3-Client] After decrement: {counter.Value}");

    // Property access
    counter.Value = 999;
    Console.WriteLine($"[S3-Client] After set: {counter.Value}");

    var greeter = factory.CreateGreeter("Hi");
    Console.WriteLine($"[S3-Client] Greeter: {greeter.Greet("Client")}");
    greeter.Greeting = "Bonjour";
    Console.WriteLine($"[S3-Client] Changed greeting: {greeter.Greet("Client")}");

    await client.StopAsync();
    Console.WriteLine("[S3-Client] Done.");
}

class ServerFactory : IRemoteObjectFactory
{
    public ICounter CreateCounter(string name, int initialValue) => new ServerCounter(name, initialValue);
    public IGreeter CreateGreeter(string greeting) => new ServerGreeter(greeting);
}

class ServerCounter : ICounter
{
    private int _v;
    public string Name { get; }
    public int Value { get => _v; set { _v = value; ValueChanged?.Invoke(_v); } }
    public event Action<int>? ValueChanged;
    public ServerCounter(string n, int v) { Name = n; _v = v; }
    public void Increment() => Value++;
    public void Decrement() => Value--;
}

class ServerGreeter : IGreeter
{
    public string Greeting { get; set; }
    public ServerGreeter(string g) => Greeting = g;
    public string Greet(string name) => $"{Greeting}, {name}!";
}
