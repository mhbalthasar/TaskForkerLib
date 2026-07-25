// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.IO.Pipelines;
using Microsoft.Win32.SafeHandles;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

public sealed class SharedMemoryOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(1);
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan AcknowledgementTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan PeerTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan LeaseDisposeTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    internal void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        if (HandshakeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout));
        if (AcknowledgementTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AcknowledgementTimeout));
        if (HeartbeatInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval));
        if (PeerTimeout <= HeartbeatInterval)
            throw new ArgumentOutOfRangeException(
                nameof(PeerTimeout), "Peer timeout must be greater than the heartbeat interval.");
        if (LeaseDisposeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(LeaseDisposeTimeout));
    }
}

/// <summary>
/// File-backed shared memory. A sequence/acknowledgement pair replaces named
/// kernel events, which keeps the transport available on Windows, Linux and macOS.
/// </summary>
public sealed class SharedMemoryTransportFactory : ITransportFactory
{
    public TransportType TransportType => TransportType.SharedMemory;
    public int Priority => 120;
    public bool IsSupportedOnCurrentPlatform => true;
    public TransportCapabilities Capabilities =>
        TransportCapabilities.Bidirectional | TransportCapabilities.Reliable |
        TransportCapabilities.Ordered | TransportCapabilities.LocalMachine |
        TransportCapabilities.InterProcessCommunication | TransportCapabilities.SharedMemory |
        TransportCapabilities.ZeroCopyLeases;
    public ITransport Create() => new SharedMemoryTransport();
}

public sealed class SharedMemoryTransport : ITransport
{
    internal const int RegionSize = 1024 * 1024;
    internal const int TotalSize = RegionSize * 2;
    private readonly SharedMemoryOptions _options;
    private readonly ConcurrentDictionary<string, SharedMemoryConnection> _connections = new();
    private int _disposed;

    public SharedMemoryTransport(SharedMemoryOptions? options = null)
    {
        _options = options ?? new SharedMemoryOptions();
        _options.Validate();
    }

    public string Name => "SharedMemory";
    public TransportType TransportType => TransportType.SharedMemory;
    public bool IsSupported => Volatile.Read(ref _disposed) == 0;

    public ValueTask<IConnection> ConnectAsync(string endpoint, CancellationToken ct = default) =>
        CreateAsync(endpoint, isServer: false, waitForPeer: true, ct);

    public ValueTask<IConnection> ListenAsync(string endpoint, CancellationToken ct = default) =>
        CreateAsync(endpoint, isServer: true, waitForPeer: false, ct);

    private async ValueTask<IConnection> CreateAsync(
        string endpoint, bool isServer, bool waitForPeer, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var id = EndpointName.StableId(endpoint);
        var path = Path.Combine(Path.GetTempPath(), $"taskforker-{id}.shm");
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        if (stream.Length < TotalSize)
            stream.SetLength(TotalSize);
        var map = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: TotalSize,
            access: MemoryMappedFileAccess.ReadWrite, inheritability: HandleInheritability.None,
            leaveOpen: false);

        if (isServer)
        {
            using var reset = map.CreateViewAccessor(
                0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            ResetRegion(reset, 0);
            ResetRegion(reset, RegionSize);
            reset.Flush();
        }

        var connectionId = $"{id}:{(isServer ? "server" : "client")}:{Guid.NewGuid():N}";
        var connection = isServer
            ? new SharedMemoryConnection(connectionId, map, 0, RegionSize, _options, RemoveConnection)
            : new SharedMemoryConnection(connectionId, map, RegionSize, 0, _options, RemoveConnection);
        if (!_connections.TryAdd(connectionId, connection))
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException("A duplicate shared-memory connection identifier was generated.");
        }

        try
        {
            if (waitForPeer)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_options.HandshakeTimeout);
                try
                {
                    await connection.WaitForPeerAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Shared-memory peer did not become ready within {_options.HandshakeTimeout}.");
                }
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void RemoveConnection(string connectionId) =>
        _connections.TryRemove(connectionId, out _);

