// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

[Flags]
public enum TransportCapabilities
{
    None = 0,
    Bidirectional = 1 << 0,
    Reliable = 1 << 1,
    Ordered = 1 << 2,
    LocalMachine = 1 << 3,
    MultiClient = 1 << 4,
    InterProcessCommunication = 1 << 5,
    SharedMemory = 1 << 6,
    ZeroCopyLeases = 1 << 7,
    Datagram = 1 << 8,
    Network = 1 << 9,
}
