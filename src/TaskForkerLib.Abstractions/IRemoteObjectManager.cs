// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public interface IRemoteObjectManager
{
    RemoteHandleId Register(object instance);
    RemoteHandleId Register(string name, object instance);
    bool TryGetHandle(object instance, out RemoteHandleId handle);
    object? Resolve(RemoteHandleId handle);
    T Resolve<T>(RemoteHandleId handle) where T : class;
    bool Unregister(RemoteHandleId handle);
    bool Unregister(object instance);
    RemoteHandleId RegisterService<T>(string name, T instance) where T : class;
    T? GetService<T>(string name) where T : class;
    bool TryGetServiceHandle(string name, out RemoteHandleId handle);
}
