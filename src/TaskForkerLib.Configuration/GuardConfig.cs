// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Text.Json.Serialization;

namespace TaskForkerLib.Configuration;

public class GuardConfig
{
    [JsonPropertyName("server")]
    public ServerConfig Server { get; set; } = new();

    [JsonPropertyName("client")]
    public ClientConfig Client { get; set; } = new();

    [JsonPropertyName("launcher")]
    public LauncherConfig Launcher { get; set; } = new();

    [JsonPropertyName("guardian")]
    public GuardianConfig Guardian { get; set; } = new();

    [JsonPropertyName("remoting")]
    public RemotingConfig Remoting { get; set; } = new();

    public static GuardConfig Load(string jsonPath)
    {
        return ConfigLoader.LoadFile(jsonPath);
    }

    public void Save(string jsonPath)
    {
        var text = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(jsonPath, text);
    }
}

public class ServerConfig
{
    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = "taskforker://localhost/default";

    [JsonPropertyName("transport")]
    public string Transport { get; set; } = "auto";

    [JsonPropertyName("max_clients")]
    public int MaxClients { get; set; } = 64;

    [JsonPropertyName("runtime_paths")]
    public Dictionary<string, string> RuntimePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class ClientConfig
{
    [JsonPropertyName("server_endpoint")]
    public string ServerEndpoint { get; set; } = "taskforker://localhost/default";

    [JsonPropertyName("transport")]
    public string Transport { get; set; } = "auto";

    [JsonPropertyName("needs_windows_vm")]
    public bool NeedsWindowsVm { get; set; } = false;

    [JsonPropertyName("needs_x64_vm")]
    public bool NeedsX64Vm { get; set; } = false;

    [JsonPropertyName("needs_linux_vm")]
    public bool NeedsLinuxVm { get; set; } = false;

    [JsonPropertyName("needs_x86_vm")]
    public bool NeedsX86Vm { get; set; } = false;

    [JsonPropertyName("auto_terminate_on_lost")]
    public bool AutoTerminateOnLost { get; set; } = true;

    [JsonPropertyName("reconnect_enabled")]
    public bool ReconnectEnabled { get; set; } = false;

    [JsonPropertyName("reconnect_interval_ms")]
    public int ReconnectIntervalMs { get; set; } = 3000;

    [JsonPropertyName("reconnect_max_attempts")]
    public int ReconnectMaxAttempts { get; set; } = 5;
}

public class LauncherConfig
{
    [JsonPropertyName("wine_path")]
    public string WinePath { get; set; } = "";

    [JsonPropertyName("wine_arch")]
    public string WineArch { get; set; } = "win64";

    [JsonPropertyName("wine_prefix")]
    public string WinePrefix { get; set; } = "";

    [JsonPropertyName("box64_path")]
    public string Box64Path { get; set; } = "";

    [JsonPropertyName("box86_path")]
    public string Box86Path { get; set; } = "";

    [JsonPropertyName("wsl_path")]
    public string WslPath { get; set; } = "";

    [JsonPropertyName("wsl_distribution")]
    public string WslDistribution { get; set; } = "";

    [JsonPropertyName("guest_root")]
    public string GuestRoot { get; set; } = "";

    [JsonPropertyName("host_root")]
    public string HostRoot { get; set; } = "";

    [JsonPropertyName("box64_args")]
    public string Box64Args { get; set; } = "";

    [JsonPropertyName("env_vars")]
    public Dictionary<string, string> EnvVars { get; set; } = new()
    {
        ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1"
    };

    [JsonPropertyName("client_executable")]
    public string ClientExecutable { get; set; } = "";

    [JsonPropertyName("client_args")]
    public string ClientArgs { get; set; } = "";

    // Server-provided paths take precedence over local auto-detection when present.
    [JsonPropertyName("server_runtime_paths")]
    public Dictionary<string, string> ServerRuntimePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class GuardianConfig
{
    [JsonPropertyName("environment_handshake_timeout_ms")]
    public int EnvironmentHandshakeTimeoutMs { get; set; } = 5000;

    [JsonPropertyName("heartbeat_interval_ms")]
    public int HeartbeatIntervalMs { get; set; } = 1000;

    [JsonPropertyName("dead_threshold_ms")]
    public int DeadThresholdMs { get; set; } = 3000;

    [JsonPropertyName("enable_reconnect")]
    public bool EnableReconnect { get; set; } = false;

    [JsonPropertyName("restart_client_on_loss")]
    public bool RestartClientOnLoss { get; set; } = true;

    [JsonPropertyName("restart_max_attempts")]
    public int RestartMaxAttempts { get; set; } = 5;

    [JsonPropertyName("restart_initial_delay_ms")]
    public int RestartInitialDelayMs { get; set; } = 250;

    [JsonPropertyName("restart_max_delay_ms")]
    public int RestartMaxDelayMs { get; set; } = 5000;

    [JsonPropertyName("restart_backoff_factor")]
    public double RestartBackoffFactor { get; set; } = 2.0;

    [JsonPropertyName("restart_startup_grace_ms")]
    public int RestartStartupGraceMs { get; set; } = 500;
}

public class RemotingConfig
{
    [JsonPropertyName("known_simple_types")]
    public List<string> KnownSimpleTypes { get; set; } = new();

    [JsonPropertyName("proxy_cache_enabled")]
    public bool ProxyCacheEnabled { get; set; } = true;

    [JsonPropertyName("max_in_flight_calls")]
    public int MaxInFlightCalls { get; set; } = 1024;
}
