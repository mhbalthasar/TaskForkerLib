// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;
using TaskForkerLib.Launcher;

namespace TaskForkerLib.Guardian;

public class ServerGuardian : IServerGuardian
{
    private readonly ITransport _transport;
    private readonly RemoteObjectManager _localManager;
    private readonly FastSerializer _serializer;
    private readonly Configuration.GuardConfig? _config;
    private readonly GuardianEventDispatcher _events = new();
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private readonly object _clientStateGate = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private TaskCompletionSource<bool> _clientStateChanged = NewSignal();
    private long _connectionGeneration;
    private TimeSpan _heartbeatInterval = TimeSpan.FromSeconds(1);
    private TimeSpan _deadThreshold = TimeSpan.FromSeconds(3);
    private TimeSpan _environmentHandshakeTimeout = TimeSpan.FromSeconds(5);
    private bool _restartClientOnLoss;

    private readonly ConcurrentDictionary<string, GuardedClient> _clients = new();

    public string Endpoint { get; set; } = "";
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public IReadOnlyCollection<string> ConnectedClients => _clients.Keys.ToArray();
    public TimeSpan HeartbeatInterval { get => _heartbeatInterval; set => _heartbeatInterval = value; }
    public TimeSpan DeadThreshold { get => _deadThreshold; set => _deadThreshold = value; }
    public TimeSpan EnvironmentHandshakeTimeout
    {
        get => _environmentHandshakeTimeout;
        set => _environmentHandshakeTimeout = value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value));
    }
    public bool RestartClientOnLoss { get => _restartClientOnLoss; set => _restartClientOnLoss = value; }

    /// <summary>
    /// Overrides external process creation. The attempt number starts at one and
    /// the result indicates whether replacement startup was initiated. A true
    /// result is successful only after a newer connection answers a heartbeat.
    /// </summary>
    public Func<int, CancellationToken, ValueTask<bool>>? ClientRestartHandler { get; set; }

    public event EventHandler<PeerLostReason>? PeerLost;
    public event EventHandler<string>? ClientConnected;
    public event EventHandler<(string ClientId, PeerLostReason Reason)>? ClientDisconnected;
    public event EventHandler<(string Name, RemoteHandleId Handle)>? ServiceRegistered;
    public event EventHandler<ClientRestartEvent>? ClientRestarting;
    public event EventHandler<ClientRestartEvent>? ClientRestarted;
    public event EventHandler<ClientRestartEvent>? ClientRestartFailed;

    public RemoteObjectManager RemoteManager { get; } // per-last-client, simplified

    public ServerGuardian(ITransport transport, RemoteObjectManager localManager,
        FastSerializer? serializer = null, Configuration.GuardConfig? config = null)
    {
        _transport = transport;
        _localManager = localManager;
        _serializer = serializer ?? new FastSerializer();
        _config = config;
        RemoteManager = new RemoteObjectManager(serializer);

        if (config != null)
        {
            _environmentHandshakeTimeout = TimeSpan.FromMilliseconds(
                Math.Max(1, config.Guardian.EnvironmentHandshakeTimeoutMs));
            _heartbeatInterval = TimeSpan.FromMilliseconds(config.Guardian.HeartbeatIntervalMs);
            _deadThreshold = TimeSpan.FromMilliseconds(config.Guardian.DeadThresholdMs);
            _restartClientOnLoss = config.Guardian.RestartClientOnLoss;
        }
    }

    public PathConverter GetPathConverter(string clientId) =>
        _clients.TryGetValue(clientId, out var client)
            ? client.Channel.RemotePathConverter
            : throw new KeyNotFoundException($"Client '{clientId}' is not connected.");

    public async ValueTask StartAsync(CancellationToken ct = default)
    {
        if (IsRunning)
            return;
        if (string.IsNullOrEmpty(Endpoint))
            Endpoint = _config?.Server.Endpoint ?? "taskforker://localhost/default";

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        foreach (var service in _localManager.RegisteredServices)
            _events.Dispatch(ServiceRegistered, this, (service.Key, service.Value), nameof(ServiceRegistered));
        _acceptLoop = AcceptClientsAsync(_cts.Token);
        await Task.Yield();
    }

    private async Task AcceptClientsAsync(CancellationToken ct)
    {
        var maxClients = Math.Max(1, _config?.Server.MaxClients ?? 64);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_clients.Count >= maxClients)
                {
                    await Task.Delay(50, ct);
                    continue;
                }

                IConnection? connection = null;
                GuardedClient? client = null;
                try
                {
                    connection = await _transport.ListenAsync(Endpoint, ct);
                    if (connection is IPeerPresenceConnection peerPresence)
                        await peerPresence.WaitForPeerAsync(ct);

                    client = await PrepareClientAsync(connection, ct);
                    connection = null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (connection != null)
                    {
                        try { await connection.DisposeAsync(); }
                        catch { }
                    }
                    break;
                }
                catch (Exception ex)
                {
                    if (connection != null)
                    {
                        try { await connection.DisposeAsync(); }
                        catch { }
                    }
                    if (!ct.IsCancellationRequested)
                        Console.Error.WriteLine(
                            $"[TaskForker] Rejected client connection: {ex.Message}");
                    continue;
                }

                if (_transport.TransportType == TransportType.SharedMemory)
                {
                    while (!ct.IsCancellationRequested &&
                        _clients.ContainsKey(client.Connection.ConnectionId))
                        await Task.Delay(50, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Console.Error.WriteLine($"[TaskForker] Accept loop failed: {ex.Message}");
        }
    }

    private async Task<GuardedClient> PrepareClientAsync(
        IConnection connection, CancellationToken cancellationToken)
    {
        var channel = new ObjectChannel(connection, _localManager, _serializer);
        if (_config != null)
        {
            channel.SetLocalEnvironment(new VirtualEnvironmentInfo
            {
                RuntimePaths = new Dictionary<string, string>(_config.Server.RuntimePaths,
                    StringComparer.OrdinalIgnoreCase),
            });
        }

        var generation = Interlocked.Increment(ref _connectionGeneration);
        var client = new GuardedClient(connection, channel, generation);
        channel.Closed += _ => client.Closed.TrySetResult(true);
        channel.PongReceived += () => MarkClientHealthy(client);

        try
        {
            channel.StartReading();
            var handshake = Task.WhenAll(
                channel.LocalEnvironmentDescriptionSent,
                channel.RemoteEnvironmentReady,
                channel.LocalEnvironmentAcknowledged);
            await handshake.WaitAsync(_environmentHandshakeTimeout, cancellationToken);
            if (client.Closed.Task.IsCompleted || !connection.IsConnected)
                throw new EndOfStreamException(
                    "The client connection closed during environment negotiation.");

            if (!_clients.TryAdd(connection.ConnectionId, client))
                throw new InvalidOperationException(
                    $"A client with id '{connection.ConnectionId}' is already connected.");
            if (client.Closed.Task.IsCompleted || !connection.IsConnected)
            {
                _clients.TryRemove(connection.ConnectionId, out _);
                throw new EndOfStreamException(
                    "The client connection closed before it became ready.");
            }

            SignalClientStateChanged();
            _events.Dispatch(ClientConnected, this, connection.ConnectionId, nameof(ClientConnected));
            client.MonitorTask = MonitorClientAsync(connection.ConnectionId, client, cancellationToken);
            return client;
        }
        catch
        {
            _clients.TryRemove(connection.ConnectionId, out _);
            try { await channel.DisposeAsync(); }
            catch { }
            throw;
        }
    }

    public async ValueTask StopAsync()
    {
        _cts?.Cancel();
        var clients = _clients.Values.ToArray();
        foreach (var client in clients)
            await client.Channel.DisposeAsync();
        if (_acceptLoop != null)
        {
            try { await _acceptLoop; }
            catch (OperationCanceledException) { }
        }
        var monitors = clients.Select(x => x.MonitorTask).Where(x => x != null).Cast<Task>().ToArray();
        if (monitors.Length > 0)
            await Task.WhenAll(monitors);
        _clients.Clear();
        _cts?.Dispose();
        _cts = null;
        _acceptLoop = null;
    }

    private async Task MonitorClientAsync(string clientId, GuardedClient client, CancellationToken ct)
    {
        PeerLostReason? lostReason = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = Task.Delay(_heartbeatInterval, ct);
                if (await Task.WhenAny(delay, client.Closed.Task) == client.Closed.Task)
                {
                    lostReason = client.Channel.RemoteRequestedDisconnect
                        ? PeerLostReason.GracefulDisconnect
                        : PeerLostReason.ConnectionClosed;
                    break;
                }

                try
                {
                    await client.Channel.SendAsync(MessageType.Ping, 0,
                        Array.Empty<byte>(), ct);
                }
                catch
                {
                    lostReason = PeerLostReason.ConnectionClosed;
                    break;
                }

                if (client.TimeSinceLastPong > _deadThreshold)
                {
                    lostReason = PeerLostReason.HeartbeatTimeout;
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            lostReason = PeerLostReason.ConnectionClosed;
        }
        finally
        {
            await client.Channel.DisposeAsync();
            _clients.TryRemove(clientId, out _);
            SignalClientStateChanged();
            if (lostReason.HasValue && !ct.IsCancellationRequested)
            {
                _events.Dispatch(ClientDisconnected, this,
                    (clientId, lostReason.Value), nameof(ClientDisconnected));
                _events.Dispatch(PeerLost, this, lostReason.Value, nameof(PeerLost));
                if (RestartClientOnLoss && lostReason.Value != PeerLostReason.GracefulDisconnect)
                    await RestartClientAsync(clientId, ct);
            }
        }
    }

    public string? GetClientRestartConfigurationError()
    {
        if (ClientRestartHandler != null)
            return null;
        if (_config == null)
            return "Client restart requires a GuardConfig or a ClientRestartHandler.";
        try
        {
            _ = new ProcessSpawner(_config).CreateClientLaunchPlan();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task RestartClientAsync(string clientId, CancellationToken ct)
    {
        var configurationError = GetClientRestartConfigurationError();
        if (configurationError != null)
        {
            var failed = new ClientRestartEvent(clientId, 0, TimeSpan.Zero, false, configurationError);
            _events.Dispatch(ClientRestartFailed, this, failed, nameof(ClientRestartFailed));
            Console.Error.WriteLine($"[TaskForker] Client restart is not configured: {configurationError}");
            return;
        }

        var options = _config?.Guardian ?? new Configuration.GuardianConfig();
        var maxAttempts = Math.Max(1, options.RestartMaxAttempts);
        var initialDelayMs = Math.Max(0, options.RestartInitialDelayMs);
        var maxDelayMs = Math.Max(initialDelayMs, options.RestartMaxDelayMs);
        var backoff = Math.Max(1.0, options.RestartBackoffFactor);

        await _restartGate.WaitAsync(ct);
        try
        {
            for (var attempt = 1; attempt <= maxAttempts && !ct.IsCancellationRequested; attempt++)
            {
                var delayMs = attempt == 1
                    ? initialDelayMs
                    : Math.Min(maxDelayMs, initialDelayMs * Math.Pow(backoff, attempt - 1));
                var delay = TimeSpan.FromMilliseconds(delayMs);
                _events.Dispatch(ClientRestarting, this,
                    new ClientRestartEvent(clientId, attempt, delay), nameof(ClientRestarting));

                if (delay > TimeSpan.Zero)
                {
                    try { await Task.Delay(delay, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                }

                System.Diagnostics.Process? process = null;
                try
                {
                    var generation = Volatile.Read(ref _connectionGeneration);
                    bool started;
                    if (ClientRestartHandler != null)
                    {
                        started = await ClientRestartHandler(attempt, ct);
                    }
                    else
                    {
                        process = StartConfiguredClient();
                        started = true;
                    }
                    if (!started)
                        throw new InvalidOperationException("The replacement client could not be started.");

                    await WaitForHealthyReplacementAsync(generation, process, ct);
                    process?.Dispose();
                    process = null;
                    _events.Dispatch(ClientRestarted, this,
                        new ClientRestartEvent(clientId, attempt, delay), nameof(ClientRestarted));
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    StopUnhealthyReplacement(process);
                    var willRetry = attempt < maxAttempts;
                    _events.Dispatch(ClientRestartFailed, this,
                        new ClientRestartEvent(clientId, attempt, delay, willRetry, ex.Message),
                        nameof(ClientRestartFailed));
                    if (!willRetry)
                        Console.Error.WriteLine(
                            $"[TaskForker] Client restart failed after {attempt} attempts: {ex.Message}");
                }
            }
        }
        finally
        {
            _restartGate.Release();
        }
    }

    private System.Diagnostics.Process StartConfiguredClient()
    {
        return new ProcessSpawner(_config!).SpawnClient()
            ?? throw new InvalidOperationException("Failed to start the replacement client process.");
    }

    private async Task WaitForHealthyReplacementAsync(
        long afterGeneration, System.Diagnostics.Process? process, CancellationToken ct)
    {
        var configuredGrace = _config?.Guardian.RestartStartupGraceMs ?? 500;
        var minimumGrace = Math.Max(_heartbeatInterval.TotalMilliseconds * 2, _deadThreshold.TotalMilliseconds);
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, Math.Max(configuredGrace, minimumGrace)));
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_clients.Values.Any(client =>
                    client.Generation > afterGeneration && client.Healthy.Task.IsCompletedSuccessfully))
                return;
            if (process is { HasExited: true })
                throw new InvalidOperationException(
                    $"The replacement client exited with code {process.ExitCode} before becoming healthy.");

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException(
                    $"The replacement client did not reconnect and answer a heartbeat within {timeout}.");

            var stateChanged = GetClientStateChangedTask();
            var wait = remaining < TimeSpan.FromMilliseconds(50)
                ? remaining
                : TimeSpan.FromMilliseconds(50);
            await Task.WhenAny(stateChanged, Task.Delay(wait, ct));
        }
    }

    private static void StopUnhealthyReplacement(System.Diagnostics.Process? process)
    {
        if (process == null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[TaskForker] Failed to stop an unhealthy replacement client: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }

    private void MarkClientHealthy(GuardedClient client)
    {
        client.MarkPong();
        SignalClientStateChanged();
    }

    private Task GetClientStateChangedTask()
    {
        lock (_clientStateGate)
            return _clientStateChanged.Task;
    }

    private void SignalClientStateChanged()
    {
        TaskCompletionSource<bool> signal;
        lock (_clientStateGate)
        {
            signal = _clientStateChanged;
            _clientStateChanged = NewSignal();
        }
        signal.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _transport.DisposeAsync();
    }

    private class GuardedClient
    {
        public IConnection Connection { get; }
        public ObjectChannel Channel { get; }
        public TaskCompletionSource<bool> Closed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Healthy { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? MonitorTask { get; set; }
        public long Generation { get; }
        private long _lastPongUtcTicks = DateTime.UtcNow.Ticks;
        public TimeSpan TimeSinceLastPong =>
            DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastPongUtcTicks), DateTimeKind.Utc);

        public GuardedClient(IConnection connection, ObjectChannel channel, long generation)
        {
            Connection = connection;
            Channel = channel;
            Generation = generation;
        }

        public void MarkPong()
        {
            Interlocked.Exchange(ref _lastPongUtcTicks, DateTime.UtcNow.Ticks);
            Healthy.TrySetResult(true);
        }
    }
}
