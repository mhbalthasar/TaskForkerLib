// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using System.Threading.Channels;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

/// <summary>
/// Negotiates the fastest common local transport. A server listens on all
/// candidates until the first confirmed connection selects one protocol.
/// </summary>
public sealed class AutoNegotiatingTransport : ITransport
{
    private readonly IReadOnlyList<ITransportFactory> _candidateFactories;
    private readonly TransportSelectionOptions _options;
    private readonly object _listenerGate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Channel<IConnection> _accepted = Channel.CreateUnbounded<IConnection>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly List<AutoListener> _listeners = new();
    private readonly List<Exception> _listenerErrors = new();
    private readonly ConcurrentBag<ITransport> _clientTransports = new();
    private string? _listenEndpoint;
    private AutoListener? _selectedListener;
    private int _activeListeners;
    private int _disposed;

    public AutoNegotiatingTransport(
        IReadOnlyList<ITransportFactory> candidateFactories,
        TransportSelectionOptions? options = null)
    {
        if (candidateFactories.Count == 0)
            throw new ArgumentException("At least one transport candidate is required.",
                nameof(candidateFactories));
        _candidateFactories = candidateFactories;
        _options = options ?? new TransportSelectionOptions();
        if (_options.ConnectionAttemptTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(options), "Connection attempt timeout must be positive.");
    }

    public string Name => "Auto";
    public TransportType TransportType => TransportType.Auto;
    public bool IsSupported =>
        Volatile.Read(ref _disposed) == 0 && _candidateFactories.Count > 0;
    public TransportType? SelectedTransportType
    {
        get
        {
            lock (_listenerGate)
                return _selectedListener?.Factory.TransportType;
        }
    }

