using System.Collections.Concurrent;

namespace ExampleDemo.Avalonia.Contracts;

public interface IDemoRpcService
{
    string Echo(string message);
    int Add(int left, int right);
    string RegisterClient(IDemoClientPeer client);
    string RoundTrip(string message);
    void SendToClient(string message);
    string GetReflectionLifecycle(string instanceId);
    void CompleteSmokeTest();
}

public interface IDemoClientPeer
{
    string ClientName { get; }
    string Transform(string value);
    void Receive(string message);
}

[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field,
    AllowMultiple = true,
    Inherited = true)]
public sealed class DemoReflectionAttribute(string label) : Attribute
{
    public string Label { get; } = label;
    public int Order { get; set; }
}

public abstract class ReflectionDemoBase
{
    [DemoReflection("base-method", Order = 7)]
    public virtual int Inherited(int value) => value;
}

[DemoReflection("avalonia-reflection-target", Order = 1)]
public sealed class ReflectionDemoObject : ReflectionDemoBase, IDisposable
{
    private static readonly ConcurrentDictionary<string, string> Lifecycles =
        new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _items = new();
    private int _disposeStarted;

    [DemoReflection("counter-field", Order = 2)]
    public int CounterField;

    [DemoReflection("display-name", Order = 3)]
    public string Name { get; set; }

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    public bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0;

    public string this[int index]
    {
        get => _items.TryGetValue(index, out var value) ? value : "";
        set => _items[index] = value;
    }

    public event Action<int>? Changed;

    public ReflectionDemoObject() : this("remote-object", 1)
    {
    }

    public ReflectionDemoObject(string name) : this(name, 1)
    {
    }

    public ReflectionDemoObject(string name, int counter)
    {
        Name = name;
        CounterField = counter;
        Lifecycles[InstanceId] = "alive";
    }

    public string Greet(string recipient) => $"{Name}: hello {recipient}";
    public string Describe(string value) => $"string:{value}";
    public string Describe(int value) => $"int:{value}";
    public T Echo<T>(T value) => value;
    public int Double(int value) => value * 2;
    public int Apply(int value, Func<int, int> callback) => callback(value);

    [DemoReflection("ref-out", Order = 4)]
    public int Transform(ref int value, out string description)
    {
        value += CounterField;
        description = $"{Name}:{value}";
        return value * 2;
    }

    public int Increment(int amount)
    {
        CounterField += amount;
        Changed?.Invoke(CounterField);
        return CounterField;
    }

    public void SetCounter(int value)
    {
        CounterField = value;
        Changed?.Invoke(value);
    }

    public override int Inherited(int value) => value + 1;

    public static string GetLifecycle(string instanceId) =>
        Lifecycles.TryGetValue(instanceId, out var state) ? state : "unknown";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        Lifecycles[InstanceId] = "disposed";
        Changed = null;
    }
}
