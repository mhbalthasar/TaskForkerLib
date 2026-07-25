using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Guardian;
using ExampleDemo.Contracts;
using System.Reflection;

namespace ExampleDemo.Unified;

public class UnifiedDemoServer : IAsyncDisposable
{
    private ServerGuardian? _guardian;

    public async Task RunAsync(string endpoint, CancellationToken ct = default)
    {
        Console.WriteLine("=== TaskForkerLib Example Demo — Server ===");

        // Build server with all scenario services
        _guardian = TaskForker.CreateServer()
            .UseTransport(TransportType.NamedPipe)
            .RegisterService<ICalculator>("calculator", new CalculatorService())
            .RegisterService<IDataProcessor>("dataProcessor", new DataProcessorService())
            .RegisterService<IRemoteObjectFactory>("objectFactory", new RemoteObjectFactoryService())
            .RegisterService<IChatService>("chatService", new ChatService())
            .RegisterService<ICallbackService>("callbackService", new CallbackService())
            .RegisterService<IEventHandlerService>("eventHandlerService", new CallbackService())
            .RegisterService<IWorkflowOrchestrator>("workflowOrchestrator", new WorkflowOrchestratorService())
            .RegisterService<IEnvironmentInfoService>("envInfo", new EnvironmentInfoService())
            .Build();

        _guardian.ClientConnected += (_, clientId) =>
        {
            Console.WriteLine($"[Server] Client connected: {clientId}");
        };

        _guardian.ClientDisconnected += (_, e) =>
        {
            Console.WriteLine($"[Server] Client disconnected: {e.ClientId} (reason: {e.Reason})");
        };

        // Use the same endpoint as the client
        var prop = typeof(ServerGuardian).GetProperty("Endpoint",
            BindingFlags.Instance | BindingFlags.Public);
        if (prop != null && prop.CanWrite)
        {
            prop.SetValue(_guardian, endpoint);
            Console.WriteLine($"[Server] Listening on: {endpoint}");
        }

        await _guardian.StartAsync(ct);
        Console.WriteLine("[Server] Started. Waiting for client...");

        // Keep running until cancelled
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }

        Console.WriteLine("[Server] Shutting down...");
    }

    public async ValueTask DisposeAsync()
    {
        if (_guardian != null)
            await _guardian.DisposeAsync();
    }
}
