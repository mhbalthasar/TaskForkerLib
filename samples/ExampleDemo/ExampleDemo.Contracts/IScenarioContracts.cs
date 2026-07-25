using MemoryPack;
using TaskForkerLib.Abstractions;

namespace ExampleDemo.Contracts;

// ============================================================
// Scenario 1: Basic RPC — simple type fast-serialization path
// ============================================================
public interface ICalculator
{
    int Add(int a, int b);
    int Subtract(int a, int b);
    int Multiply(int a, int b);
    double Divide(double a, double b);
    ComplexNumber CreateComplex(double real, double imag);
}

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct ComplexNumber(double Real, double Imaginary);

// ============================================================
// Scenario 2: Client passes remote object to Server
// ============================================================
public interface IDataProcessor
{
    string ProcessData(IDataProvider provider, string query);
    IResultCollector CreateCollector(string name);
}

public interface IDataProvider
{
    BinarySnapshot FetchData(string key);
    event Action<string> OnDataUpdated;
    int TotalFetches { get; }
}

public interface IResultCollector
{
    void AddResult(string key, BinarySnapshot data);
    int ResultCount { get; }
    BinarySnapshot GetResult(string key);
}

/// <summary>
/// Explicit immutable wire snapshot for binary demo data. Mutable arrays stay local and are
/// copied at the boundary, so the default remote-handle rule for <c>byte[]</c> remains intact.
/// </summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct BinarySnapshot(string Base64)
{
    public static BinarySnapshot Empty => new(string.Empty);

    public static BinarySnapshot CopyFrom(ReadOnlySpan<byte> data) =>
        new(Convert.ToBase64String(data));

    public byte[] ToArray() =>
        string.IsNullOrEmpty(Base64) ? Array.Empty<byte>() : Convert.FromBase64String(Base64);
}

// ============================================================
// Scenario 3: Server returns remote object to Client
// ============================================================
public interface IRemoteObjectFactory
{
    ICounter CreateCounter(string name, int initialValue);
    IGreeter CreateGreeter(string greeting);
}

public interface ICounter
{
    string Name { get; }
    int Value { get; set; }
    void Increment();
    void Decrement();
    event Action<int> ValueChanged;
}

public interface IGreeter
{
    string Greet(string name);
    string Greeting { get; set; }
}

// ============================================================
// Scenario 4: Bidirectional event binding
// ============================================================
public interface IChatService
{
    void JoinChannel(string channel);
    void LeaveChannel(string channel);
    void SendMessage(string channel, string user, string message);
    event Action<string, string, string> OnMessageReceived;
    event Action<string, string> OnUserJoined;
    event Action<string, string> OnUserLeft;

    void SetClientMonitor(IChatMonitor monitor);
}

public interface IChatMonitor
{
    event Action<string> OnActivity;
    void Ping();
    string LastActivity { get; }
}

// ============================================================
// Scenario 5: Delegate/Function passthrough
// ============================================================
public interface ICallbackService
{
    void ExecuteCallback(Action<string> callback, string arg);
    int ExecuteFunction(Func<string, int> func, string arg);
    Task<string> ExecuteAsyncCallback(Func<string, Task<string>> callback, string arg);

    void RegisterSimpleHandler(Action<string> handler);
    void RegisterFuncHandler(Func<int, int, int> handler);
    void RegisterAsyncHandler(Func<int, int, Task<int>> handler);
    void TriggerSimpleHandler(string message);
    int TriggerFuncHandler(int a, int b);
    Task<int> TriggerAsyncHandler(int a, int b);
}

// ============================================================
// Scenario 6: Stored delegate handler (persistent callback)
// ============================================================
public interface IEventHandlerService
{
    void RegisterNotificationHandler(Action<Notification> handler);
    void TriggerNotification(string title, string message, int priority);
    int PendingNotifications { get; }
}

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct Notification(string Title, string Message, int Priority);

// ============================================================
// Scenario 7: Complex mixed — full bidirectional with all patterns
// ============================================================
public interface IWorkflowOrchestrator
{
    IWorkflowSession StartSession(string id, string description);
    IWorkflowSession GetSession(string id);
    int ActiveSessionCount { get; }
}

public interface IWorkflowSession
{
    string Id { get; }
    string Description { get; }
    void SubmitStep(string stepName, IWorkflowTask task);
    void SetStepValidator(Func<IWorkflowTask, Task<bool>> validator);
    Task<bool> ValidateStep(string stepName);
    event Action<string, IWorkflowTask> OnStepSubmitted;
    event Action<string, double> OnProgress;
}

public interface IWorkflowTask
{
    string Name { get; set; }
    string Status { get; }
    Task ExecuteAsync();
    void SetProgress(double progress);
    event Action<double> OnProgress;
    event Action<string> OnStatusChanged;

    IWorkflowTask CreateSubTask(string name);
}

// ============================================================
// Scenario 8: Additional interfaces for launcher demo
// ============================================================
public interface IEnvironmentInfoService
{
    string GetOSDescription();
    string GetArchitecture();
    bool IsRunningUnderWine();
    bool IsRunningUnderBox64();
    string GetFullEnvironmentInfo();
}
