// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Transport;

/// <summary>
/// Explicit zero-copy access to a shared-memory connection. Lease mode and the
/// regular PipeReader/PipeWriter compatibility mode are mutually exclusive.
/// </summary>
public interface ISharedMemoryLeaseConnection : IFrameLeaseConnection
{
    int MaximumLeaseLength { get; }
    ValueTask<SharedMemoryWriteLease> AcquireWriteLeaseAsync(
        int length, CancellationToken cancellationToken = default);
    ValueTask<SharedMemoryReadLease> AcquireReadLeaseAsync(
        CancellationToken cancellationToken = default);
}

public sealed class SharedMemoryWriteLease : IFrameWriteLease
{
    private readonly Func<ValueTask> _commit;
    private readonly Action _cancel;
    private int _completed;

    internal SharedMemoryWriteLease(Memory<byte> memory, Func<ValueTask> commit, Action cancel)
    {
        Memory = memory;
        _commit = commit;
        _cancel = cancel;
    }

    /// <summary>The mapped memory is valid until this lease is committed or disposed.</summary>
    public Memory<byte> Memory { get; }

    public ValueTask CommitAsync()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            throw new InvalidOperationException("The shared-memory write lease is already completed.");
        return _commit();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _cancel();
        return ValueTask.CompletedTask;
    }
}

public sealed class SharedMemoryReadLease : IFrameReadLease
{
    private readonly Func<ValueTask> _release;
    private int _completed;

    internal SharedMemoryReadLease(
        ReadOnlyMemory<byte> memory, int sequence, Func<ValueTask> release)
    {
        Memory = memory;
        Sequence = sequence;
        _release = release;
    }

    /// <summary>The mapped memory is stable until this lease is disposed.</summary>
    public ReadOnlyMemory<byte> Memory { get; }
    public int Sequence { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return ValueTask.CompletedTask;
        return _release();
    }
}
