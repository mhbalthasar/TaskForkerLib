using ExampleDemo.Contracts;

namespace ExampleDemo.Unified;

// ============================================================
// Scenario 1: Basic Calculator
// ============================================================
public class CalculatorService : ICalculator
{
    public int Add(int a, int b) => a + b;
    public int Subtract(int a, int b) => a - b;
    public int Multiply(int a, int b) => a * b;
    public double Divide(double a, double b) => a / b;
    public ComplexNumber CreateComplex(double real, double imag) => new(real, imag);
}

// ============================================================
// Scenario 2: Data Processor + Provider
// ============================================================
public class DataProcessorService : IDataProcessor
{
    private readonly Dictionary<string, IResultCollector> _collectors = new();

    public string ProcessData(IDataProvider provider, string query)
    {
        var data = provider.FetchData(query).ToArray();
        return $"[Processed] query='{query}' data_len={data.Length}, total_fetches={provider.TotalFetches}";
    }

    public IResultCollector CreateCollector(string name)
    {
        var collector = new ResultCollectorService(name);
        _collectors[name] = collector;
        return collector;
    }
}

public class ResultCollectorService : IResultCollector
{
    private readonly string _name;
    private readonly Dictionary<string, BinarySnapshot> _results = new();

    public ResultCollectorService(string name) => _name = name;
    public int ResultCount => _results.Count;
    public void AddResult(string key, BinarySnapshot data) => _results[key] = data;
    public BinarySnapshot GetResult(string key) =>
        _results.GetValueOrDefault(key, BinarySnapshot.Empty);
}

// ============================================================
// Scenario 3: Remote Object Factory
// ============================================================
public class RemoteObjectFactoryService : IRemoteObjectFactory
{
    public ICounter CreateCounter(string name, int initialValue) => new CounterService(name, initialValue);
    public IGreeter CreateGreeter(string greeting) => new GreeterService(greeting);
}

public class CounterService : ICounter
{
    private int _value;
    public string Name { get; }
    public int Value { get => _value; set { _value = value; ValueChanged?.Invoke(_value); } }
    public event Action<int>? ValueChanged;

    public CounterService(string name, int initialValue)
    {
        Name = name;
        _value = initialValue;
    }

    public void Increment() => Value = _value + 1;
    public void Decrement() => Value = _value - 1;
}

public class GreeterService : IGreeter
{
    public string Greeting { get; set; }
    public GreeterService(string greeting) => Greeting = greeting;
    public string Greet(string name) => $"{Greeting}, {name}!";
}

// ============================================================
// Scenario 4: Chat Service + Monitor
// ============================================================
public class ChatService : IChatService
{
    private readonly Dictionary<string, List<string>> _channels = new();
    private IChatMonitor? _monitor;

    public event Action<string, string, string>? OnMessageReceived;
    public event Action<string, string>? OnUserJoined;
    public event Action<string, string>? OnUserLeft;

    public void JoinChannel(string channel)
    {
        if (!_channels.ContainsKey(channel))
            _channels[channel] = new List<string>();
        _channels[channel].Add("server");
        OnUserJoined?.Invoke(channel, "server");
        _monitor?.Ping();
    }

    public void LeaveChannel(string channel)
    {
        _channels[channel]?.Remove("server");
        OnUserLeft?.Invoke(channel, "server");
        _monitor?.Ping();
    }

    public void SendMessage(string channel, string user, string message)
    {
        OnMessageReceived?.Invoke(channel, user, message);
        _monitor?.Ping();
    }

    public void SetClientMonitor(IChatMonitor monitor)
    {
        _monitor = monitor;
        monitor.OnActivity += (activity) =>
        {
            Console.WriteLine($"[Server] ChatMonitor activity from client: {activity}");
        };
    }
}

public class ChatMonitorService : IChatMonitor
{
    public string LastActivity { get; private set; } = "";
    public event Action<string>? OnActivity;

    public void Ping()
    {
        var msg = $"Monitor ping at {DateTime.Now:T}";
        LastActivity = msg;
        OnActivity?.Invoke(msg);
    }
}

// ============================================================
// Scenario 5-6: Callback Service
// ============================================================
public class CallbackService : ICallbackService, IEventHandlerService
{
    private Action<string>? _simpleHandler;
    private Func<int, int, int>? _funcHandler;
    private Func<int, int, Task<int>>? _asyncHandler;
    private Action<Notification>? _notificationHandler;
    private int _notificationCount;

    public int PendingNotifications => _notificationCount;

    public void ExecuteCallback(Action<string> callback, string arg)
    {
        Console.WriteLine($"[Server] Executing client callback with arg='{arg}'");
        callback(arg);
    }

    public int ExecuteFunction(Func<string, int> func, string arg)
    {
        Console.WriteLine($"[Server] Executing client function with arg='{arg}'");
        return func(arg);
    }

    public async Task<string> ExecuteAsyncCallback(Func<string, Task<string>> callback, string arg)
    {
        Console.WriteLine($"[Server] Executing async client callback with arg='{arg}'");
        return await callback(arg);
    }

    public void RegisterSimpleHandler(Action<string> handler)
    {
        _simpleHandler = handler;
        Console.WriteLine("[Server] Client registered a simple handler");
    }

