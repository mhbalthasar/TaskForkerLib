using ExampleDemo.Avalonia.Contracts;
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Guardian;

namespace ExampleDemo.Avalonia.Server;

public sealed class DemoServerHost : IAsyncDisposable
{
    private ServerGuardian? _guardian;
    private DemoRpcService? _rpcService;

    public const string DefaultEndpoint = "taskforker://127.0.0.1:45831/avalonia-demo";

    public bool IsRunning => _guardian?.IsRunning == true;
    public string Endpoint { get; private set; } = DefaultEndpoint;
    public IReadOnlyCollection<string> ConnectedClients =>
        _guardian?.ConnectedClients ?? Array.Empty<string>();
    public ReflectionDemoObject Target { get; private set; } = new("server-object");
    public string TargetLifecycle => ReflectionDemoObject.GetLifecycle(Target.InstanceId);
    public Task SmokeCompleted => _rpcService?.SmokeCompleted ?? Task.CompletedTask;

    public event Action<string>? LogEmitted;
    public event Action? StateChanged;

    public async Task StartAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
            return;

        Endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        Target.Dispose();
        Target = new ReflectionDemoObject("server-object");
        Target.Changed += value =>
        {
            Log($"Reflection target Changed event: {value}");
            StateChanged?.Invoke();
        };

        _rpcService = new DemoRpcService(Log);
        _guardian = TaskForker.CreateServer()
            .UseTransport(TransportType.TcpLoopback)
            .UseEndpoint(Endpoint)
            .RegisterService<IDemoRpcService>("demo.rpc", _rpcService)
            .RegisterService("demo.reflection", Target)
            .Build();

        _guardian.ClientConnected += (_, clientId) =>
        {
            Log($"Client connected: {clientId}");
            StateChanged?.Invoke();
        };
        _guardian.ClientDisconnected += (_, details) =>
        {
            Log($"Client disconnected: {details.ClientId} ({details.Reason})");
            StateChanged?.Invoke();
        };

        await _guardian.StartAsync(cancellationToken);
        Log($"Listening on {Endpoint} with TCP loopback");
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        if (_guardian == null)
            return;

        await _guardian.DisposeAsync();
        _guardian = null;
        _rpcService = null;
        Log("Server stopped");
        StateChanged?.Invoke();
    }

    public void PushToClient(string message)
    {
        var service = _rpcService ?? throw new InvalidOperationException("Start the server first.");
        service.PushToClient(message);
    }

    public void UpdateTarget(string name, int counter)
    {
        Target.Name = name;
        Target.SetCounter(counter);
        Log($"Server changed target to Name={name}, CounterField={counter}");
        StateChanged?.Invoke();
    }

    private void Log(string message) =>
        LogEmitted?.Invoke($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

    public async ValueTask DisposeAsync() => await StopAsync();
}

internal sealed class DemoRpcService : IDemoRpcService
{
    private readonly Action<string> _log;
    private readonly TaskCompletionSource<bool> _smokeCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDemoClientPeer? _client;
    private int _sawAliveLifecycle;
    private int _sawDisposedLifecycle;

    public DemoRpcService(Action<string> log) => _log = log;

    public Task SmokeCompleted => _smokeCompleted.Task;

    public string Echo(string message)
    {
        _log($"RPC Echo('{message}')");
        return $"server:{message}";
    }

    public int Add(int left, int right)
    {
        _log($"RPC Add({left}, {right})");
        return left + right;
    }

    public string RegisterClient(IDemoClientPeer client)
    {
        _client = client;
        var clientName = client.ClientName;
        _log($"Registered client callback '{clientName}'");
        return clientName;
    }

    public string RoundTrip(string message)
    {
        var client = _client ?? throw new InvalidOperationException("Register a client callback first.");
        _log($"Calling client Transform('{message}')");
        return client.Transform(message);
    }

    public void SendToClient(string message) => PushToClient(message);

    public string GetReflectionLifecycle(string instanceId)
    {
        var state = ReflectionDemoObject.GetLifecycle(instanceId);
        if (state == "alive")
            Volatile.Write(ref _sawAliveLifecycle, 1);
        if (state == "disposed")
            Volatile.Write(ref _sawDisposedLifecycle, 1);
        _log($"Lifecycle query {instanceId}: {state}");
        return state;
    }

    public void PushToClient(string message)
    {
        var client = _client ?? throw new InvalidOperationException("No client callback is registered.");
        client.Receive(message);
        _log($"Pushed callback message '{message}'");
    }

    public void CompleteSmokeTest()
    {
        if (_client == null)
            throw new InvalidOperationException("Smoke validation did not register a client callback.");
        if (Volatile.Read(ref _sawAliveLifecycle) == 0 ||
            Volatile.Read(ref _sawDisposedLifecycle) == 0)
            throw new InvalidOperationException(
                "Smoke validation did not prove both retained and finally disposed object states.");
        _log("Smoke client completed all checks");
        _smokeCompleted.TrySetResult(true);
    }
}