    public async ValueTask<IConnection> ConnectAsync(
        string endpoint, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var failures = new List<Exception>(_candidateFactories.Count);
        foreach (var factory in _candidateFactories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var transport = factory.Create();
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _lifetimeCts.Token);
                attempt.CancelAfter(_options.ConnectionAttemptTimeout);
                var connection = await transport.ConnectAsync(endpoint, attempt.Token);
                _clientTransports.Add(transport);
                return connection;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await DisposeTransportSafelyAsync(transport);
                throw;
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                await DisposeTransportSafelyAsync(transport);
                throw new ObjectDisposedException(nameof(AutoNegotiatingTransport));
            }
            catch (Exception ex)
            {
                failures.Add(new IOException(
                    $"Transport {factory.TransportType} could not connect to '{endpoint}'.", ex));
                await DisposeTransportSafelyAsync(transport);
            }
        }

        throw new AggregateException(
            $"No automatically negotiated transport could connect to '{endpoint}'.", failures);
    }

    public async ValueTask<IConnection> ListenAsync(
        string endpoint, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureListenersStarted(endpoint);
        return await _accepted.Reader.ReadAsync(cancellationToken);
    }

    private void EnsureListenersStarted(string endpoint)
    {
        lock (_listenerGate)
        {
            if (_listenEndpoint != null)
            {
                if (!string.Equals(_listenEndpoint, endpoint, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "An auto transport instance can listen on only one endpoint.");
                return;
            }

            _listenEndpoint = endpoint;
            foreach (var factory in _candidateFactories)
            {
                try
                {
                    var listener = new AutoListener(
                        factory, factory.Create(), _lifetimeCts.Token);
                    _listeners.Add(listener);
                }
                catch (Exception ex)
                {
                    _listenerErrors.Add(new IOException(
                        $"Transport {factory.TransportType} listener could not be created.", ex));
                }
            }

            _activeListeners = _listeners.Count;
            if (_activeListeners == 0)
            {
                _accepted.Writer.TryComplete(new AggregateException(
                    "No automatic transport listener could be created.", _listenerErrors));
                return;
            }

            foreach (var listener in _listeners)
                listener.RunTask = ListenerLoopAsync(listener, endpoint);
        }
    }

    private async Task ListenerLoopAsync(AutoListener listener, string endpoint)
    {
        try
        {
            while (!listener.Cancellation.IsCancellationRequested)
            {
                IConnection? connection = null;
                try
                {
                    connection = await listener.Transport.ListenAsync(
                        endpoint, listener.Cancellation.Token);
                    if (connection is IPeerPresenceConnection peerPresence)
                        await peerPresence.WaitForPeerAsync(listener.Cancellation.Token);

                    if (!TrySelect(listener))
                    {
                        await connection.DisposeAsync();
                        return;
                    }

                    var acceptedConnection = connection;
                    await _accepted.Writer.WriteAsync(
                        acceptedConnection, listener.Cancellation.Token);
                    connection = null;

                    if ((listener.Factory.Capabilities & TransportCapabilities.MultiClient) == 0)
                    {
                        while (acceptedConnection.IsConnected &&
                            !listener.Cancellation.IsCancellationRequested)
                            await Task.Delay(25, listener.Cancellation.Token);
                    }
                }
                finally
                {
                    if (connection != null)
                        await connection.DisposeAsync();
                }
            }
        }
        catch (OperationCanceledException) when (listener.Cancellation.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (listener.Cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MarkListenerFailed(listener, ex);
        }
        finally
        {
            if (_options.RequireMultiClient || !ReferenceEquals(GetSelectedListener(), listener))
                await DisposeTransportSafelyAsync(listener.Transport);
        }
    }

    private bool TrySelect(AutoListener listener)
    {
        List<AutoListener> rejected;
        lock (_listenerGate)
        {
            if (_options.RequireMultiClient)
            {
                _selectedListener ??= listener;
                return true;
            }

            if (_selectedListener != null)
                return ReferenceEquals(_selectedListener, listener);

            _selectedListener = listener;
            rejected = _listeners.Where(item => !ReferenceEquals(item, listener)).ToList();
            foreach (var item in rejected)
                item.Cancellation.Cancel();
        }

        foreach (var item in rejected)
            _ = item.RunTask.ContinueWith(
                _ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return true;
    }

    private AutoListener? GetSelectedListener()
    {
        lock (_listenerGate)
            return _selectedListener;
    }

    private void MarkListenerFailed(AutoListener listener, Exception error)
    {
        bool complete;
        lock (_listenerGate)
        {
            _listenerErrors.Add(new IOException(
                $"Transport {listener.Factory.TransportType} listener failed.", error));
            _activeListeners--;
            complete = _options.RequireMultiClient
                ? _activeListeners == 0
                : ReferenceEquals(_selectedListener, listener) ||
                    (_selectedListener == null && _activeListeners == 0);
        }
        if (complete)
            _accepted.Writer.TryComplete(new AggregateException(
                "All automatic transport listeners failed.", _listenerErrors));
    }

    private static async ValueTask DisposeTransportSafelyAsync(ITransport transport)
    {
        try
        {
            await transport.DisposeAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[TaskForker] Failed to dispose transport {transport.TransportType}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _lifetimeCts.Cancel();
        AutoListener[] listeners;
        lock (_listenerGate)
        {
            listeners = _listeners.ToArray();
            foreach (var listener in listeners)
                listener.Cancellation.Cancel();
        }

        _accepted.Writer.TryComplete();
        while (_accepted.Reader.TryRead(out var unclaimed))
            await unclaimed.DisposeAsync();
        if (listeners.Length > 0)
            await Task.WhenAll(listeners.Select(listener => listener.RunTask));
        foreach (var listener in listeners)
            await DisposeTransportSafelyAsync(listener.Transport);
        while (_clientTransports.TryTake(out var transport))
            await DisposeTransportSafelyAsync(transport);
        foreach (var listener in listeners)
            listener.Cancellation.Dispose();
        _lifetimeCts.Dispose();
    }

    private sealed class AutoListener
    {
        public AutoListener(
            ITransportFactory factory, ITransport transport, CancellationToken lifetimeToken)
        {
            Factory = factory;
            Transport = transport;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        }

        public ITransportFactory Factory { get; }
        public ITransport Transport { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task RunTask { get; set; } = Task.CompletedTask;
    }
}
