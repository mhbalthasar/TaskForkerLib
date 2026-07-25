using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Guardian;
using ExampleDemo.Contracts;

namespace ExampleDemo.Unified;

public class UnifiedDemoClient : IAsyncDisposable
{
    private ClientGuardian? _guardian;

    public async Task RunAsync(string endpoint, CancellationToken ct = default)
    {
        Console.WriteLine("\n=== TaskForkerLib Example Demo — Client ===");

        _guardian = TaskForker.CreateClient()
            .UseTransport(TransportType.NamedPipe)
            .Build();

        _guardian.PeerLost += (_, reason) =>
        {
            Console.WriteLine($"[Client] Server lost! Reason: {reason}");
            // Auto-termination is handled by ClientGuardian if configured
        };

        await _guardian.ConnectAsync(endpoint, ct);
        Console.WriteLine("[Client] Connected to server.\n");

        var channel = _guardian.Channel!;

        // ============================================================
        // Scenario 1: Basic RPC with simple types
        // ============================================================
        Console.WriteLine("=== Scenario 1: Basic RPC (Simple Types) ===");
        var calcHandle = await channel.LookupServiceAsync("calculator");
        if (calcHandle.HasValue)
        {
            var calc = channel.ProxyGenerator.CreateProxy<ICalculator>(calcHandle.Value);

            var sum = calc.Add(3, 4);
            Console.WriteLine($"  calc.Add(3, 4) = {sum}");

            var diff = calc.Subtract(10, 3);
            Console.WriteLine($"  calc.Subtract(10, 3) = {diff}");

            var product = calc.Multiply(6, 7);
            Console.WriteLine($"  calc.Multiply(6, 7) = {product}");

            var quotient = calc.Divide(10, 3);
            Console.WriteLine($"  calc.Divide(10, 3) = {quotient:F2}");

            var complex = calc.CreateComplex(3.5, 2.1);
            Console.WriteLine($"  calc.CreateComplex(3.5, 2.1) = ({complex.Real}, {complex.Imaginary})");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 2: Client passes remote object to Server
        // ============================================================
        Console.WriteLine("=== Scenario 2: Client Remote Object as Parameter ===");
        var processorHandle = await channel.LookupServiceAsync("dataProcessor");
        if (processorHandle.HasValue)
        {
            var processor = channel.ProxyGenerator.CreateProxy<IDataProcessor>(processorHandle.Value);

            // Client creates a local IDataProvider, registers it for remote access
            var provider = new LocalDataProvider();
            var providerHandle = channel.LocalManager.Register(provider);

            // Call server method, passing our local object's handle
            var result = processor.ProcessData(
                channel.ProxyGenerator.CreateProxy<IDataProvider>(providerHandle), "test-query");
            Console.WriteLine($"  ProcessData result: {result}");

            // Server creates a remote object (IResultCollector) and returns it
            var collector = processor.CreateCollector("demo-collector");
            collector.AddResult("key1", BinarySnapshot.CopyFrom([1, 2, 3]));
            collector.AddResult("key2", BinarySnapshot.CopyFrom([4, 5, 6]));
            Console.WriteLine($"  Collector result count: {collector.ResultCount}");
            Console.WriteLine($"  key1 data: [{string.Join(",", collector.GetResult("key1").ToArray())}]");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 3: Server returns remote object
        // ============================================================
        Console.WriteLine("=== Scenario 3: Server-Returned Remote Object ===");
        var factoryHandle = await channel.LookupServiceAsync("objectFactory");
        if (factoryHandle.HasValue)
        {
            var factory = channel.ProxyGenerator.CreateProxy<IRemoteObjectFactory>(factoryHandle.Value);

            var counter = factory.CreateCounter("test-counter", 42);
            Console.WriteLine($"  Counter name: {counter.Name}");
            Console.WriteLine($"  Initial value: {counter.Value}");

            counter.Increment();
            Console.WriteLine($"  After increment: {counter.Value}");

            counter.Value = 100;
            Console.WriteLine($"  After set Value=100: {counter.Value}");

            // Event binding: server-side event → client handler
            counter.ValueChanged += (newVal) =>
            {
                Console.WriteLine($"  [Client handler] Counter value changed to: {newVal}");
            };
            counter.Increment();
            Console.WriteLine($"  After increment (event should fire): {counter.Value}");

            var greeter = factory.CreateGreeter("Hello");
            Console.WriteLine($"  Greeter: {greeter.Greet("World")}");
            greeter.Greeting = "Hi";
            Console.WriteLine($"  After greeting change: {greeter.Greet("World")}");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 4: Bidirectional Event Binding
        // ============================================================
        Console.WriteLine("=== Scenario 4: Bidirectional Event Binding ===");
        var chatHandle = await channel.LookupServiceAsync("chatService");
        if (chatHandle.HasValue)
        {
            var chat = channel.ProxyGenerator.CreateProxy<IChatService>(chatHandle.Value);

            // Client subscribes to server events
            chat.OnMessageReceived += (channel_, user, message) =>
            {
                Console.WriteLine($"  [Client] Chat event — [{channel_}] {user}: {message}");
            };
            chat.OnUserJoined += (channel_, user) =>
            {
                Console.WriteLine($"  [Client] User joined — [{channel_}] {user}");
            };

            // Client creates a local chat monitor, registers it, passes to server
            var monitor = new ChatMonitorService();
            var monitorHandle = channel.LocalManager.Register(monitor);

            chat.SetClientMonitor(
                channel.ProxyGenerator.CreateProxy<IChatMonitor>(monitorHandle));

            // Trigger events on server
            chat.JoinChannel("general");
            chat.SendMessage("general", "Alice", "Hello everyone!");

            // Wait a moment for async event propagation
            await Task.Delay(200);
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 5: Delegate / Function Passthrough
        // ============================================================
        Console.WriteLine("=== Scenario 5: Delegate/Function Passthrough ===");
        var callbackHandle = await channel.LookupServiceAsync("callbackService");
        if (callbackHandle.HasValue)
        {
            var callback = channel.ProxyGenerator.CreateProxy<ICallbackService>(callbackHandle.Value);

            // Pass a delegate that executes on CLIENT side when SERVER invokes it
            Action<string> clientCallback = (msg) =>
            {
                Console.WriteLine($"  [Client callback invoked] Message from server: '{msg}'");
                Console.WriteLine($"  [Client callback] This code runs on the CLIENT side!");
            };
            callback.ExecuteCallback(clientCallback, "Hello from client!");

            // Pass a function that returns a value
            Func<string, int> clientFunc = (str) =>
            {
                Console.WriteLine($"  [Client func invoked] Received: '{str}'");
                return str.Length;
            };
            var len = callback.ExecuteFunction(clientFunc, "test-string");
            Console.WriteLine($"  Function result (string length): {len}");

            // Pass an async callback
            Func<string, Task<string>> asyncCallback = async (str) =>
            {
                await Task.Delay(50);
                return $"[Client async] Processed: {str}";
            };
            var asyncResult = await callback.ExecuteAsyncCallback(asyncCallback, "async-test");
            Console.WriteLine($"  Async callback result: '{asyncResult}'");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 6: Stored Handler (Persistent Callback)
        // ============================================================
        Console.WriteLine("=== Scenario 6: Stored Handler ===");
        var eventHandlerHandle = await channel.LookupServiceAsync("eventHandlerService");
        if (eventHandlerHandle.HasValue)
        {
            var eventHandler = channel.ProxyGenerator
                .CreateProxy<IEventHandlerService>(eventHandlerHandle.Value);

            // Register a handler that stays on the server
            eventHandler.RegisterNotificationHandler((notification) =>
            {
                Console.WriteLine($"  [Client notification handler] Title: {notification.Title}");
                Console.WriteLine($"  [Client notification handler] Message: {notification.Message}");
                Console.WriteLine($"  [Client notification handler] Priority: {notification.Priority}");
                Console.WriteLine($"  [Client] This handler runs on the CLIENT side when server triggers!");
            });

            // Server triggers the notification
            eventHandler.TriggerNotification("System Alert", "Memory usage high", 5);
            Console.WriteLine($"  Pending notifications count: {eventHandler.PendingNotifications}");

            eventHandler.TriggerNotification("Info", "All systems nominal", 1);
            Console.WriteLine($"  Pending notifications count: {eventHandler.PendingNotifications}");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 7: Complex Mixed (Workflow with all patterns)
        // ============================================================
        Console.WriteLine("=== Scenario 7: Complex Mixed (Workflow) ===");
        var workflowHandle = await channel.LookupServiceAsync("workflowOrchestrator");
        if (workflowHandle.HasValue)
        {
            var orchestrator = channel.ProxyGenerator
                .CreateProxy<IWorkflowOrchestrator>(workflowHandle.Value);

            // Server creates a session on the server side
            var session = orchestrator.StartSession("wf-001", "Demo Workflow");
            Console.WriteLine($"  Session ID: {session.Id}");
            Console.WriteLine($"  Description: {session.Description}");

            // Client creates a task (lives on client side), passes to server
            var clientTask = new LocalWorkflowTask("ClientTask-1");
            var taskHandle = channel.LocalManager.Register(clientTask);

            session.SubmitStep("step1",
                channel.ProxyGenerator.CreateProxy<IWorkflowTask>(taskHandle));

            // Client subscribes to server's session events
            session.OnStepSubmitted += (stepName, task) =>
            {
                Console.WriteLine($"  [Client] Step submitted: {stepName}, Task: {task.Name}");
                Console.WriteLine($"  [Client] task.Status = {task.Status}");

                // Subscribe to the task's progress (remote object event)
                task.OnProgress += (progress) =>
                {
                    Console.WriteLine($"  [Client] Task '{task.Name}' progress: {progress}%");
                };
            };

            // Client registers a validator delegate that runs on client
            Func<IWorkflowTask, Task<bool>> validator = async (task) =>
            {
                Console.WriteLine($"  [Client validator] Validating: {task.Name}");
                await Task.Delay(50);
                var valid = !string.IsNullOrEmpty(task.Name);
                Console.WriteLine($"  [Client validator] Result: {(valid ? "PASS" : "FAIL")}");
                return valid;
            };
            session.SetStepValidator(validator);

            // Simulate progress (the session's OnProgress event is server-side)
            // In a real app, server would call SetProgress, which fires OnProgress on client
            Console.WriteLine("  [Client] (SetProgress is server-side, would fire OnProgress event)");
            await Task.Delay(200);

            // Trigger validation
            var isValid = await session.ValidateStep("step1-validation");
            Console.WriteLine($"  Validation result: {isValid}");

            Console.WriteLine($"  Active sessions: {orchestrator.ActiveSessionCount}");
        }
        Console.WriteLine();

        // ============================================================
        // Scenario 8: Environment Info
        // ============================================================
        Console.WriteLine("=== Scenario 8: Environment Info ===");
        var envHandle = await channel.LookupServiceAsync("envInfo");
        if (envHandle.HasValue)
        {
            var env = channel.ProxyGenerator.CreateProxy<IEnvironmentInfoService>(envHandle.Value);

            Console.WriteLine($"  OS: {env.GetOSDescription()}");
            Console.WriteLine($"  Arch: {env.GetArchitecture()}");
            Console.WriteLine($"  Under Wine: {env.IsRunningUnderWine()}");
            Console.WriteLine($"  Under Box64: {env.IsRunningUnderBox64()}");
            Console.WriteLine($"  Full info: {env.GetFullEnvironmentInfo()}");
        }
        Console.WriteLine();

        Console.WriteLine("=== All scenarios completed successfully! ===");
        Console.WriteLine("Press any key to disconnect...");
        if (!Console.IsInputRedirected)
        {
            try { Console.ReadKey(true); }
            catch (InvalidOperationException) { }
        }

        await _guardian.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_guardian != null)
            await _guardian.DisposeAsync();
    }
}

// ============================================================
// Client-side local implementations for Scenarios 2 and 7
// ============================================================
public class LocalDataProvider : IDataProvider
{
    private int _fetchCount;
    public int TotalFetches => _fetchCount;
    public event Action<string>? OnDataUpdated;

    public BinarySnapshot FetchData(string key)
    {
        _fetchCount++;
        Console.WriteLine($"  [Client LocalDataProvider] Fetching data for key='{key}' (call #{_fetchCount})");
        Console.WriteLine($"  [Client] This code runs on the CLIENT side!");
        OnDataUpdated?.Invoke($"Data fetched for: {key}");
        return BinarySnapshot.CopyFrom([0xAA, 0xBB, (byte)_fetchCount]);
    }
}

public class LocalWorkflowTask : IWorkflowTask
{
    private double _progress;
    private string _status = "pending";

    public string Name { get; set; }
    public string Status => _status;
    public event Action<double>? OnProgress;
    public event Action<string>? OnStatusChanged;

    public LocalWorkflowTask(string name) => Name = name;

    public async Task ExecuteAsync()
    {
        _status = "running";
        OnStatusChanged?.Invoke(_status);

        for (int i = 1; i <= 5; i++)
        {
            await Task.Delay(200);
            SetProgress(i * 20);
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
        var sub = new LocalWorkflowTask($"{Name}.{name}");
        Console.WriteLine($"  [Client] Created sub-task: {sub.Name}");
        return sub;
    }
}
