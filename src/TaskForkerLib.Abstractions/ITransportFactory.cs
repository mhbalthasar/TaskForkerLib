// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public interface ITransportFactory
{
    TransportType TransportType { get; }
    int Priority { get; }
    bool IsSupportedOnCurrentPlatform { get; }
    TransportCapabilities Capabilities => TransportCapabilities.None;
    ITransport Create();
}
