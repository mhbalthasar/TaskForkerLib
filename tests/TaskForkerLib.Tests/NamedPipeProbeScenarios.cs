using TaskForkerLib.Abstractions;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;

internal static class NamedPipeProbeScenarios
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var endpoint = $"taskforker://localhost/probe-{Guid.NewGuid():N}";
        await using var serverTransport = new NamedPipeTransport();
        await using var clientTransport = new NamedPipeTransport();
        var manager = new RemoteObjectManager();
        manager.RegisterService("calc", new ProbeService());

        var accept = serverTransport.ListenAsync(endpoint).AsTask();
        await using var clientConnection = await clientTransport.ConnectAsync(endpoint);
        await using var serverConnection = await accept.WaitAsync(TimeSpan.FromSeconds(5));
        await using var server = new ObjectChannel(serverConnection, manager);
        await using var client = new ObjectChannel(clientConnection, new RemoteObjectManager());
        server.StartReading();
        client.StartReading();

        var handle = await client.LookupServiceAsync("calc").AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));
        if (!handle.HasValue)
            throw new InvalidOperationException("Named Pipe service lookup returned no handle.");
    }

    private sealed class ProbeService
    {
        public int Add(int left, int right) => left + right;
    }
}
