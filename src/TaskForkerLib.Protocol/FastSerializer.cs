// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using MemoryPack;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Protocol;

public class FastSerializer : IMessageSerializer
{
    private readonly TypeClassifier _classifier;

    public FastSerializer(TypeClassifier? classifier = null)
    {
        _classifier = classifier ?? TypeClassifier.Default;
    }

    public byte[] Serialize<T>(T value)
    {
        return MemoryPackSerializer.Serialize(value);
    }

    public T Deserialize<T>(ReadOnlySpan<byte> data)
    {
        return MemoryPackSerializer.Deserialize<T>(data)!;
    }

    public object? Deserialize(ReadOnlySpan<byte> data, Type targetType)
    {
        return MemoryPackSerializer.Deserialize(targetType, data);
    }

    public bool IsSimpleType(Type type)
    {
        return _classifier.IsSnapshotType(type);
    }

    public bool TrySerializeDirect<T>(T value, out byte[] data)
    {
        if (_classifier.IsSnapshotType(typeof(T)))
        {
            try
            {
                data = SerializeSnapshot(value!);
                return true;
            }
            catch (InvalidOperationException)
            {
                data = Array.Empty<byte>();
                return false;
            }
        }
        data = Array.Empty<byte>();
        return false;
    }

    public byte[] SerializePayload(MessageType messageType, object? payload)
    {
        if (payload == null)
            return Array.Empty<byte>();

        var type = payload.GetType();
        var method = typeof(MemoryPackSerializer)
            .GetMethod(nameof(MemoryPackSerializer.Serialize), 1, new[] { type.MakeByRefType() })!
            .MakeGenericMethod(type);

        return (byte[])method.Invoke(null, new[] { payload })!;
    }

    public static byte[] SerializeObject(object? value)
    {
        if (value == null) return Array.Empty<byte>();
        var type = value.GetType();
        return MemoryPackSerializer.Serialize(type, value);
    }

    public static object? DeserializeObject(ReadOnlySpan<byte> data, Type type)
    {
        if (data.IsEmpty) return null;
        return MemoryPackSerializer.Deserialize(type, data);
    }

    /// <summary>
    /// Serializes an explicitly contracted immutable snapshot and verifies that the configured
    /// MemoryPack runtime can actually encode its runtime type.
    /// </summary>
    public byte[] SerializeSnapshot(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var type = value.GetType();
        if (!_classifier.IsSnapshotType(type))
            throw new InvalidOperationException(
                $"Type '{type.FullName}' has no remote snapshot contract. " +
                "Use [RemoteByValue]/AddSnapshotType only for immutable serializer-supported values, " +
                "or transfer the object by remote handle.");
        try
        {
            return MemoryPackSerializer.Serialize(type, value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new InvalidOperationException(
                $"Type '{type.FullName}' declares a remote snapshot contract but the configured " +
                "serializer cannot encode it.", ex);
        }
    }
}
