using TaskForkerLib;
using TaskForkerLib.Abstractions;
using ExampleDemo.Contracts;

// Scenario 1: Basic RPC with simple type fast-serialization
// Demonstrates: MemoryPack direct serialization of primitives and POCOs

if (args.Length > 0 && args[0] == "--server")
    await RunServer();
else
    await RunClient();

async Task RunServer()
{
    var server = TaskForker.CreateServer()
        .UseTransport(TransportType.TcpLoopback)
        .RegisterService<ICalculator>("calculator", new DemoCalculator())
        .Build();

    await server.StartAsync();
    Console.WriteLine("[S1-Server] Ready. Press Ctrl+C to exit.");
    await Task.Delay(Timeout.Infinite);
}

async Task RunClient()
{
    var client = TaskForker.CreateClient()
        .UseTransport(TransportType.TcpLoopback)
        .Build();

    await client.ConnectAsync("taskforker://localhost/demo-s1");
    Console.WriteLine("[S1-Client] Connected.");

    var calcHandle = await client.Channel!.LookupServiceAsync("calculator");
    var calc = client.Channel.ProxyGenerator.CreateProxy<ICalculator>(calcHandle!.Value);

    Console.WriteLine($"  3 + 4 = {calc.Add(3, 4)}");
    Console.WriteLine($"  10 - 3 = {calc.Subtract(10, 3)}");
    Console.WriteLine($"  6 * 7 = {calc.Multiply(6, 7)}");
    Console.WriteLine($"  10 / 3 = {calc.Divide(10, 3):F2}");

    var c = calc.CreateComplex(1.5, 2.5);
    Console.WriteLine($"  Complex: ({c.Real}, {c.Imaginary})");

    await client.StopAsync();
    Console.WriteLine("[S1-Client] Done.");
}

class DemoCalculator : ICalculator
{
    public int Add(int a, int b) => a + b;
    public int Subtract(int a, int b) => a - b;
    public int Multiply(int a, int b) => a * b;
    public double Divide(double a, double b) => a / b;
    public ComplexNumber CreateComplex(double real, double imag) => new(real, imag);
}