    public void RegisterFuncHandler(Func<int, int, int> handler)
    {
        _funcHandler = handler;
        Console.WriteLine("[Server] Client registered a func handler");
    }

    public void RegisterAsyncHandler(Func<int, int, Task<int>> handler)
    {
        _asyncHandler = handler;
        Console.WriteLine("[Server] Client registered an async handler");
    }

    public void TriggerSimpleHandler(string message)
    {
        Console.WriteLine($"[Server] Triggering client's simple handler with '{message}'");
        _simpleHandler?.Invoke(message);
    }

    public int TriggerFuncHandler(int a, int b)
    {
        Console.WriteLine($"[Server] Triggering client's func handler with ({a}, {b})");
        return _funcHandler?.Invoke(a, b) ?? 0;
    }

    public async Task<int> TriggerAsyncHandler(int a, int b)
    {
        Console.WriteLine($"[Server] Triggering client's async handler with ({a}, {b})");
        return _asyncHandler != null ? await _asyncHandler(a, b) : 0;
    }

    public void RegisterNotificationHandler(Action<Notification> handler)
    {
        _notificationHandler = handler;
        Console.WriteLine("[Server] Client registered notification handler");
    }

    public void TriggerNotification(string title, string message, int priority)
    {
        _notificationCount++;
        var notification = new Notification(title, message, priority);
        Console.WriteLine($"[Server] Triggering notification: {title}");
        _notificationHandler?.Invoke(notification);
    }
}

// ============================================================
// Scenario 7: Workflow Orchestrator
// ============================================================
public class WorkflowOrchestratorService : IWorkflowOrchestrator
{
    private readonly Dictionary<string, IWorkflowSession> _sessions = new();
    public int ActiveSessionCount => _sessions.Count;

    public IWorkflowSession StartSession(string id, string description)
    {
        var session = new WorkflowSessionService(id, description);
        _sessions[id] = session;
        return session;
    }

    public IWorkflowSession GetSession(string id) =>
        _sessions.GetValueOrDefault(id)!;
}

public class WorkflowSessionService : IWorkflowSession
{
    private readonly List<string> _steps = new();
    private Func<IWorkflowTask, Task<bool>>? _validator;
    private double _progress;

    public string Id { get; }
    public string Description { get; }
    public event Action<string, IWorkflowTask>? OnStepSubmitted;
    public event Action<string, double>? OnProgress;

    public WorkflowSessionService(string id, string description)
    {
        Id = id;
        Description = description;
    }

    public void SubmitStep(string stepName, IWorkflowTask task)
    {
        _steps.Add(stepName);
        task.OnStatusChanged += (status) =>
        {
            Console.WriteLine($"[Server] Task '{task.Name}' status -> {status}");
        };
        OnStepSubmitted?.Invoke(stepName, task);
    }

    public void SetStepValidator(Func<IWorkflowTask, Task<bool>> validator)
    {
        _validator = validator;
        Console.WriteLine("[Server] Step validator registered");
    }

    public async Task<bool> ValidateStep(string stepName)
    {
        if (_validator == null) return true;
        // Create a placeholder task for validation
        var task = new WorkflowTaskService(stepName);
        return await _validator(task);
    }

    public void SetProgress(double progress)
    {
        _progress = progress;
        OnProgress?.Invoke(Id, progress);
    }
}

public class WorkflowTaskService : IWorkflowTask
{
    private double _progress;
    private string _status = "pending";

    public string Name { get; set; }
    public string Status => _status;
    public event Action<double>? OnProgress;
    public event Action<string>? OnStatusChanged;

    public WorkflowTaskService(string name) => Name = name;

    public async Task ExecuteAsync()
    {
        _status = "running";
        OnStatusChanged?.Invoke(_status);

        for (int i = 1; i <= 10; i++)
        {
            await Task.Delay(100);
            SetProgress(i * 10);
        }

        _status = "completed";
        OnStatusChanged?.Invoke(_status);
    }

    public void SetProgress(double progress)
    {
        _progress = progress;
        OnProgress?.Invoke(progress);
    }

    public IWorkflowTask CreateSubTask(string name)
    {
        var sub = new WorkflowTaskService($"{Name}.{name}");
        sub.OnProgress += (p) => Console.WriteLine($"[SubTask '{sub.Name}'] progress: {p}%");
        return sub;
    }
}

// ============================================================
// Scenario 8: Environment Info
// ============================================================
public class EnvironmentInfoService : IEnvironmentInfoService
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
            if (key?.GetValue("CurrentVersion") is string ver && ver.Contains("Wine"))
                return true;
        }
        catch { }
        return false;
    }

    public bool IsRunningUnderBox64()
    {
        return Environment.GetEnvironmentVariable("BOX64_PATH") != null
            || Environment.GetEnvironmentVariable("BOX64_VERSION") != null;
    }

    public string GetFullEnvironmentInfo()
    {
        var os = GetOSDescription();
        var arch = GetArchitecture();
        var wine = IsRunningUnderWine();
        var box64 = IsRunningUnderBox64();
        var parts = new List<string> { $"OS: {os}", $"Arch: {arch}" };
        if (wine) parts.Add("(under Wine)");
        if (box64) parts.Add("(under Box64)");
        return string.Join(" ", parts);
    }
}
