// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Launcher;

public static class RuntimeLocator
{
    public static string? Find(string runtimeName, string? configuredPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeName);
        var names = OperatingSystem.IsWindows() && !runtimeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new[] { runtimeName + ".exe", runtimeName }
            : new[] { runtimeName };

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configuredPath);
            var configured = FindFileOrDirectory(expanded, names) ?? FindOnPath([expanded]);
            if (configured != null)
                return configured;
        }

        foreach (var variable in RuntimeEnvironmentVariables(runtimeName))
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(value))
                continue;
            var expanded = Environment.ExpandEnvironmentVariables(value);
            var fromEnvironment = FindFileOrDirectory(expanded, names) ?? FindOnPath([expanded]);
            if (fromEnvironment != null)
                return fromEnvironment;
        }

        var fromPath = FindOnPath(names);
        if (fromPath != null)
            return fromPath;

        foreach (var root in CommonRoots())
        foreach (var name in names)
        {
            var candidate = Path.Combine(root, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? FindFileOrDirectory(string path, IReadOnlyList<string> names)
    {
        if (File.Exists(path))
            return Path.GetFullPath(path);
        if (!Directory.Exists(path))
            return null;
        foreach (var name in names)
        {
            var candidate = Path.Combine(path, name);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static string? FindOnPath(IEnumerable<string> names)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        foreach (var name in names)
        {
            if (Path.IsPathFullyQualified(name))
                continue;
            var candidate = Path.Combine(directory.Trim('"'), name);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static IEnumerable<string> RuntimeEnvironmentVariables(string runtimeName)
    {
        if (runtimeName.Equals("wine", StringComparison.OrdinalIgnoreCase))
            return ["WINE"];
        if (runtimeName.Equals("box64", StringComparison.OrdinalIgnoreCase))
            return ["BOX64_PATH"];
        if (runtimeName.Equals("box86", StringComparison.OrdinalIgnoreCase))
            return ["BOX86_PATH"];
        if (runtimeName.Equals("wsl", StringComparison.OrdinalIgnoreCase) ||
            runtimeName.Equals("wsl.exe", StringComparison.OrdinalIgnoreCase))
            return ["WSL_PATH", "WSL"];
        return [];
    }

    private static IEnumerable<string> CommonRoots()
    {
        if (OperatingSystem.IsWindows())
            return [Environment.SystemDirectory, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32")];
        return ["/usr/bin", "/usr/local/bin", "/opt/bin", "/opt/homebrew/bin", "/snap/bin"];
    }
}