    private static void ResetRegion(MemoryMappedViewAccessor accessor, long offset)
    {
        accessor.Write(offset + SharedMemoryConnection.SequenceOffset, 0);
        accessor.Write(offset + SharedMemoryConnection.AcknowledgedOffset, 0);
        accessor.Write(offset + SharedMemoryConnection.LengthOffset, 0);
        accessor.Write(offset + SharedMemoryConnection.StateOffset, 0);
        accessor.Write(offset + SharedMemoryConnection.HeartbeatOffset, 0L);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await Task.WhenAll(_connections.Values.Select(connection => connection.DisposeAsync().AsTask()));
        _connections.Clear();
    }
}

internal sealed class SharedMemoryConnection :
    IConnection, ISharedMemoryLeaseConnection, IPeerPresenceConnection
{
    internal const int SequenceOffset = 0;
    internal const int AcknowledgedOffset = 4;
    internal const int LengthOffset = 8;
    internal const int StateOffset = 12;
    internal const int HeartbeatOffset = 16;
    internal const int DataOffset = 32;
    private const int PipeMode = 1;
    private const int LeaseMode = 2;
    private const int PeerAlive = 1;
    private const int PeerClosed = 2;
    private const int MaxPayload = SharedMemoryTransport.RegionSize - DataOffset;

    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly MappedMemoryManager _inputMemory;
    private readonly MappedMemoryManager _outputMemory;
    private readonly long _inputOffset;
    private readonly long _outputOffset;
    private readonly Pipe _input;
    private readonly Pipe _output;
    private readonly SharedMemoryOptions _options;
    private readonly Action<string> _onClosed;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _directReadGate = new(1, 1);
    private readonly SemaphoreSlim _directWriteGate = new(1, 1);
    private readonly SemaphoreSlim _pipeFlushGate = new(1, 1);
    private readonly object _readerGate = new();
    private readonly TaskCompletionSource<bool> _peerReady = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _heartbeatTask;
    private readonly Task _peerObservationTask;
    private Task? _readerTask;
    private Task? _peerMonitorTask;
    private int _directLastReadSequence;
    private int _accessMode;
    private int _disconnected;
    private int _closedReported;
    private int _disposed;

    public string ConnectionId { get; }
    public bool IsConnected =>
        Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _disconnected) == 0;
    public int MaximumLeaseLength => MaxPayload;
    public int MaximumFrameLength => MaxPayload;
    public bool IsPeerPresent => _peerReady.Task.IsCompletedSuccessfully && IsConnected;
    public event EventHandler<string>? Disconnected;

    public PipeReader Input
    {
        get
        {
            EnablePipeMode();
            return _input.Reader;
        }
    }

    public PipeWriter Output
    {
        get
        {
            EnablePipeMode();
            return _output.Writer;
        }
    }

    public SharedMemoryConnection(
        string id,
        MemoryMappedFile map,
        long inputOffset,
        long outputOffset,
        SharedMemoryOptions options,
        Action<string> onClosed)
    {
        ConnectionId = id;
        _map = map;
        _view = map.CreateViewAccessor(0, SharedMemoryTransport.TotalSize, MemoryMappedFileAccess.ReadWrite);
        _inputOffset = inputOffset;
        _outputOffset = outputOffset;
        _options = options;
        _onClosed = onClosed;
        _inputMemory = new MappedMemoryManager(_view, inputOffset + DataOffset, MaxPayload);
        _outputMemory = new MappedMemoryManager(_view, outputOffset + DataOffset, MaxPayload);
        var pipeOptions = new PipeOptions(
            pauseWriterThreshold: MaxPayload * 2L,
            resumeWriterThreshold: MaxPayload);
        _input = new Pipe(pipeOptions);
        _output = new Pipe(pipeOptions);
        _view.Write(_outputOffset + SequenceOffset, 0);
        _view.Write(_outputOffset + AcknowledgedOffset, 0);
        _view.Write(_outputOffset + LengthOffset, 0);
        _view.Write(_outputOffset + StateOffset, PeerAlive);
        WriteHeartbeat();
        _view.Flush();
        _heartbeatTask = HeartbeatLoopAsync(_cts.Token);
        _peerObservationTask = ObservePeerAsync(_cts.Token);
    }

    public async ValueTask WaitForPeerAsync(CancellationToken cancellationToken = default) =>
        await _peerReady.Task.WaitAsync(cancellationToken);

    private async Task ObservePeerAsync(CancellationToken cancellationToken)
    {
        long observedHeartbeat = 0;
        try
        {
            while (true)
            {
                var state = _view.ReadInt32(_inputOffset + StateOffset);
                var heartbeat = _view.ReadInt64(_inputOffset + HeartbeatOffset);
                if (state == PeerAlive && IsFreshHeartbeat(heartbeat))
                {
                    if (observedHeartbeat != 0 && heartbeat != observedHeartbeat)
                    {
                        _peerReady.TrySetResult(true);
                        StartPeerMonitor();
                        return;
                    }
                    observedHeartbeat = heartbeat;
                }
                await Task.Delay(_options.PollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _peerReady.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            _peerReady.TrySetException(ex);
            SignalDisconnected($"Shared-memory peer observation failed: {ex.Message}");
        }
    }

    private void StartPeerMonitor()
    {
        if (_peerMonitorTask == null)
            _peerMonitorTask = PeerMonitorLoopAsync(_cts.Token);
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                WriteHeartbeat();
                await Task.Delay(_options.HeartbeatInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SignalDisconnected($"Shared-memory heartbeat failed: {ex.Message}");
        }
    }

    private async Task PeerMonitorLoopAsync(CancellationToken cancellationToken)
    {
        var lastHeartbeat = _view.ReadInt64(_inputOffset + HeartbeatOffset);
        var lastProgress = DateTime.UtcNow;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var state = _view.ReadInt32(_inputOffset + StateOffset);
                if (state == PeerClosed)
                {
                    SignalDisconnected("The shared-memory peer closed the connection.");
                    return;
                }

                var heartbeat = _view.ReadInt64(_inputOffset + HeartbeatOffset);
                if (heartbeat != lastHeartbeat)
                {
                    lastHeartbeat = heartbeat;
                    lastProgress = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastProgress > _options.PeerTimeout)
                {
                    SignalDisconnected(
                        $"The shared-memory peer did not update its heartbeat within {_options.PeerTimeout}.");
                    return;
                }

                await Task.Delay(_options.HeartbeatInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SignalDisconnected($"Shared-memory peer monitoring failed: {ex.Message}");
        }
    }

    private void WriteHeartbeat()
    {
        _view.Write(_outputOffset + StateOffset, PeerAlive);
        _view.Write(_outputOffset + HeartbeatOffset, DateTime.UtcNow.Ticks);
    }

    private bool IsFreshHeartbeat(long utcTicks)
    {
        if (utcTicks <= 0 || utcTicks > DateTime.MaxValue.Ticks)
            return false;
        var age = DateTime.UtcNow - new DateTime(utcTicks, DateTimeKind.Utc);
        return age >= TimeSpan.Zero && age <= _options.PeerTimeout;
    }

    private void EnablePipeMode()
    {
        EnsureMode(PipeMode);
        lock (_readerGate)
            _readerTask ??= ReadLoopAsync(_cts.Token);
    }

    private void EnsureMode(int requestedMode)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _disconnected) != 0)
            throw new IOException("The shared-memory peer is disconnected.");
        var current = Interlocked.CompareExchange(ref _accessMode, requestedMode, 0);
        if (current != 0 && current != requestedMode)
            throw new InvalidOperationException(
                "Shared-memory Pipe mode and zero-copy lease mode cannot be mixed on one connection.");
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var lastSequence = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sequence = _view.ReadInt32(_inputOffset + SequenceOffset);
                if (sequence != lastSequence)
                {
                    var length = ReadValidLength(_inputOffset);
                    var data = new byte[length];
                    _view.ReadArray(_inputOffset + DataOffset, data, 0, length);
                    _view.Write(_inputOffset + AcknowledgedOffset, sequence);
                    _view.Flush();
                    lastSequence = sequence;
                    await _input.Writer.WriteAsync(data, ct);
                }
                else
                {
                    await Task.Delay(_options.PollInterval, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SignalDisconnected($"Shared-memory receive failed: {ex.Message}");
        }
        finally
        {
            await _input.Writer.CompleteAsync();
        }
    }

    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        EnablePipeMode();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        await _pipeFlushGate.WaitAsync(linked.Token);
        try
        {
            var read = await _output.Reader.ReadAsync(linked.Token);
            var buffer = read.Buffer;
            if (buffer.Length == 0)
            {
                _output.Reader.AdvanceTo(buffer.Start, buffer.End);
                return;
            }
            if (buffer.Length > MaxPayload)
                throw new InvalidOperationException($"Shared-memory message exceeds {MaxPayload} bytes.");

            var sequence = _view.ReadInt32(_outputOffset + SequenceOffset);
            await WaitForAcknowledgementAsync(sequence, ct);

            var data = buffer.ToArray();
            _view.Write(_outputOffset + LengthOffset, data.Length);
            _view.WriteArray(_outputOffset + DataOffset, data, 0, data.Length);
            _view.Flush();
            _view.Write(_outputOffset + SequenceOffset, NextSequence(sequence));
            _view.Flush();
            _output.Reader.AdvanceTo(buffer.End);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _cts.IsCancellationRequested)
        {
            throw new IOException("The shared-memory peer disconnected while a frame was being flushed.");
        }
        finally
        {
            _pipeFlushGate.Release();
        }
    }

    public async ValueTask<SharedMemoryWriteLease> AcquireWriteLeaseAsync(
        int length, CancellationToken cancellationToken = default)
    {
        EnsureMode(LeaseMode);
        if (length <= 0 || length > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(length),
                $"A shared-memory lease must contain between 1 and {MaxPayload} bytes.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _cts.Token);
        await _directWriteGate.WaitAsync(linked.Token);
        try
        {
            var sequence = _view.ReadInt32(_outputOffset + SequenceOffset);
            await WaitForAcknowledgementAsync(sequence, cancellationToken);
            return new SharedMemoryWriteLease(
                _outputMemory.Memory.Slice(0, length),
                () => CommitDirectWriteAsync(sequence, length),
                SafeReleaseDirectWriteGate);
        }
        catch
        {
            SafeReleaseDirectWriteGate();
            throw;
        }
    }

    private ValueTask CommitDirectWriteAsync(int previousSequence, int length)
    {
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _disconnected) != 0)
                throw new IOException("The shared-memory peer disconnected before the frame was committed.");
            _view.Write(_outputOffset + LengthOffset, length);
            _view.Flush();
            _view.Write(_outputOffset + SequenceOffset, NextSequence(previousSequence));
            _view.Flush();
            return ValueTask.CompletedTask;
        }
        finally
        {
            SafeReleaseDirectWriteGate();
        }
    }

    public async ValueTask<SharedMemoryReadLease> AcquireReadLeaseAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureMode(LeaseMode);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _cts.Token);
        await _directReadGate.WaitAsync(linked.Token);
        try
        {
            int sequence;
            while ((sequence = _view.ReadInt32(_inputOffset + SequenceOffset)) ==
                _directLastReadSequence)
                await Task.Delay(_options.PollInterval, linked.Token);

            var length = ReadValidLength(_inputOffset);
            return new SharedMemoryReadLease(
                _inputMemory.Memory.Slice(0, length),
                sequence,
                () => ReleaseDirectReadAsync(sequence));
        }
        catch
        {
            SafeReleaseDirectReadGate();
            throw;
        }
    }

    async ValueTask<IFrameWriteLease> IFrameLeaseConnection.AcquireFrameWriteLeaseAsync(
        int length, CancellationToken cancellationToken) =>
        await AcquireWriteLeaseAsync(length, cancellationToken);

    async ValueTask<IFrameReadLease> IFrameLeaseConnection.AcquireFrameReadLeaseAsync(
        CancellationToken cancellationToken) =>
        await AcquireReadLeaseAsync(cancellationToken);

    private ValueTask ReleaseDirectReadAsync(int sequence)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return ValueTask.CompletedTask;
            _view.Write(_inputOffset + AcknowledgedOffset, sequence);
            _view.Flush();
            _directLastReadSequence = sequence;
            return ValueTask.CompletedTask;
        }
        finally
        {
            SafeReleaseDirectReadGate();
        }
    }

    private int ReadValidLength(long regionOffset)
    {
        var length = _view.ReadInt32(regionOffset + LengthOffset);
        if (length <= 0 || length > MaxPayload)
            throw new InvalidDataException($"Invalid shared-memory frame length: {length}.");
        return length;
    }

    private async ValueTask WaitForAcknowledgementAsync(
        int expected, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _cts.Token);
        timeout.CancelAfter(_options.AcknowledgementTimeout);
        try
        {
            while (_view.ReadInt32(_outputOffset + AcknowledgedOffset) != expected)
                await Task.Delay(_options.PollInterval, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            throw new IOException(
                "The shared-memory peer disconnected before acknowledging the previous frame.");
        }
        catch (OperationCanceledException)
        {
            var error = new TimeoutException(
                $"The shared-memory peer did not acknowledge the previous frame within " +
                $"{_options.AcknowledgementTimeout}.");
            SignalDisconnected(error.Message);
            throw error;
        }
    }

    private void SignalDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0)
            return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _output.Writer.Complete(new IOException(reason)); }
        catch (InvalidOperationException) { }
        ReportClosed();
        var handlers = Disconnected;
        if (handlers == null)
            return;
        foreach (EventHandler<string> handler in handlers.GetInvocationList())
        {
            _ = Task.Run(() =>
            {
                try { handler(this, reason); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        $"[TaskForker] Shared-memory disconnect handler failed: {ex.Message}");
                }
            });
        }
    }

    private void ReportClosed()
    {
        if (Interlocked.Exchange(ref _closedReported, 1) == 0)
            _onClosed(ConnectionId);
    }

    private void SafeReleaseDirectReadGate()
    {
        try { _directReadGate.Release(); }
        catch (ObjectDisposedException) { }
    }

    private void SafeReleaseDirectWriteGate()
    {
        try { _directWriteGate.Release(); }
        catch (ObjectDisposedException) { }
    }

    private static int NextSequence(int sequence) => sequence == int.MaxValue ? 1 : sequence + 1;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _view.Write(_outputOffset + StateOffset, PeerClosed);
            _view.Write(_outputOffset + HeartbeatOffset, DateTime.UtcNow.Ticks);
            _view.Flush();
        }
        catch (ObjectDisposedException) { }
        SignalDisconnected("Shared-memory connection disposed.");
        var backgroundTasks = new[]
            { _readerTask, _peerMonitorTask, _heartbeatTask, _peerObservationTask }
            .Where(task => task != null)
            .Cast<Task>()
            .ToArray();
        if (backgroundTasks.Length > 0)
        {
            try { await Task.WhenAll(backgroundTasks); }
            catch (OperationCanceledException) { }
        }

        var readAcquired = await _directReadGate.WaitAsync(_options.LeaseDisposeTimeout);
        var writeAcquired = await _directWriteGate.WaitAsync(_options.LeaseDisposeTimeout);
        var flushAcquired = await _pipeFlushGate.WaitAsync(_options.LeaseDisposeTimeout);
        try
        {
            await _output.Writer.CompleteAsync();
            await _output.Reader.CompleteAsync();
            await _input.Writer.CompleteAsync();
            await _input.Reader.CompleteAsync();
            ((IDisposable)_inputMemory).Dispose();
            ((IDisposable)_outputMemory).Dispose();
            _view.Dispose();
            _map.Dispose();
            ReportClosed();
        }
        finally
        {
            if (flushAcquired)
                _pipeFlushGate.Release();
            if (writeAcquired)
                _directWriteGate.Release();
            if (readAcquired)
                _directReadGate.Release();
            _pipeFlushGate.Dispose();
            _directWriteGate.Dispose();
            _directReadGate.Dispose();
            _cts.Dispose();
        }
    }
}

internal unsafe sealed class MappedMemoryManager : MemoryManager<byte>
{
    private readonly SafeMemoryMappedViewHandle _handle;
    private byte* _pointer;
    private readonly int _length;

    public MappedMemoryManager(MemoryMappedViewAccessor accessor, long offset, int length)
    {
        _handle = accessor.SafeMemoryMappedViewHandle;
        byte* basePointer = null;
        _handle.AcquirePointer(ref basePointer);
        _pointer = basePointer + accessor.PointerOffset + offset;
        _length = length;
    }

    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(_pointer == null, this);
        return new Span<byte>(_pointer, _length);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_pointer == null, this);
        if ((uint)elementIndex > (uint)_length)
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        return new MemoryHandle(_pointer + elementIndex, default, this);
    }

    public override void Unpin() { }

    protected override void Dispose(bool disposing)
    {
        if (_pointer == null)
            return;
        _pointer = null;
        _handle.ReleasePointer();
    }
}
