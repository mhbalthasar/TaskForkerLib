// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Text.Json;

namespace TaskForkerLib.Launcher;

public static class VirtualEnvironmentContext
{
    public const string DescriptorVariable = "TASKFORKER_VIRTUAL_ENV";

    // Environment variables may be installed after the assembly is loaded, so this
    // must not be a process-wide snapshot.
    public static VirtualEnvironmentInfo Current => Detect();

    public static string Encode(VirtualEnvironmentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(info));
    }

    public static VirtualEnvironmentInfo Decode(string descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor);
        return JsonSerializer.Deserialize<VirtualEnvironmentInfo>(Convert.FromBase64String(descriptor)) ?? new();
    }

    public static VirtualEnvironmentInfo Detect() => Detect(Environment.GetEnvironmentVariable);

    public static VirtualEnvironmentInfo Refresh() => Detect();

    public static VirtualEnvironmentInfo Detect(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var descriptor = getEnvironmentVariable(DescriptorVariable);
        if (!string.IsNullOrWhiteSpace(descriptor))
        {
            try
            {
                return Decode(descriptor);
            }
            catch (FormatException) { }
            catch (JsonException) { }
            catch (ArgumentException) { }
        }

        var winePrefix = getEnvironmentVariable("WINEPREFIX");
        var wineArch = getEnvironmentVariable("WINEARCH");
        var winePath = getEnvironmentVariable("WINE");
        var wslDistribution = getEnvironmentVariable("WSL_DISTRO_NAME");
        var wslPath = FirstNonEmpty(getEnvironmentVariable("WSL_PATH"), getEnvironmentVariable("WSL"));
        var box64Path = getEnvironmentVariable("BOX64_PATH");
        var box64Version = getEnvironmentVariable("BOX64_VERSION");
        var box86Path = getEnvironmentVariable("BOX86_PATH");
        var box86Version = getEnvironmentVariable("BOX86_VERSION");

        var kind = VirtualEnvironmentKind.None;
        if (winePrefix is not null || wineArch is not null || winePath is not null ||
            getEnvironmentVariable("WINELOADERNOEXEC") is not null)
            kind |= VirtualEnvironmentKind.Wine;
        if (wslDistribution is not null || getEnvironmentVariable("WSL_INTEROP") is not null)
            kind |= VirtualEnvironmentKind.Wsl;
        if (box64Path is not null || box64Version is not null)
            kind |= VirtualEnvironmentKind.Box64;
        if (box86Path is not null || box86Version is not null)
            kind |= VirtualEnvironmentKind.Box86;

        if ((kind & VirtualEnvironmentKind.Wine) != 0 && string.IsNullOrWhiteSpace(winePrefix))
        {
            var home = getEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home) && home.StartsWith("/", StringComparison.Ordinal))
                winePrefix = home.TrimEnd('/') + "/.wine";
        }

        return new VirtualEnvironmentInfo
        {
            Kind = kind,
            WinePath = winePath,
            WinePrefix = winePrefix,
            WineArch = wineArch,
            WslPath = wslPath,
            WslDistribution = wslDistribution,
            Box64Path = box64Path,
            Box64Version = box64Version,
            Box86Path = box86Path,
            Box86Version = box86Version,
        };
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

public sealed class PathConverter
{
    public static PathConverter Current => new(VirtualEnvironmentContext.Current);

    public VirtualEnvironmentInfo Environment { get; }
    public bool IsVirtualized => Environment.IsVirtualized;

    public PathConverter() : this(VirtualEnvironmentContext.Current) { }

    public PathConverter(VirtualEnvironmentInfo environment)
    {
        Environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    public string ToHost(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!IsVirtualized)
            return path;
        if (TryConfigured(path, Environment.GuestRoot, Environment.HostRoot, out var configured))
            return configured;
        if ((Environment.Kind & VirtualEnvironmentKind.Wine) != 0)
            return WineToHost(path);
        if ((Environment.Kind & VirtualEnvironmentKind.Wsl) != 0)
            return WslToHost(path);
        return path;
    }

