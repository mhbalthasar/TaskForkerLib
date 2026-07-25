using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 4: Bidirectional Event Binding
// - Client subscribes to server events
// - Server subscribes to client events
// Both sides' handlers execute on their respective sides.

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IChatService>("chat", new ChatSvc())
        .Build();

    server.ClientConnected += (_, id) => Console.WriteLine($"[Server] Client {id} connected");
    server.ClientDisconnected += (_, e) => Console.WriteLine($"[Server] Client {e.ClientId} lost: {e.Reason}");

    await server.StartAsync();
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s4");
    Console.WriteLine("[S4-Client] Connected.");

    var chatHandle = await client.Channel!.LookupServiceAsync("chat");
    var chat = client.Channel.ProxyGenerator.CreateProxy<IChatService>(chatHandle!.Value);

    // 1) Client subscribes to SERVER events → handler runs on CLIENT
    chat.OnMessageReceived += (ch, user, msg) =>
        Console.WriteLine($"[Client←Server event] [{ch}] {user}: {msg}");

    chat.OnUserJoined += (ch, user) =>
        Console.WriteLine($"[Client←Server event] {user} joined #{ch}");

    // 2) Create client-side monitor, register it, give to server
    //    Server subscribes to monitor's events → handler runs on SERVER
    var monitor = new ClientMonitor();
    var monHandle = client.Channel.LocalManager.Register(monitor);
    var monProxy = client.Channel.ProxyGenerator.CreateProxy<IChatMonitor>(monHandle);

    chat.SetClientMonitor(monProxy);

    // 3) Trigger events
    chat.JoinChannel("general");
    chat.SendMessage("general", "Alice", "Hi!");
    chat.SendMessage("general", "Bob", "Hello!");

    await Task.Delay(500);

    // 4) Client fires monitor events → server handler runs
    Console.WriteLine("[S4-Client] Firing client-side monitor events...");

    await client.StopAsync();
    Console.WriteLine("[S4-Client] Done.");
}

class ChatSvc : IChatService
{
    public event Action<string, string, string>? OnMessageReceived;
    public event Action<string, string>? OnUserJoined;
    public event Action<string, string>? OnUserLeft;

    private IChatMonitor? _mon;

    public void JoinChannel(string ch)
    {
        Console.WriteLine($"[Server] User joined #{ch}");
        OnUserJoined?.Invoke(ch, "user");
    }
    public void LeaveChannel(string ch) => OnUserLeft?.Invoke(ch, "user");
    public void SendMessage(string ch, string u, string m)
    {
        Console.WriteLine($"[Server] Message in #{ch}: {u}: {m}");
        OnMessageReceived?.Invoke(ch, u, m);
    }
    public void SetClientMonitor(IChatMonitor mon)
    {
        _mon = mon;
        mon.OnActivity += (act) =>
            Console.WriteLine($"[Server←Client event] Monitor activity: {act}");
    }
}

class ClientMonitor : IChatMonitor
{
    public string LastActivity { get; private set; } = "";
    public event Action<string>? OnActivity;

    public void Ping()
    {
        var m = $"Ping at {DateTime.Now:T}";
        LastActivity = m;
        OnActivity?.Invoke(m);
    }
}
