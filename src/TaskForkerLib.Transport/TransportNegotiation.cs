// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public sealed class TransportSelectionOptions
{
    public TransportCapabilities RequiredCapabilities { get; init; } =
        TransportCapabilities.Bidirectional |
        TransportCapabilities.Reliable |
        TransportCapabilities.Ordered;

    public bool RequireMultiClient { get; init; }

    public IReadOnlyCollection<TransportType>? AllowedTransports { get; init; }

    public TimeSpan ConnectionAttemptTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// Owns both sides of an automatically selected client connection.
/// </summary>
public sealed class TransportConnection : IAsyncDisposable
{
    internal TransportConnection(ITransport transport, IConnection connection)
    {
        Transport = transport;
        Connection = connection;
    }

    public ITransport Transport { get; }
    public IConnection Connection { get; }
    public TransportType TransportType => Transport.TransportType;

    public async ValueTask DisposeAsync()
    {
        Exception? connectionError = null;
        try
        {
            await Connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            connectionError = ex;
        }

        try
        {
            await Transport.DisposeAsync();
        }
        catch (Exception transportError) when (connectionError != null)
        {
            throw new AggregateException(
                "Both the connection and its transport failed during disposal.",
                connectionError, transportError);
        }

        if (connectionError != null)
            throw connectionError;
    }
}
