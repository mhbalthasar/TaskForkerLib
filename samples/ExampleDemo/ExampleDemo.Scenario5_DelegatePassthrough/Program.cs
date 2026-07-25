using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 5: Delegate/Function Passthrough
// Client passes a delegate (Action/Func) to the server.
// The server stores/invokes it → the code executes on the CLIENT side.
// Also works with async delegates.

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<ICallbackService>("callbackSvc", new DelegateHandlerSvc())
        .Build();

    await server.StartAsync();
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s5");
    Console.WriteLine("[S5-Client] Connected.");

    var cbHandle = await client.Channel!.LookupServiceAsync("callbackSvc");
    var cb = client.Channel.ProxyGenerator.CreateProxy<ICallbackService>(cbHandle!.Value);

    // 1) Action<string> callback
    cb.ExecuteCallback((msg) =>
    {
        Console.WriteLine($"[Client-side Action] Invoked by server with: '{msg}'");
    }, "Hello from client!");

    // 2) Func<string, int>
    var len = cb.ExecuteFunction((str) =>
    {
        Console.WriteLine($"[Client-side Func] Computing length of '{str}'");
        return str.Length;
    }, "test-me");
    Console.WriteLine($"[S5-Client] Function returned: {len}");

    // 3) Async callback
    var result = await cb.ExecuteAsyncCallback(async (str) =>
    {
        await Task.Delay(100);
        return $"[Client async] '{str}' processed";
    }, "async-test");
    Console.WriteLine($"[S5-Client] Async result: {result}");

    // 4) Register persistent handlers
    Action<string> handler = (msg) =>
        Console.WriteLine($"[Client stored handler] Got: {msg}");
    cb.RegisterSimpleHandler(handler);
    cb.RegisterFuncHandler((a, b) =>
    {
        Console.WriteLine($"[Client stored func] {a} + {b} = {a + b}");
        return a + b;
    });
    cb.RegisterAsyncHandler(async (a, b) =>
    {
        await Task.Delay(50);
        return a * b;
    });

    // Server triggers these
    cb.TriggerSimpleHandler("triggered from server!");
    var funcResult = cb.TriggerFuncHandler(7, 8);
    Console.WriteLine($"[S5-Client] Func handler returned: {funcResult}");
    var asyncResult = await cb.TriggerAsyncHandler(6, 7);
    Console.WriteLine($"[S5-Client] Async handler returned: {asyncResult}");

    await client.StopAsync();
    Console.WriteLine("[S5-Client] Done.");
}

class DelegateHandlerSvc : ICallbackService
{
    private Action<string>? _simple;
    private Func<int, int, int>? _func;
    private Func<int, int, Task<int>>? _async;

    public void ExecuteCallback(Action<string> cb, string arg)
    {
        Console.WriteLine($"[Server] Invoking client callback...");
        cb(arg);
    }
    public int ExecuteFunction(Func<string, int> fn, string arg)
    {
        Console.WriteLine($"[Server] Invoking client function...");
        return fn(arg);
    }
    public async Task<string> ExecuteAsyncCallback(Func<string, Task<string>> cb, string arg)
    {
        Console.WriteLine($"[Server] Invoking async client callback...");
        return await cb(arg);
    }
    public void RegisterSimpleHandler(Action<string> h) { _simple = h; }
    public void RegisterFuncHandler(Func<int, int, int> h) { _func = h; }
    public void RegisterAsyncHandler(Func<int, int, Task<int>> h) { _async = h; }
    public void TriggerSimpleHandler(string m)
    {
        Console.WriteLine($"[Server] Triggering stored handler...");
        _simple?.Invoke(m);
    }
    public int TriggerFuncHandler(int a, int b)
    {
        Console.WriteLine($"[Server] Triggering stored func...");
        return _func != null ? _func(a, b) : 0;
    }
    public async Task<int> TriggerAsyncHandler(int a, int b)
    {
        Console.WriteLine($"[Server] Triggering stored async func...");
        return _async != null ? await _async(a, b) : 0;
    }
}
