// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public interface IRemoteProxy : IAsyncDisposable, IDisposable
{
    RemoteHandleId HandleId { get; }
    Type InterfaceType { get; }
    bool IsDisposed { get; }
}
