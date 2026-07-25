// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Configuration;

namespace TaskForkerLib.Launcher;

public class LauncherHost
{
    private readonly GuardConfig _config;
    private readonly WineDetector _wineDetector;
    private readonly Box64Detector _box64Detector;
    private readonly VirtualEnvironmentResolver _resolver;
    private readonly ProcessSpawner _spawner;

    public GuardConfig Config => _config;

    public LauncherHost(GuardConfig config)
    {
        _config = config;
        _wineDetector = new WineDetector();
        _box64Detector = new Box64Detector();
        _resolver = new VirtualEnvironmentResolver(config, _wineDetector, _box64Detector);
        _spawner = new ProcessSpawner(config, _resolver);
    }

    public LauncherHost(string configPath)
        : this(GuardConfig.Load(configPath))
    {
    }

    public LauncherHost()
        : this(ConfigLoader.LoadOrDefault())
    {
    }

    public static LauncherHost Discover(string? configPath = null) =>
        new(ConfigLoader.LoadOrDefault(configPath));

    public static System.Diagnostics.Process? LaunchConfiguredClient(
        string? configPath = null,
        string? exe = null,
        string? args = null) =>
        Discover(configPath).LaunchClient(exe, args);

    public static System.Threading.Tasks.Task<int> LaunchConfiguredClientAndWaitAsync(
        string? configPath = null,
        string? exe = null,
        string? args = null) =>
        Discover(configPath).LaunchAndWaitAsync(exe, args);

    public LauncherInfo GetInfo()
    {
        var wineDetect = _wineDetector.Detect();
        var box64Detect = _box64Detector.Detect();
        var envInfo = _resolver.Resolve();

        return new LauncherInfo
        {
            Config = _config,
            Wine = wineDetect,
            Box64 = box64Detect,
            VirtualEnv = envInfo,
        };
    }

    public System.Diagnostics.Process? LaunchClient(string? exe = null, string? args = null)
    {
        var info = GetInfo();
        Console.WriteLine("=== TaskForker Launcher ===");
        Console.WriteLine($"  Virtual environment: {info.VirtualEnv.Kind}");
        Console.WriteLine($"  Wine: {info.Wine.Executable ?? "not found"}");
        Console.WriteLine($"  Box64: {info.Box64.Executable ?? "not found"}");
        Console.WriteLine($"  Client: {exe ?? _config.Launcher.ClientExecutable}");

        return _spawner.SpawnClient(CreateLaunchPlan(exe, args));
    }

    public ClientLaunchPlan CreateLaunchPlan(string? exe = null, string? args = null) =>
        _spawner.CreateClientLaunchPlan(exe, args);

    public async System.Threading.Tasks.Task<int> LaunchAndWaitAsync(string? exe = null, string? args = null)
    {
        var process = LaunchClient(exe, args);
        if (process == null) return -1;

        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}

public class LauncherInfo
{
    public GuardConfig Config { get; set; } = new();
    public WineDetectionResult Wine { get; set; } = new();
    public Box64DetectionResult Box64 { get; set; } = new();
    public VirtualEnvironmentInfo VirtualEnv { get; set; } = new();
}
