// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Xml.Linq;

namespace TaskForkerLib.Configuration;

public class ConfigLoader
{
    public GuardConfig Load(string? path = null)
    {
        if (path != null && File.Exists(path))
            return LoadFile(path);

        var candidates = new[]
        {
            path,
            ".config",
            "taskforker.config",
            "TaskForkerLib.config",
            "taskforker.json",
            "config.json",
            Path.Combine(AppContext.BaseDirectory, "taskforker.config"),
            Path.Combine(AppContext.BaseDirectory, ".config"),
            Path.Combine(AppContext.BaseDirectory, "TaskForkerLib.config"),
            Path.Combine(AppContext.BaseDirectory, "taskforker.json"),
            Path.Combine(AppContext.BaseDirectory, "config.json"),
            Path.Combine(AppContext.BaseDirectory,
                $"{System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name}.config"),
        };

        var directory = Path.GetDirectoryName(Path.GetFullPath(path ?? "config")) ?? Directory.GetCurrentDirectory();
        candidates = candidates.Concat(Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.config").OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            : []).ToArray();

        foreach (var c in candidates)
        {
            if (c != null && File.Exists(c))
                return LoadFile(c);
        }

        var config = new GuardConfig();
        return config;
    }

    public static GuardConfig LoadFile(string path)
    {
        var content = File.ReadAllText(path);
        if (content.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
            return LoadXml(content);
        return System.Text.Json.JsonSerializer.Deserialize<GuardConfig>(content) ?? new GuardConfig();
    }

    private static GuardConfig LoadXml(string content)
    {
        var root = XDocument.Parse(content).Root;
        var config = new GuardConfig();
        if (root == null)
            return config;

        // Accept both a direct <taskforker> document and the common
        // <configuration><taskforker>...</taskforker></configuration> shape.
        var container = SameName(root, "taskforker")
            ? root
            : root.Elements().FirstOrDefault(x => SameName(x, "taskforker")) ?? root;

        XElement? Section(string name) =>
            container.Elements().FirstOrDefault(x => SameName(x, name));

        static string Normalize(string value) =>
            new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        static bool SameName(XElement element, string name) =>
            Normalize(element.Name.LocalName) == Normalize(name);

        static string? AttributeValue(XElement element, string name) =>
            element.Attributes().FirstOrDefault(a => Normalize(a.Name.LocalName) == Normalize(name))?.Value;

        static string? Value(XElement? section, params string[] names)
        {
            if (section == null)
                return null;
            var wanted = names.Select(Normalize).ToHashSet(StringComparer.Ordinal);
            var attribute = section.Attributes().FirstOrDefault(a => wanted.Contains(Normalize(a.Name.LocalName)));
            if (attribute != null)
                return attribute.Value;
            var child = section.Elements().FirstOrDefault(e => wanted.Contains(Normalize(e.Name.LocalName)));
            return child == null ? null : AttributeValue(child, "value") ?? child.Value;
        }

        static bool Bool(string? value, bool fallback = false) =>
            bool.TryParse(value, out var result) ? result : fallback;

        static int Int(string? value, int fallback) =>
            int.TryParse(value, out var result) ? result : fallback;

        static double Double(string? value, double fallback) =>
            double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : fallback;

        static void ReadMap(XElement? section, string name, IDictionary<string, string> target)
        {
            var map = section?.Elements().FirstOrDefault(x => SameName(x, name));
            if (map == null)
                return;
            foreach (var item in map.Elements())
            {
                var key = AttributeValue(item, "key")
                    ?? AttributeValue(item, "name")
                    ?? (SameName(item, "add") ? null : item.Name.LocalName);
                if (!string.IsNullOrWhiteSpace(key))
                    target[key] = AttributeValue(item, "value") ?? item.Value;
            }
        }

        var server = Section("server");
        var client = Section("client");
        var launcher = Section("launcher");
        var guardian = Section("guardian");

        config.Server.Endpoint = Value(server, "endpoint") ?? config.Server.Endpoint;
        config.Server.Transport = Value(server, "transport") ?? config.Server.Transport;
        config.Server.MaxClients = Int(Value(server, "max_clients", "maxClients"), config.Server.MaxClients);
        ReadMap(server, "runtime_paths", config.Server.RuntimePaths);

        config.Client.ServerEndpoint = Value(client, "server_endpoint", "serverEndpoint") ?? config.Client.ServerEndpoint;
        config.Client.Transport = Value(client, "transport") ?? config.Client.Transport;
        config.Client.NeedsWindowsVm = Bool(Value(client, "needs_windows_vm", "needsWindowsVm"), config.Client.NeedsWindowsVm);
        config.Client.NeedsLinuxVm = Bool(Value(client, "needs_linux_vm", "needsLinuxVm"), config.Client.NeedsLinuxVm);
        config.Client.NeedsX64Vm = Bool(Value(client, "needs_x64_vm", "needsX64Vm"), config.Client.NeedsX64Vm);
        config.Client.NeedsX86Vm = Bool(Value(client, "needs_x86_vm", "needsX86Vm"), config.Client.NeedsX86Vm);
        config.Client.AutoTerminateOnLost = Bool(Value(client, "auto_terminate_on_lost", "autoTerminateOnLost"), config.Client.AutoTerminateOnLost);
        config.Client.ReconnectEnabled = Bool(Value(client, "reconnect_enabled", "reconnectEnabled"), config.Client.ReconnectEnabled);
        config.Client.ReconnectIntervalMs = Int(Value(client, "reconnect_interval_ms", "reconnectIntervalMs"), config.Client.ReconnectIntervalMs);
        config.Client.ReconnectMaxAttempts = Int(Value(client, "reconnect_max_attempts", "reconnectMaxAttempts"), config.Client.ReconnectMaxAttempts);

        config.Launcher.WinePath = Value(launcher, "wine_path", "winePath") ?? config.Launcher.WinePath;
        config.Launcher.WineArch = Value(launcher, "wine_arch", "wineArch") ?? config.Launcher.WineArch;
        config.Launcher.WinePrefix = Value(launcher, "wine_prefix", "winePrefix") ?? config.Launcher.WinePrefix;
        config.Launcher.WslPath = Value(launcher, "wsl_path", "wslPath") ?? config.Launcher.WslPath;
        config.Launcher.WslDistribution = Value(launcher, "wsl_distribution", "wslDistribution") ?? config.Launcher.WslDistribution;
        config.Launcher.Box64Path = Value(launcher, "box64_path", "box64Path") ?? config.Launcher.Box64Path;
        config.Launcher.Box64Args = Value(launcher, "box64_args", "box64Args") ?? config.Launcher.Box64Args;
        config.Launcher.Box86Path = Value(launcher, "box86_path", "box86Path") ?? config.Launcher.Box86Path;
        config.Launcher.ClientExecutable = Value(launcher, "client_executable", "clientExecutable") ?? config.Launcher.ClientExecutable;
        config.Launcher.ClientArgs = Value(launcher, "client_args", "clientArgs") ?? config.Launcher.ClientArgs;
        config.Launcher.HostRoot = Value(launcher, "host_root", "hostRoot") ?? config.Launcher.HostRoot;
        config.Launcher.GuestRoot = Value(launcher, "guest_root", "guestRoot") ?? config.Launcher.GuestRoot;
        ReadMap(launcher, "env_vars", config.Launcher.EnvVars);
        ReadMap(launcher, "server_runtime_paths", config.Launcher.ServerRuntimePaths);

        config.Guardian.EnvironmentHandshakeTimeoutMs = Int(
            Value(guardian, "environment_handshake_timeout_ms", "environmentHandshakeTimeoutMs"),
            config.Guardian.EnvironmentHandshakeTimeoutMs);
        config.Guardian.HeartbeatIntervalMs = Int(Value(guardian, "heartbeat_interval_ms", "heartbeatIntervalMs"), config.Guardian.HeartbeatIntervalMs);
        config.Guardian.DeadThresholdMs = Int(Value(guardian, "dead_threshold_ms", "deadThresholdMs"), config.Guardian.DeadThresholdMs);
        config.Guardian.EnableReconnect = Bool(Value(guardian, "enable_reconnect", "enableReconnect"), config.Guardian.EnableReconnect);
        config.Guardian.RestartClientOnLoss = Bool(Value(guardian, "restart_client_on_loss", "restartClientOnLoss"), config.Guardian.RestartClientOnLoss);
        config.Guardian.RestartMaxAttempts = Int(Value(guardian, "restart_max_attempts", "restartMaxAttempts"), config.Guardian.RestartMaxAttempts);
        config.Guardian.RestartInitialDelayMs = Int(Value(guardian, "restart_initial_delay_ms", "restartInitialDelayMs"), config.Guardian.RestartInitialDelayMs);
        config.Guardian.RestartMaxDelayMs = Int(Value(guardian, "restart_max_delay_ms", "restartMaxDelayMs"), config.Guardian.RestartMaxDelayMs);
        config.Guardian.RestartBackoffFactor = Double(Value(guardian, "restart_backoff_factor", "restartBackoffFactor"), config.Guardian.RestartBackoffFactor);
        config.Guardian.RestartStartupGraceMs = Int(Value(guardian, "restart_startup_grace_ms", "restartStartupGraceMs"), config.Guardian.RestartStartupGraceMs);
        return config;
    }

    public static GuardConfig LoadOrDefault(string? path = null)
    {
        var loader = new ConfigLoader();
        return loader.Load(path);
    }
}
