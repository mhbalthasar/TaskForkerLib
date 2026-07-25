// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public enum TransportType
{
    Auto = 0,
    NamedPipe = 1,
    UnixDomainSocket = 2,
    TcpLoopback = 3,
    SharedMemory = 4,
    ReliableUdp = 5,
    Udp = ReliableUdp,
}
