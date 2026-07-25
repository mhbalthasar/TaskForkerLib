// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public class TransportFactory
{
    private readonly List<ITransportFactory> _factories = new();

    public TransportFactory Register(ITransportFactory factory)
    {
        _factories.Add(factory);
        return this;
    }

    /// <summary>
    /// Selects a transport suitable for the default server/client builders,
    /// including repeated accepts from multiple clients.
    /// </summary>
    public ITransport CreateBest() => CreateBestForMultiClient();

    public ITransport CreateBestForMultiClient() => CreateAuto(new TransportSelectionOptions
    {
        RequireMultiClient = true,
    });

    public ITransport CreateAuto(TransportSelectionOptions? options = null)
    {
        options ??= new TransportSelectionOptions();
        var candidates = GetCandidates(options);
        if (candidates.Count == 0)
            throw new PlatformNotSupportedException(
                $"No supported automatic transport candidate was found on " +
                $"{PlatformSupport.GetOSDescription()}.");
        return new AutoNegotiatingTransport(candidates, options);
    }

    /// <summary>
    /// Selects the lowest-overhead transport when a single client per endpoint
    /// is acceptable. This profile prefers shared memory.
    /// </summary>
    public ITransport CreateBestForSingleClient() => CreateBest(
        TransportCapabilities.Bidirectional |
        TransportCapabilities.Reliable |
        TransportCapabilities.Ordered);

    public ITransport CreateBestZeroCopy() => CreateBest(
        TransportCapabilities.Bidirectional |
        TransportCapabilities.Reliable |
        TransportCapabilities.Ordered |
        TransportCapabilities.ZeroCopyLeases);

    public ITransport CreateBest(TransportCapabilities requiredCapabilities)
    {
        var best = GetCandidates(new TransportSelectionOptions
        {
            RequiredCapabilities = requiredCapabilities,
        }).FirstOrDefault();

        if (best == null)
            throw new PlatformNotSupportedException(
                $"No supported transport with capabilities '{requiredCapabilities}' found for platform: " +
                PlatformSupport.GetOSDescription());

        return best.Create();
    }

    /// <summary>
    /// Returns supported candidates in negotiation order without creating them.
    /// The caller can publish this list to a peer or use it for diagnostics.
    /// </summary>
    public IReadOnlyList<ITransportFactory> GetCandidates(TransportSelectionOptions? options = null)
    {
        options ??= new TransportSelectionOptions();
        var required = options.RequiredCapabilities;
        if (options.RequireMultiClient)
            required |= TransportCapabilities.MultiClient;
        var allowed = options.AllowedTransports;

        return _factories
            .Where(factory => factory.IsSupportedOnCurrentPlatform &&
                (factory.Capabilities & required) == required &&
                (allowed == null || allowed.Contains(factory.TransportType)))
            .OrderByDescending(factory => factory.Priority)
            .ThenBy(factory => PreferenceOrder(factory.TransportType))
            .ToArray();
    }

    /// <summary>
    /// Tries each negotiated client transport in order. Failed transport
    /// instances are disposed before the next candidate is attempted.
    /// </summary>
    public async ValueTask<TransportConnection> ConnectBestAsync(
        string endpoint,
        TransportSelectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var candidates = GetCandidates(options);
        if (candidates.Count == 0)
            throw new PlatformNotSupportedException(
                $"No supported transport candidate was found on {PlatformSupport.GetOSDescription()}.");

        var failures = new List<Exception>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var transport = candidate.Create();
            try
            {
                var attemptTimeout = options?.ConnectionAttemptTimeout ??
                    new TransportSelectionOptions().ConnectionAttemptTimeout;
                if (attemptTimeout <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(
                        nameof(options), "Connection attempt timeout must be positive.");
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(attemptTimeout);
                var connection = await transport.ConnectAsync(endpoint, attempt.Token);
                return new TransportConnection(transport, connection);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await DisposeFailedTransportAsync(transport);
                throw;
            }
            catch (Exception ex)
            {
                failures.Add(new IOException(
                    $"Transport {candidate.TransportType} could not connect to '{endpoint}'.", ex));
                await DisposeFailedTransportAsync(transport);
            }
        }

        throw new AggregateException(
            $"No negotiated transport could connect to '{endpoint}'.", failures);
    }

    private static async ValueTask DisposeFailedTransportAsync(ITransport transport)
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

    private static int PreferenceOrder(TransportType type) => type switch
    {
        TransportType.SharedMemory => 0,
        TransportType.NamedPipe => 1,
        TransportType.UnixDomainSocket => 1,
        TransportType.ReliableUdp => 2,
        TransportType.TcpLoopback => 3,
        _ => 4,
    };

    public ITransport Create(TransportType type)
    {
        if (type == TransportType.Auto)
            return CreateBest();
        var factory = _factories.FirstOrDefault(f => f.TransportType == type);
        if (factory == null)
            throw new ArgumentException($"No factory registered for transport type: {type}");
        if (!factory.IsSupportedOnCurrentPlatform)
            throw new PlatformNotSupportedException($"Transport {type} is not supported on {PlatformSupport.GetOSDescription()}.");
        return factory.Create();
    }

    public ITransport Create(string transportName)
    {
        if (Enum.TryParse<TransportType>(transportName, ignoreCase: true, out var type))
            return Create(type);

        var factory = _factories.FirstOrDefault(
            f => f.TransportType.ToString().Equals(transportName, StringComparison.OrdinalIgnoreCase));
        if (factory == null)
            throw new ArgumentException($"No factory registered for transport name: {transportName}");
        if (!factory.IsSupportedOnCurrentPlatform)
            throw new PlatformNotSupportedException(
                $"Transport {factory.TransportType} is not supported on {PlatformSupport.GetOSDescription()}.");
        return factory.Create();
    }

    public IReadOnlyList<ITransportFactory> Factories => _factories.AsReadOnly();

    public static TransportFactory CreateDefault()
    {
        var factory = new TransportFactory();
        factory.Register(new NamedPipeTransportFactory());
        factory.Register(new UnixDomainSocketTransportFactory());
        factory.Register(new SharedMemoryTransportFactory());
        factory.Register(new ReliableUdpTransportFactory());
        factory.Register(new TcpLoopbackTransportFactory());
        return factory;
    }
}
