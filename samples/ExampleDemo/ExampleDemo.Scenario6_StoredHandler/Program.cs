using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 6: Stored Handler Pattern
// Client registers a handler that stays on the server.
// Server triggers it later → client-side code executes.

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IEventHandlerService>("evtHandler", new EvtHandlerSvc())
        .Build();

    await server.StartAsync();
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s6");
    Console.WriteLine("[S6-Client] Connected.");

    var evtHandle = await client.Channel!.LookupServiceAsync("evtHandler");
    var evt = client.Channel.ProxyGenerator.CreateProxy<IEventHandlerService>(evtHandle!.Value);

    // Register a notification handler that lives on the server side
    // When server triggers, this executes on the CLIENT side
    evt.RegisterNotificationHandler((notification) =>
    {
        Console.WriteLine($"[Client Notification] === {notification.Title} ===");
        Console.WriteLine($"[Client Notification]    {notification.Message}");
        Console.WriteLine($"[Client Notification]    Priority: {notification.Priority}");
        Console.WriteLine($"[Client Notification] (This handler runs on the CLIENT)");
    });

    Console.WriteLine("[S6-Client] Handler registered. Server will trigger notifications...");

    // Server triggers multiple notifications
    evt.TriggerNotification("Alert", "CPU temperature high", 5);
    Console.WriteLine($"  Pending: {evt.PendingNotifications}");

    evt.TriggerNotification("Info", "System update available", 2);
    Console.WriteLine($"  Pending: {evt.PendingNotifications}");

    evt.TriggerNotification("Warning", "Disk space low", 4);
    Console.WriteLine($"  Pending: {evt.PendingNotifications}");

    await Task.Delay(300);
    await client.StopAsync();
    Console.WriteLine("[S6-Client] Done.");
}

class EvtHandlerSvc : IEventHandlerService
{
    private Action<Notification>? _handler;
    private int _count;
    public int PendingNotifications => _count;
    public void RegisterNotificationHandler(Action<Notification> h) { _handler = h; }
    public void TriggerNotification(string title, string msg, int pri)
    {
        _count++;
        Console.WriteLine($"[Server] Triggering notification #{_count}: {title}");
        _handler?.Invoke(new Notification(title, msg, pri));
    }
}
