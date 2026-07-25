// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

public enum MessageType : byte
{
    Ping = 0,
    Pong = 1,
    Disconnect = 2,
    Error = 3,
    DisconnectAck = 4,

    ObjectCreate = 10,
    ObjectDestroy = 11,
    ObjectRetain = 15,
    MethodInvoke = 12,
    MethodResult = 13,
    MethodError = 14,

    FieldGetRequest = 20,
    FieldGetResponse = 21,
    FieldSetRequest = 22,
    FieldSetResponse = 23,

    EventBind = 30,
    EventUnbind = 31,
    EventFire = 32,

    DelegateInvoke = 40,
    DelegateResult = 41,

    ServiceRegister = 50,
    ServiceLookup = 51,
    ServiceLookupResult = 52,
    EnvironmentDescribe = 60,
    EnvironmentDescribeAck = 61,
}
