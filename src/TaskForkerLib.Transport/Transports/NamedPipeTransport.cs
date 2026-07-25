// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.IO.Pipelines;
using System.IO.Pipes;
using TaskForkerLib.Abstractions;
using PipeOptionsEnum = System.IO.Pipes.PipeOptions;

namespace TaskForkerLib.Transport;

public class NamedPipeTransportFactory : ITransportFactory
{
    public TransportType TransportType => TransportType.NamedPipe;
    public int Priority => 100;
    public bool IsSupportedOnCurrentPlatform => PlatformSupport.IsWindows;
    public TransportCapabilities Capabilities =>
        TransportCapabilities.Bidirectional | TransportCapabilities.Reliable |
        TransportCapabilities.Ordered | TransportCapabilities.LocalMachine |
        TransportCapabilities.MultiClient | TransportCapabilities.InterProcessCommunication;

    public ITransport Create() => new NamedPipeTransport();
}

public class NamedPipeTransport : ITransport
{
    public string Name => "NamedPipe";
    public TransportType TransportType => TransportType.NamedPipe;
    public bool IsSupported => PlatformSupport.IsWindows;

    public async ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default)
    {
        var pipeName = ParsePipeName(endpoint);
        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptionsEnum.Asynchronous);
        await stream.ConnectAsync(ct);
        return new PipeConnection(
            $"{pipeName}:client:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            stream);
    }

    public async ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default)
    {
        var pipeName = ParsePipeName(endpoint);
        var stream = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptionsEnum.Asynchronous);
        await stream.WaitForConnectionAsync(ct);
        return new PipeConnection(
            $"{pipeName}:server:{Guid.NewGuid():N}",
            PipeReader.Create(stream),
            PipeWriter.Create(stream),
            stream);
    }

    private static string ParsePipeName(string endpoint)
    {
        var uri = new Uri(endpoint);
        return uri.Host + uri.AbsolutePath.Replace("/", ".");
    }

    public async ValueTask DisposeAsync()
    {
        await Task.CompletedTask;
    }
}
