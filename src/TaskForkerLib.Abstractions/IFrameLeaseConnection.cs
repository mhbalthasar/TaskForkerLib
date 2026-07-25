// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

/// <summary>
/// Optional connection capability for reading and writing complete protocol
/// frames without copying them through a compatibility pipe.
/// </summary>
public interface IFrameLeaseConnection
{
    int MaximumFrameLength { get; }

    ValueTask<IFrameWriteLease> AcquireFrameWriteLeaseAsync(
        int length, CancellationToken cancellationToken = default);

    ValueTask<IFrameReadLease> AcquireFrameReadLeaseAsync(
        CancellationToken cancellationToken = default);
}

public interface IFrameWriteLease : IAsyncDisposable
{
    /// <summary>The writable frame memory, valid until commit or disposal.</summary>
    Memory<byte> Memory { get; }

    ValueTask CommitAsync();
}

public interface IFrameReadLease : IAsyncDisposable
{
    /// <summary>The complete frame memory, valid until disposal.</summary>
    ReadOnlyMemory<byte> Memory { get; }

    int Sequence { get; }
}
