using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 7: Complex Mixed — full bidirectional with all patterns combined:
//  - Remote objects as params (client→server, server→client)
//  - Event binding (both directions)
//  - Delegate/function passthrough (persistent callbacks)
//  - Remote object lifecycle (sub-tasks, events on remote objects)

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<IWorkflowOrchestrator>("wfOrchestrator", new WFOrchestratorSvc())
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

    await client.ConnectAsync("taskforker://localhost/demo-s7");
    Console.WriteLine("[S7-Client] Connected.\n");

    var orchHandle = await client.Channel!.LookupServiceAsync("wfOrchestrator");
    var orchestrator = client.Channel.ProxyGenerator.CreateProxy<IWorkflowOrchestrator>(orchHandle!.Value);

    // Server creates a session (remote object on server)
    var session = orchestrator.StartSession("wf-001", "Complex Mixed Demo");
    Console.WriteLine($"[S7-Client] Session '{session.Id}': {session.Description}");

    // --- Pattern A: Client passes its own object to server ---
    var clientTask = new ClientWorkflowTask("ClientTask-Main");
    var taskHandle = client.Channel.LocalManager.Register(clientTask);
    var taskProxy = client.Channel.ProxyGenerator.CreateProxy<IWorkflowTask>(taskHandle);

    session.SubmitStep("Step-1", taskProxy);

    // --- Pattern B: Client subscribes to server events ---
    session.OnStepSubmitted += (stepName, task) =>
    {
        Console.WriteLine($"[Client←Server] Step '{stepName}' submitted. Task: '{task.Name}'");
        task.OnProgress += (p) =>
            Console.WriteLine($"[Client←Server] '{task.Name}' progress: {p}%");
    };

    // --- Pattern C: Client registers validator delegate (runs on client) ---
    session.SetStepValidator(async (task) =>
    {
        Console.WriteLine($"[Client validator] Validating '{task.Name}'...");
        await Task.Delay(50);
        return task.Status != "failed";
    });

    // --- Pattern D: Client creates a sub-task via server's remote object ---
    Console.WriteLine("\n[S7-Client] Creating sub-task via server remote object...");
    var subTask = clientTask.CreateSubTask("Sub-A");
    Console.WriteLine($"[S7-Client] Sub-task created: '{subTask.Name}'");

    // --- Pattern E: Test validation ---
    var isValid = await session.ValidateStep("FinalCheck");
    Console.WriteLine($"\n[S7-Client] Validation result: {isValid}");

    // --- Pattern F: Session progress (server-side, would fire OnProgress event) ---
    Console.WriteLine("\n[S7-Client] (SetProgress would fire OnProgress event server-side)");
    await Task.Delay(200);

    Console.WriteLine($"\n[S7-Client] Active sessions: {orchestrator.ActiveSessionCount}");

    await client.StopAsync();
    Console.WriteLine("[S7-Client] Done.");
}

// --- Server implementations ---
class WFOrchestratorSvc : IWorkflowOrchestrator
{
    private readonly Dictionary<string, IWorkflowSession> _s = new();
    public int ActiveSessionCount => _s.Count;
    public IWorkflowSession StartSession(string id, string desc)
    {
        var sess = new WFSessionSvc(id, desc); _s[id] = sess; return sess;
    }
    public IWorkflowSession GetSession(string id) => _s.GetValueOrDefault(id)!;
}

class WFSessionSvc : IWorkflowSession
{
    private Func<IWorkflowTask, Task<bool>>? _validator;
    private readonly List<string> _steps = new();
    public string Id { get; }
    public string Description { get; }
    public event Action<string, IWorkflowTask>? OnStepSubmitted;
    public event Action<string, double>? OnProgress;

    public WFSessionSvc(string id, string desc) { Id = id; Description = desc; }

    public void SubmitStep(string name, IWorkflowTask task)
    {
        _steps.Add(name);
        Console.WriteLine($"[Server] Step '{name}' submitted with task '{task.Name}'");
        task.OnStatusChanged += (s) => Console.WriteLine($"[Server] Task '{task.Name}' → {s}");
        OnStepSubmitted?.Invoke(name, task);
    }
    public void SetStepValidator(Func<IWorkflowTask, Task<bool>> v) { _validator = v; }
    public async Task<bool> ValidateStep(string name)
    {
        if (_validator == null) return true;
        var t = new WFObjTask(name);
        return await _validator(t);
    }
    public void SetProgress(double p) { OnProgress?.Invoke(Id, p); }
}

class WFObjTask : IWorkflowTask
{
    private string _status = "pending";
    public string Name { get; set; }
    public string Status => _status;
    public event Action<double>? OnProgress;
    public event Action<string>? OnStatusChanged;
    public WFObjTask(string n) => Name = n;
    public async Task ExecuteAsync()
    {
        _status = "running";
        OnStatusChanged?.Invoke(_status);
        await Task.Yield();
        _status = "completed";
        OnStatusChanged?.Invoke(_status);
    }
    public void SetProgress(double p) => OnProgress?.Invoke(p);
    public IWorkflowTask CreateSubTask(string n) => new WFObjTask($"{Name}.{n}");
}

// --- Client-side task ---
class ClientWorkflowTask : IWorkflowTask
{
    private double _progress;
    private string _status = "pending";
    public string Name { get; set; }
    public string Status => _status;
    public event Action<double>? OnProgress;
    public event Action<string>? OnStatusChanged;

    public ClientWorkflowTask(string n) => Name = n;
    public async Task ExecuteAsync()
    {
        _status = "running"; OnStatusChanged?.Invoke(_status);
        for (int i = 0; i <= 10; i++) { await Task.Delay(50); SetProgress(i * 10); }
        _status = "completed"; OnStatusChanged?.Invoke(_status);
    }
    public void SetProgress(double p) { _progress = p; OnProgress?.Invoke(p); }
    public IWorkflowTask CreateSubTask(string n)
    {
        var sub = new ClientWorkflowTask($"{Name}.{n}");
        Console.WriteLine($"[Client] Sub-task '{sub.Name}' created (lives on client)");
        return sub;
    }
}
