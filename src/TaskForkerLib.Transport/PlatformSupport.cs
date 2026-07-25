// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Runtime.InteropServices;

namespace TaskForkerLib.Transport;

public static class PlatformSupport
{
    public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    public static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    public static bool IsMacOS => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
    public static bool IsUnix => IsLinux || IsMacOS;

    public static string GetOSDescription()
    {
        if (IsWindows) return "windows";
        if (IsLinux) return "linux";
        if (IsMacOS) return "macos";
        return RuntimeInformation.OSDescription;
    }

    public static Architecture GetArchitecture()
    {
        return RuntimeInformation.OSArchitecture;
    }

    public static bool IsX64 => GetArchitecture() == Architecture.X64;
    public static bool IsArm64 => GetArchitecture() == Architecture.Arm64;
    public static bool IsArm => GetArchitecture() == Architecture.Arm;
}
