// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using MemoryPack;
using System.Security.Cryptography;

namespace TaskForkerLib.Abstractions;

[MemoryPackable]
public readonly partial struct RemoteHandleId : IEquatable<RemoteHandleId>
{
    public ulong Value { get; }

    public RemoteHandleId(ulong value) => Value = value;

    public static RemoteHandleId None => new(0);
    public static RemoteHandleId Registry => new(1);
    public bool IsNone => Value == 0;
    public bool IsRegistry => Value == 1;

    public bool Equals(RemoteHandleId other) => Value == other.Value;
    public override bool Equals(object? obj) => obj is RemoteHandleId other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode();
    public override string ToString() => $"Handle(0x{Value:X16})";
    public static bool operator ==(RemoteHandleId left, RemoteHandleId right) => left.Equals(right);
    public static bool operator !=(RemoteHandleId left, RemoteHandleId right) => !left.Equals(right);

    private static readonly ulong ProcessPrefix = (ulong)(uint)RandomNumberGenerator.GetInt32(1, int.MaxValue) << 32;
    private static long _nextId = 1;

    public static RemoteHandleId New()
    {
        var value = (ulong)Interlocked.Increment(ref _nextId);
        return new RemoteHandleId(ProcessPrefix | (value & uint.MaxValue));
    }
}
