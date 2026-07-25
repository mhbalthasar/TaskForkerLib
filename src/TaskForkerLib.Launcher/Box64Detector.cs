// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Runtime.InteropServices;

namespace TaskForkerLib.Launcher;

public class Box64Detector
{
    private static readonly string[] CommonBox64Paths =
    {
        "/usr/local/bin/box64",
        "/usr/bin/box64",
        "/opt/box64/box64",
        "/opt/homebrew/bin/box64",
    };

    public virtual string? FindBox64Executable()
    {
        if (!IsUnix())
            return null;

        var envPath = Environment.GetEnvironmentVariable("BOX64_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        foreach (var path in CommonBox64Paths)
        {
            if (File.Exists(path))
                return path;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (pathEnv != null)
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                var candidate = Path.Combine(dir, "box64");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public virtual bool IsBox64Installed()
    {
        return FindBox64Executable() != null;
    }

    public virtual bool IsBinfmtConfigured()
    {
        try
        {
            var binfmtPath = "/proc/sys/fs/binfmt_misc/box64";
            if (File.Exists(binfmtPath))
            {
                var content = File.ReadAllText(binfmtPath);
                return content.Contains("enabled", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    public virtual Box64DetectionResult Detect()
    {
        var executable = FindBox64Executable();
        return new Box64DetectionResult
        {
            Executable = executable,
            Version = Environment.GetEnvironmentVariable("BOX64_VERSION"),
            IsInstalled = executable != null,
            IsBinfmtConfigured = IsBinfmtConfigured(),
        };
    }

    private static bool IsUnix() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ||
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
}

public class Box64DetectionResult
{
    public string? Executable { get; set; }
    public string? Version { get; set; }
    public bool IsInstalled { get; set; }
    public bool IsBinfmtConfigured { get; set; }
}
