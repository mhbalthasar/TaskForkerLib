// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public interface IMessageSerializer
{
    byte[] Serialize<T>(T value);
    T Deserialize<T>(ReadOnlySpan<byte> data);
    object? Deserialize(ReadOnlySpan<byte> data, Type targetType);
    bool IsSimpleType(Type type);
    bool TrySerializeDirect<T>(T value, out byte[] data);
}
