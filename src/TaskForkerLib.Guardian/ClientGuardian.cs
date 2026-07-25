// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;
using TaskForkerLib.Launcher;

namespace TaskForkerLib.Guardian;

public class ClientGuardian : IClientGuardian
{
    private readonly ITransport _transport;
    private readonly RemoteObjectManager _localManager;
    private readonly FastSerializer _serializer;
    private readonly Configuration.GuardConfig? _config;
    private readonly GuardianEventDispatcher _events = new();
    private CancellationTokenSource? _cts;
    private IConnection? _connection;
    private ObjectChannel? _channel;
    private Task? _heartbeatTask;
    private TimeSpan _heartbeatInterval = TimeSpan.FromSeconds(1);
    private TimeSpan _deadThreshold = TimeSpan.FromSeconds(3);
    private TimeSpan _environmentHandshakeTimeout = TimeSpan.FromSeconds(5);
    private int _lostSignaled;
    private int _connectionPublished;

    public string ServerEndpoint { get; private set; } = "";
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public bool AutoTerminateOnLost { get; set; } = true;
    public Action<int> ProcessTerminator { get; set; } = Environment.Exit;
    public TimeSpan HeartbeatInterval { get => _heartbeatInterval; set => _heartbeatInterval = value; }
    public TimeSpan DeadThreshold { get => _deadThreshold; set => _deadThreshold = value; }
    public TimeSpan EnvironmentHandshakeTimeout
    {
        get => _environmentHandshakeTimeout;
        set => _environmentHandshakeTimeout = value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public event EventHandler<PeerLostReason>? PeerLost;
    public event EventHandler? Connected;

    public ObjectChannel? Channel => _channel;
    public RemoteObjectManager LocalManager => _localManager;
    public TaskForkerLib.Launcher.PathConverter PathConverter => TaskForkerLib.Launcher.PathConverter.Current;
    public IReadOnlyDictionary<string, string> RemoteRuntimePaths =>
        _channel?.RemoteEnvironment.RuntimePaths ??
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public ClientGuardian(ITransport transport, RemoteObjectManager localManager,
        FastSerializer? serializer = null, Configuration.GuardConfig? config = null)
    {
        _transport = transport;
        _localManager = localManager;
        _serializer = serializer ?? new FastSerializer();
        _config = config;

        if (config != null)
        {
            _environmentHandshakeTimeout = TimeSpan.FromMilliseconds(
                Math.Max(1, config.Guardian.EnvironmentHandshakeTimeoutMs));
            _heartbeatInterval = TimeSpan.FromMilliseconds(config.Guardian.HeartbeatIntervalMs);
            _deadThreshold = TimeSpan.FromMilliseconds(config.Guardian.DeadThresholdMs);
            AutoTerminateOnLost = config.Client.AutoTerminateOnLost;
        }
    }

    public async ValueTask ConnectAsync(string endpoint, CancellationToken ct = default)
    {
        if (IsRunning)
            throw new InvalidOperationException("Client is already connected.");
        Interlocked.Exchange(ref _lostSignaled, 0);
        Volatile.Write(ref _connectionPublished, 0);
        ServerEndpoint = endpoint;
        var connection = await _transport.ConnectAsync(endpoint, ct);
        var channel = new ObjectChannel(connection, _localManager, _serializer);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _connection = connection;
        _channel = channel;
        _cts = cts;
        channel.Closed += _ =>
        {
            if (Volatile.Read(ref _connectionPublished) != 0 &&
                ReferenceEquals(_channel, channel) &&
                _cts is { IsCancellationRequested: false })
                OnServerLost(PeerLostReason.ConnectionClosed);
        };
        try
        {
            channel.StartReading();
            await CompleteEnvironmentHandshakeAsync(channel, cts.Token);
            if (!connection.IsConnected)
                throw new EndOfStreamException(
                    "The server connection closed during environment negotiation.");

            Volatile.Write(ref _connectionPublished, 1);
            if (!connection.IsConnected || cts.IsCancellationRequested)
                throw new EndOfStreamException(
                    "The server connection closed before it became ready.");

            _heartbeatTask = HeartbeatLoopAsync(cts.Token);
            _events.Dispatch(Connected, this, nameof(Connected));
        }
        catch
        {
            Volatile.Write(ref _connectionPublished, 0);
            cts.Cancel();
            _channel = null;
            _connection = null;
            _cts = null;
            try { await channel.DisposeAsync(); }
            catch { }
            cts.Dispose();
            throw;
        }
    }

    private async Task CompleteEnvironmentHandshakeAsync(
        ObjectChannel channel, CancellationToken cancellationToken)
    {
        var handshake = Task.WhenAll(
            channel.LocalEnvironmentDescriptionSent,
            channel.RemoteEnvironmentReady,
            channel.LocalEnvironmentAcknowledged);
        await handshake.WaitAsync(_environmentHandshakeTimeout, cancellationToken);
    }

    public async ValueTask StartAsync(CancellationToken ct = default)
    {
        var endpoint = _config?.Client.ServerEndpoint ?? "taskforker://localhost/default";
        await ConnectAsync(endpoint, ct);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var lastPong = DateTime.UtcNow;

        if (_channel != null)
            _channel.PongReceived += () => lastPong = DateTime.UtcNow;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_heartbeatInterval, ct);

                if (_channel == null) break;

                try
                {
                    await _channel.SendAsync(MessageType.Ping, 0,
                        Array.Empty<byte>(), ct);
                }
                catch
                {
                    break;
                }

                if ((DateTime.UtcNow - lastPong) > _deadThreshold)
                {
                    OnServerLost(PeerLostReason.HeartbeatTimeout);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }

        if (!ct.IsCancellationRequested)
            OnServerLost(PeerLostReason.ConnectionClosed);
    }

    internal void OnPongReceived()
    {
        // Called from message handler when Pong arrives
        // This would be wired via a message router
    }

    private void OnServerLost(PeerLostReason reason)
    {
        if (Interlocked.Exchange(ref _lostSignaled, 1) != 0)
            return;
        _cts?.Cancel();

        if (AutoTerminateOnLost)
        {
            Console.Error.WriteLine($"[TaskForker] Server lost ({reason}). Auto-terminating.");
            GuardianEventDispatcher.QueueCritical(
                () => ProcessTerminator(-1), nameof(ProcessTerminator));
        }

        _events.Dispatch(PeerLost, this, reason, nameof(PeerLost));
    }

    public async ValueTask StopAsync()
    {
        Volatile.Write(ref _connectionPublished, 0);
        _cts?.Cancel();
        var heartbeatTask = _heartbeatTask;
        if (_channel != null)
        {
            try
            {
                await _channel.DisconnectAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            }
            catch { }
            await _channel.DisposeAsync();
            _channel = null;
        }
        if (_connection != null)
            await _connection.DisposeAsync();
        _connection = null;
        if (heartbeatTask != null)
        {
            try { await heartbeatTask; }
            catch (OperationCanceledException) { }
        }
        _heartbeatTask = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _transport.DisposeAsync();
    }
}
