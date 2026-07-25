// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Protocol;

public class MessageFramer
{
    public const int HeaderSize = sizeof(int) + sizeof(byte) + sizeof(uint) + sizeof(uint);
    public const int MaxFrameSize = 64 * 1024 * 1024;

    public static byte[] Encode(MessageType type, uint messageId, ReadOnlySpan<byte> payload)
    {
        int totalSize = HeaderSize + payload.Length;
        if (totalSize > MaxFrameSize)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame exceeds {MaxFrameSize} bytes.");
        var buffer = new byte[totalSize];
        WriteFrame(buffer, type, messageId, payload);
        return buffer;
    }

    public static int WriteFrame(
        Span<byte> destination, MessageType type, uint messageId, ReadOnlySpan<byte> payload)
    {
        var totalSize = HeaderSize + payload.Length;
        if (totalSize > MaxFrameSize)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame exceeds {MaxFrameSize} bytes.");
        if (destination.Length < totalSize)
            throw new ArgumentException($"Destination must contain at least {totalSize} bytes.", nameof(destination));
        int offset = 0;

        BinaryPrimitives.WriteInt32LittleEndian(destination[offset..], totalSize);
        offset += sizeof(int);
        destination[offset] = (byte)type;
        offset += sizeof(byte);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[offset..], messageId);
        offset += sizeof(uint);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[offset..], (uint)payload.Length);
        offset += sizeof(uint);
        if (payload.Length > 0)
            payload.CopyTo(destination[offset..]);
        return totalSize;
    }

    public static byte[] Encode(MessageType type, uint messageId, byte[] payload)
    {
        return Encode(type, messageId, payload.AsSpan());
    }

    public static bool TryParseFrame(ReadOnlySequence<byte> buffer, out MessageType type, out uint messageId, out ReadOnlySequence<byte> payload)
    {
        type = default;
        messageId = 0;
        payload = default;

        if (buffer.Length < HeaderSize)
            return false;

        var reader = new SequenceReader<byte>(buffer);

        if (!reader.TryReadLittleEndian(out int totalSize))
            return false;

        if (totalSize < HeaderSize || totalSize > MaxFrameSize || buffer.Length < totalSize)
            return false;

        if (!reader.TryRead(out byte typeByte))
            return false;
        type = (MessageType)typeByte;

        if (!reader.TryReadLittleEndian(out int msgIdInt))
            return false;
        messageId = (uint)msgIdInt;

        if (!reader.TryReadLittleEndian(out int payloadLengthInt))
            return false;
        var payloadLength = payloadLengthInt;

        if (payloadLength < 0 || payloadLength != totalSize - HeaderSize)
            return false;

        if (!reader.TryReadExact(payloadLength, out payload))
            return false;

        return true;
    }

    public static int FrameSize(ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length < sizeof(int))
            return -1;

        var reader = new SequenceReader<byte>(buffer);
        if (reader.TryReadLittleEndian(out int totalSize))
            return totalSize;

        return -1;
    }

    public static async IAsyncEnumerable<(MessageType Type, uint MessageId, byte[] Payload)> ReadMessagesAsync(
        PipeReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;

            while (TryParseFrame(buffer, out var type, out var msgId, out var payload))
            {
                var payloadBytes = payload.ToArray();
                buffer = buffer.Slice(payload.End);
                yield return (type, msgId, payloadBytes);
            }

            reader.AdvanceTo(buffer.Start, buffer.End);

            if (result.IsCompleted)
                break;
        }
    }
}
