// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using MemoryPack;

namespace TaskForkerLib.Abstractions;

[MemoryPackable]
public readonly partial struct MessageHeader
{
    public MessageType Type { get; }
    public uint MessageId { get; }
    public uint PayloadLength { get; }

    public MessageHeader(MessageType type, uint messageId, uint payloadLength)
    {
        Type = type;
        MessageId = messageId;
        PayloadLength = payloadLength;
    }
}
