// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Diagnostics;
using TaskForkerLib.Configuration;

namespace TaskForkerLib.Launcher;

public sealed record ClientLaunchPlan(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    VirtualEnvironmentInfo VirtualEnvironment)
{
    public string DisplayCommandLine => string.Join(" ",
        new[] { FileName }.Concat(Arguments).Select(Quote));

    private static string Quote(string value) => value.Any(char.IsWhiteSpace)
        ? $"\"{value.Replace("\"", "\\\"")}\""
        : value;
}

public class ProcessSpawner
{
    private readonly GuardConfig _config;
    private readonly VirtualEnvironmentResolver _resolver;

    public ProcessSpawner(GuardConfig config)
    {
        _config = config;
        _resolver = new VirtualEnvironmentResolver(config);
    }

    public ProcessSpawner(GuardConfig config, VirtualEnvironmentResolver resolver)
    {
        _config = config;
        _resolver = resolver;
    }

    public Process? SpawnClient(string? customExe = null, string? customArgs = null)
    {
        var plan = CreateClientLaunchPlan(customExe, customArgs);
        return SpawnClient(plan);
    }

    public Process SpawnClient(ClientLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        Console.WriteLine($"[Launcher] Spawning: {plan.DisplayCommandLine}");
        Console.WriteLine($"[Launcher] Virtual env: {plan.VirtualEnvironment.Kind}");

        var psi = new ProcessStartInfo
        {
            FileName = plan.FileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in plan.Arguments)
            psi.ArgumentList.Add(argument);

        foreach (var (key, value) in plan.Environment)
        {
            if (value != null)
                psi.EnvironmentVariables[key] = value;
        }

        var process = Process.Start(psi);
        if (process == null)
            throw new InvalidOperationException("Failed to start client process.");

        _ = PumpLinesAsync(process.StandardOutput, line => Console.WriteLine($"[Client stdout] {line}"));
        _ = PumpLinesAsync(process.StandardError, line => Console.Error.WriteLine($"[Client stderr] {line}"));

        return process;
    }

    public ClientLaunchPlan CreateClientLaunchPlan(string? customExe = null, string? customArgs = null)
    {
        var envInfo = _resolver.Resolve();
        var exe = customExe ?? _config.Launcher.ClientExecutable;
        var args = customArgs ?? _config.Launcher.ClientArgs;

        if (string.IsNullOrWhiteSpace(exe))
            throw new InvalidOperationException("No client executable specified in config or parameter.");

        envInfo.ClientExecutable = exe;
        envInfo.ClientArgs = args;
        var invocation = envInfo.BuildInvocation(exe, args);
        var env = envInfo.BuildEnvironment();
        var launcher = ResolveHostExecutable(invocation.FileName)
            ?? throw new FileNotFoundException(
                $"The client launcher '{invocation.FileName}' was not found as a file or on PATH.",
                invocation.FileName);

        return new ClientLaunchPlan(launcher, invocation.Arguments, env, envInfo);
    }

    private static string? ResolveHostExecutable(string executable)
    {
        if (File.Exists(executable))
            return Path.GetFullPath(executable);
        return RuntimeLocator.Find(Path.GetFileName(executable), executable);
    }

    private static async Task PumpLinesAsync(StreamReader reader, Action<string> write)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
                write(line);
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    public static bool IsOnUnix()
    {
        return OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
    }
}
