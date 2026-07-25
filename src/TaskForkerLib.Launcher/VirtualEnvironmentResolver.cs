// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Runtime.InteropServices;
using TaskForkerLib.Configuration;

namespace TaskForkerLib.Launcher;

[Flags]
public enum VirtualEnvironmentKind
{
    None = 0,
    Wine = 1,
    Wsl = 2,
    Box64 = 4,
    Box86 = 8,
    WineBox64 = Wine | Box64,
}

public sealed class VirtualEnvironmentResolver
{
    private readonly GuardConfig _config;
    private readonly WineDetector _wineDetector;
    private readonly Box64Detector _box64Detector;

    public VirtualEnvironmentResolver(GuardConfig config)
        : this(config, new WineDetector(), new Box64Detector())
    {
    }

    public VirtualEnvironmentResolver(
        GuardConfig config,
        WineDetector wineDetector,
        Box64Detector box64Detector)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _wineDetector = wineDetector ?? throw new ArgumentNullException(nameof(wineDetector));
        _box64Detector = box64Detector ?? throw new ArgumentNullException(nameof(box64Detector));
    }

    public VirtualEnvironmentInfo Resolve()
    {
        ValidateRequestedTargets();
        var kind = ResolveOperatingSystemEnvironment();

        var architecture = RuntimeInformation.ProcessArchitecture;
        if (_config.Client.NeedsX64Vm && architecture != Architecture.X64)
        {
            EnsureArchitectureEmulatorSupported(kind, "Box64");
            kind |= VirtualEnvironmentKind.Box64;
        }
        if (_config.Client.NeedsX86Vm && architecture != Architecture.X86)
        {
            EnsureArchitectureEmulatorSupported(kind, "Box86");
            kind |= VirtualEnvironmentKind.Box86;
        }

        var runtimePaths = new Dictionary<string, string>(
            _config.Launcher.ServerRuntimePaths,
            StringComparer.OrdinalIgnoreCase);
        // The authoritative server configuration always wins over a previously
        // received or locally persisted server-runtime map.
        foreach (var item in _config.Server.RuntimePaths)
            runtimePaths[item.Key] = item.Value;

        var winePath = ResolveRuntime("wine", _config.Launcher.WinePath);
        var wslPath = ResolveRuntime("wsl", _config.Launcher.WslPath);
        var box64Path = ResolveRuntime("box64", _config.Launcher.Box64Path);
        var box86Path = ResolveRuntime("box86", _config.Launcher.Box86Path);

        return new VirtualEnvironmentInfo
        {
            Kind = kind,
            WinePath = winePath,
            WslPath = wslPath,
            Box64Path = box64Path,
            Box64Version = Environment.GetEnvironmentVariable("BOX64_VERSION"),
            Box86Path = box86Path,
            Box86Version = Environment.GetEnvironmentVariable("BOX86_VERSION"),
            Box64Args = _config.Launcher.Box64Args,
            WinePrefix = ResolveWinePrefix(),
            WineArch = _config.Launcher.WineArch,
            WslDistribution = FirstNonEmpty(
                _config.Launcher.WslDistribution,
                Environment.GetEnvironmentVariable("WSL_DISTRO_NAME")),
            HostRoot = _config.Launcher.HostRoot,
            GuestRoot = _config.Launcher.GuestRoot,
            EnvVars = new Dictionary<string, string>(_config.Launcher.EnvVars, StringComparer.Ordinal),
            RuntimePaths = runtimePaths,
        };
    }

    private string ResolveRuntime(string name, string configured)
    {
        if (_config.Server.RuntimePaths.TryGetValue(name, out var configuredByServer) && !string.IsNullOrWhiteSpace(configuredByServer))
            return Environment.ExpandEnvironmentVariables(configuredByServer);
        if (_config.Launcher.ServerRuntimePaths.TryGetValue(name, out var serverPath) && !string.IsNullOrWhiteSpace(serverPath))
            return Environment.ExpandEnvironmentVariables(serverPath);

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configured);
            return RuntimeLocator.Find(name, expanded) ?? expanded;
        }

        var detected = name switch
        {
            "wine" => _wineDetector.FindWineExecutable(),
            "box64" => _box64Detector.FindBox64Executable(),
            _ => null,
        };
        return detected ?? RuntimeLocator.Find(name) ?? name;
    }

    private string ResolveWinePrefix()
    {
        if (!string.IsNullOrWhiteSpace(_config.Launcher.WinePrefix))
            return _config.Launcher.WinePrefix;
        return FirstNonEmpty(
                Environment.GetEnvironmentVariable("WINEPREFIX"),
                _wineDetector.FindWinePrefix())
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wine");
    }

    private void ValidateRequestedTargets()
    {
        if (_config.Client.NeedsWindowsVm && _config.Client.NeedsLinuxVm)
            throw new InvalidOperationException(
                "A client cannot require Windows and Linux operating-system environments simultaneously.");
        if (_config.Client.NeedsX64Vm && _config.Client.NeedsX86Vm)
            throw new InvalidOperationException(
                "A client cannot require x64 and x86 architecture environments simultaneously.");
    }

    private VirtualEnvironmentKind ResolveOperatingSystemEnvironment()
    {
        if (_config.Client.NeedsWindowsVm)
        {
            if (OperatingSystem.IsWindows())
                return VirtualEnvironmentKind.None;
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                return VirtualEnvironmentKind.Wine;
            throw new PlatformNotSupportedException(
                "Windows client virtualization requires a Windows host or Wine on Linux/macOS.");
        }

        if (_config.Client.NeedsLinuxVm)
        {
            if (OperatingSystem.IsLinux())
                return VirtualEnvironmentKind.None;
            if (OperatingSystem.IsWindows())
                return VirtualEnvironmentKind.Wsl;
            throw new PlatformNotSupportedException(
                "Linux client virtualization through WSL is supported only on Windows hosts.");
        }

        return VirtualEnvironmentKind.None;
    }

    private static void EnsureArchitectureEmulatorSupported(
        VirtualEnvironmentKind operatingSystemEnvironment,
        string emulator)
    {
        if (OperatingSystem.IsWindows() &&
            (operatingSystemEnvironment & VirtualEnvironmentKind.Wsl) == 0)
            throw new PlatformNotSupportedException(
                $"{emulator} is a Linux runtime. On Windows it must be combined with a WSL Linux environment.");
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(
                $"{emulator} is not supported on the current host operating system.");
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

public sealed class VirtualEnvironmentInfo
{
    public VirtualEnvironmentKind Kind { get; set; }
    public string? WinePath { get; set; }
    public string? WinePrefix { get; set; }
    public string? WineArch { get; set; }
    public string? WslPath { get; set; }
    public string? WslDistribution { get; set; }
    public string? Box64Path { get; set; }
    public string? Box64Version { get; set; }
    public string? Box86Path { get; set; }
    public string? Box86Version { get; set; }
    public string? Box64Args { get; set; }
    public string? HostRoot { get; set; }
    public string? GuestRoot { get; set; }
    public Dictionary<string, string> EnvVars { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RuntimePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ClientExecutable { get; set; }
    public string? ClientArgs { get; set; }

    public bool IsVirtualized => Kind != VirtualEnvironmentKind.None;

    public (string FileName, IReadOnlyList<string> Arguments) BuildInvocation(string clientExe, string? clientArgs = null)
    {
        var arguments = SplitArguments(clientArgs);
        var chain = new List<string>();

        if ((Kind & VirtualEnvironmentKind.Box64) != 0)
        {
            chain.Add(Box64Path ?? "box64");
            chain.AddRange(SplitArguments(Box64Args));
        }
        else if ((Kind & VirtualEnvironmentKind.Box86) != 0)
            chain.Add(Box86Path ?? "box86");

        if ((Kind & VirtualEnvironmentKind.Wine) != 0)
            chain.Add(WinePath ?? "wine");

        chain.Add(clientExe);
        chain.AddRange(arguments);

        if ((Kind & VirtualEnvironmentKind.Wsl) != 0)
        {
            var wslArgs = new List<string>();
            if (!string.IsNullOrWhiteSpace(WslDistribution))
            {
                wslArgs.Add("--distribution");
                wslArgs.Add(WslDistribution);
            }
            wslArgs.Add("--");
            wslArgs.AddRange(chain);
            return (WslPath ?? "wsl", wslArgs);
        }

        return (chain[0], chain.Skip(1).ToArray());
    }

    public string BuildCommandLine(string clientExe, string clientArgs)
    {
        var invocation = BuildInvocation(clientExe, clientArgs);
        return string.Join(" ", new[] { invocation.FileName }.Concat(invocation.Arguments).Select(Quote));
    }

    public Dictionary<string, string?> BuildEnvironment()
    {
        var result = EnvVars.ToDictionary(x => x.Key, x => (string?)x.Value, StringComparer.Ordinal);
        if ((Kind & VirtualEnvironmentKind.Wine) != 0)
        {
            result["WINEPREFIX"] = WinePrefix;
            result["WINEARCH"] = WineArch;
        }
        if ((Kind & VirtualEnvironmentKind.Box64) != 0)
            result["BOX64_LOG"] = "0";
        if ((Kind & VirtualEnvironmentKind.Box86) != 0)
            result["BOX86_LOG"] = "0";
        result[VirtualEnvironmentContext.DescriptorVariable] = VirtualEnvironmentContext.Encode(this);
        return result;
    }

    private static IEnumerable<string> SplitArguments(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];
        // ProcessStartInfo.ArgumentList preserves these tokens. Quoted groups are retained.
        return System.Text.RegularExpressions.Regex.Matches(value, @"[^\s""]+|""([^""]*)""")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value);
    }

    private static string Quote(string value) => value.Any(char.IsWhiteSpace) ? $"\"{value.Replace("\"", "\\\"")}\"" : value;
}