    public string ToGuest(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!IsVirtualized)
            return path;
        if (TryConfigured(path, Environment.HostRoot, Environment.GuestRoot, out var configured))
            return configured;
        if ((Environment.Kind & VirtualEnvironmentKind.Wine) != 0)
            return HostToWine(path);
        if ((Environment.Kind & VirtualEnvironmentKind.Wsl) != 0)
            return HostToWsl(path);
        return path;
    }

    private static bool TryConfigured(string value, string? from, string? to, out string result)
    {
        result = value;
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return false;

        var sourceStyle = GetStyle(from);
        if (!TryGetRelative(value, from, sourceStyle, out var relative))
            return false;

        var targetStyle = GetStyle(to);
        result = Join(to, relative, targetStyle);
        return true;
    }

    private string WineToHost(string path)
    {
        if (!TryWindowsDrive(path, out var drive, out var relative))
            return path;

        if (drive == 'Z')
            return Join("/", relative, PathStyle.Unix);

        if (!string.IsNullOrWhiteSpace(Environment.WinePrefix))
        {
            var style = GetStyle(Environment.WinePrefix);
            var driveRoot = drive == 'C'
                ? Join(Environment.WinePrefix, "drive_c", style)
                : Join(Environment.WinePrefix, $"dosdevices/{char.ToLowerInvariant(drive)}:", style);
            return Join(driveRoot, relative, style);
        }

        return path;
    }

    private string HostToWine(string path)
    {
        if (!string.IsNullOrWhiteSpace(Environment.WinePrefix))
        {
            var style = GetStyle(Environment.WinePrefix);
            var driveC = Join(Environment.WinePrefix, "drive_c", style);
            if (TryGetRelative(path, driveC, style, out var relative))
                return Join("C:\\", relative, PathStyle.Windows);

            for (var drive = 'A'; drive <= 'Y'; drive++)
            {
                if (drive == 'C')
                    continue;
                var driveRoot = Join(Environment.WinePrefix,
                    $"dosdevices/{char.ToLowerInvariant(drive)}:", style);
                if (TryGetRelative(path, driveRoot, style, out relative))
                    return Join($"{drive}:\\", relative, PathStyle.Windows);
            }
        }

        return path.StartsWith("/", StringComparison.Ordinal)
            ? Join("Z:\\", path.TrimStart('/'), PathStyle.Windows)
            : path;
    }

    private string WslToHost(string path)
    {
        if (TryUnixMount(path, out var drive, out var relative))
            return Join($"{drive}:\\", relative, PathStyle.Windows);

        if (path.StartsWith("/", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(Environment.WslDistribution))
        {
            var root = $"\\\\wsl.localhost\\{Environment.WslDistribution}";
            return Join(root, path.TrimStart('/'), PathStyle.Windows);
        }

        return path;
    }

    private string HostToWsl(string path)
    {
        if (TryWindowsDrive(path, out var drive, out var relative))
            return Join($"/mnt/{char.ToLowerInvariant(drive)}", relative, PathStyle.Unix);

        if (TryWslUncPath(path, out var distribution, out relative) &&
            (string.IsNullOrWhiteSpace(Environment.WslDistribution) ||
             string.Equals(distribution, Environment.WslDistribution, StringComparison.OrdinalIgnoreCase)))
            return Join("/", relative, PathStyle.Unix);

        return path;
    }

    private static bool TryWindowsDrive(string path, out char drive, out string relative)
    {
        drive = default;
        relative = "";
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            (path[2] != '\\' && path[2] != '/'))
            return false;

        drive = char.ToUpperInvariant(path[0]);
        relative = path[3..].TrimStart('\\', '/');
        return true;
    }

    private static bool TryUnixMount(string path, out char drive, out string relative)
    {
        drive = default;
        relative = "";
        var normalized = Normalize(path, PathStyle.Unix);
        if (!normalized.StartsWith("/mnt/", StringComparison.Ordinal) || normalized.Length < 6 ||
            !char.IsAsciiLetter(normalized[5]) ||
            (normalized.Length > 6 && normalized[6] != '/'))
            return false;

        drive = char.ToUpperInvariant(normalized[5]);
        relative = normalized.Length > 6 ? normalized[7..] : "";
        return true;
    }

    private static bool TryGetRelative(string path, string root, PathStyle style, out string relative)
    {
        relative = "";
        var separator = Separator(style);
        var comparison = style == PathStyle.Windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var normalizedPath = Normalize(path, style);
        var normalizedRoot = TrimRootEnd(Normalize(root, style), style);

        if (string.Equals(normalizedPath, normalizedRoot, comparison))
            return true;

        var prefix = normalizedRoot.EndsWith(separator) ? normalizedRoot : normalizedRoot + separator;
        if (!normalizedPath.StartsWith(prefix, comparison))
            return false;

        relative = normalizedPath[prefix.Length..].TrimStart(separator);
        return true;
    }

    private static string Join(string root, string relative, PathStyle style)
    {
        var separator = Separator(style);
        var normalizedRoot = TrimRootEnd(Normalize(root, style), style);
        var normalizedRelative = Normalize(relative, style).Trim(separator);
        if (normalizedRelative.Length == 0)
            return normalizedRoot;
        return normalizedRoot.EndsWith(separator)
            ? normalizedRoot + normalizedRelative
            : normalizedRoot + separator + normalizedRelative;
    }

    private static string Normalize(string path, PathStyle style) => style == PathStyle.Windows
        ? path.Replace('/', '\\')
        : path.Replace('\\', '/');

    private static string TrimRootEnd(string path, PathStyle style)
    {
        var separator = Separator(style);
        if (style == PathStyle.Unix && path == "/")
            return path;
        if (style == PathStyle.Windows && path.Length == 3 &&
            char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            return path;
        return path.TrimEnd(separator);
    }

    private static PathStyle GetStyle(string path)
    {
        if ((path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') ||
            path.StartsWith("\\\\", StringComparison.Ordinal) ||
            path.StartsWith("//wsl", StringComparison.OrdinalIgnoreCase) ||
            path.Contains('\\'))
            return PathStyle.Windows;
        return PathStyle.Unix;
    }

    private static char Separator(PathStyle style) => style == PathStyle.Windows ? '\\' : '/';

    private static bool TryWslUncPath(string path, out string distribution, out string relative)
    {
        distribution = "";
        relative = "";
        var normalized = Normalize(path, PathStyle.Windows);
        const string localhostPrefix = "\\\\wsl.localhost\\";
        const string legacyPrefix = "\\\\wsl$\\";
        var prefixLength = normalized.StartsWith(localhostPrefix, StringComparison.OrdinalIgnoreCase)
            ? localhostPrefix.Length
            : normalized.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase)
                ? legacyPrefix.Length
                : 0;
        if (prefixLength == 0)
            return false;

        var separator = normalized.IndexOf('\\', prefixLength);
        if (separator < 0)
        {
            distribution = normalized[prefixLength..];
            return distribution.Length > 0;
        }

        distribution = normalized[prefixLength..separator];
        relative = normalized[(separator + 1)..];
        return distribution.Length > 0;
    }

    private enum PathStyle
    {
        Unix,
        Windows,
    }
}
