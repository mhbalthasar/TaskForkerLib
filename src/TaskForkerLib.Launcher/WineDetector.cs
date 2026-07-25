// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Runtime.InteropServices;

namespace TaskForkerLib.Launcher;

public class WineDetector
{
    private static readonly string[] CommonWinePaths =
    {
        "/usr/bin/wine",
        "/usr/local/bin/wine",
        "/opt/wine/bin/wine",
        "/opt/homebrew/bin/wine",
        "/snap/bin/wine",
    };

    private static readonly string[] CommonWinePrefixes =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wine"),
        "/opt/wineprefix/default",
    };

    public virtual string? FindWineExecutable()
    {
        if (!IsUnix())
            return null;

        var envPath = Environment.GetEnvironmentVariable("WINE");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        foreach (var path in CommonWinePaths)
        {
            if (File.Exists(path))
                return path;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (pathEnv != null)
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                var candidate = Path.Combine(dir, "wine");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public virtual string? FindWinePrefix()
    {
        if (!IsUnix())
            return null;

        var envPrefix = Environment.GetEnvironmentVariable("WINEPREFIX");
        if (!string.IsNullOrEmpty(envPrefix) && Directory.Exists(envPrefix))
            return envPrefix;

        foreach (var prefix in CommonWinePrefixes)
        {
            if (Directory.Exists(prefix))
                return prefix;
        }

        return null;
    }

    public virtual string? GetWineArchitecture()
    {
        var configured = Environment.GetEnvironmentVariable("WINEARCH");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var prefix = FindWinePrefix();
        if (prefix == null)
            return null;
        try
        {
            var registry = Path.Combine(prefix, "system.reg");
            if (!File.Exists(registry))
                return null;
            foreach (var line in File.ReadLines(registry).Take(20))
            {
                const string marker = "#arch=";
                if (line.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                    return line[marker.Length..].Trim();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return null;
    }

    public virtual bool IsWineInstalled()
    {
        return FindWineExecutable() != null;
    }

    public virtual WineDetectionResult Detect()
    {
        var executable = FindWineExecutable();
        return new WineDetectionResult
        {
            Executable = executable,
            Prefix = FindWinePrefix(),
            Architecture = GetWineArchitecture(),
            IsInstalled = executable != null,
        };
    }

    private static bool IsUnix() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ||
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
}

public class WineDetectionResult
{
    public string? Executable { get; set; }
    public string? Prefix { get; set; }
    public bool IsInstalled { get; set; }
    public string? Architecture { get; set; }
}
