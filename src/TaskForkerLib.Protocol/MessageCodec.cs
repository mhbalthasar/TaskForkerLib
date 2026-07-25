// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using MemoryPack;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Protocol;

[MemoryPackable]
public readonly partial struct RemoteCallArgument
{
    // 0 = contracted snapshot, 1 = remote handle, 2 = protocol-owned snapshot.
    public readonly byte ArgumentType { get; }
    public readonly byte[] Data { get; }
    public readonly string? RuntimeTypeName { get; }
    public readonly bool ReferenceRetained { get; }

    public RemoteCallArgument(byte argumentType, byte[] data, string? runtimeTypeName = null,
        bool referenceRetained = false)
    {
        ArgumentType = argumentType;
        Data = data;
        RuntimeTypeName = runtimeTypeName;
        ReferenceRetained = referenceRetained;
    }

    public bool IsInline => ArgumentType is 0 or 2;
    public bool IsRemoteHandle => ArgumentType == 1;
    public bool IsProtocolSnapshot => ArgumentType == 2;
}

[MemoryPackable]
public readonly partial struct MethodInvokePacket
{
    public readonly ulong ObjectHandleId { get; }
    public readonly string MethodName { get; }
    public readonly RemoteCallArgument[] Arguments { get; }
    public readonly string[] ParameterTypeNames { get; }
    public readonly string[] GenericTypeArgumentNames { get; }
    public readonly int BindingFlags { get; }
    public readonly bool AllowOptionalAndParamArray { get; }

    public MethodInvokePacket(ulong objectHandleId, string methodName, RemoteCallArgument[] arguments,
        string[]? parameterTypeNames = null, string[]? genericTypeArgumentNames = null,
        int bindingFlags = 0, bool allowOptionalAndParamArray = true)
    {
        ObjectHandleId = objectHandleId;
        MethodName = methodName;
        Arguments = arguments;
        ParameterTypeNames = parameterTypeNames ?? Array.Empty<string>();
        GenericTypeArgumentNames = genericTypeArgumentNames ?? Array.Empty<string>();
        BindingFlags = bindingFlags;
        AllowOptionalAndParamArray = allowOptionalAndParamArray;
    }
}

[MemoryPackable]
public readonly partial struct MethodResultPacket
{
    public readonly bool Success { get; }
    public readonly byte[] ResultData { get; }
    public readonly string? ErrorMessage { get; }
    // 0 = null/void, 1 = inline value, 2 = remote handle.
    public readonly byte ResultKind { get; }
    public readonly string? RuntimeTypeName { get; }
    public readonly bool ReferenceRetained { get; }
    public readonly int[] UpdatedArgumentIndices { get; }
    public readonly RemoteCallArgument[] UpdatedArguments { get; }

    public MethodResultPacket(bool success, byte[] resultData, string? errorMessage = null,
        byte resultKind = 0, string? runtimeTypeName = null, bool referenceRetained = false,
        int[]? updatedArgumentIndices = null, RemoteCallArgument[]? updatedArguments = null)
    {
        Success = success;
        ResultData = resultData;
        ErrorMessage = errorMessage;
        ResultKind = resultKind;
        RuntimeTypeName = runtimeTypeName;
        ReferenceRetained = referenceRetained;
        UpdatedArgumentIndices = updatedArgumentIndices ?? Array.Empty<int>();
        UpdatedArguments = updatedArguments ?? Array.Empty<RemoteCallArgument>();
    }
}

[MemoryPackable]
public readonly partial struct EventBindPacket
{
    public readonly ulong ObjectHandleId { get; }
    public readonly string EventName { get; }
    public readonly ulong CallbackHandleId { get; }
    public readonly int BindingFlags { get; }

    public EventBindPacket(ulong objectHandleId, string eventName, ulong callbackHandleId,
        int bindingFlags = 0)
    {
        ObjectHandleId = objectHandleId;
        EventName = eventName;
        CallbackHandleId = callbackHandleId;
        BindingFlags = bindingFlags;
    }
}

[MemoryPackable]
public readonly partial struct EventFirePacket
{
    public readonly ulong ObjectHandleId { get; }
    public readonly string EventName { get; }
    public readonly RemoteCallArgument[] Args { get; }

    public EventFirePacket(ulong objectHandleId, string eventName, RemoteCallArgument[] args)
    {
        ObjectHandleId = objectHandleId;
        EventName = eventName;
        Args = args;
    }
}

[MemoryPackable]
public readonly partial struct ObjectCreatePacket
{
    public readonly string TypeName { get; }
    public readonly RemoteCallArgument[] ConstructorArgs { get; }

    public ObjectCreatePacket(string typeName, RemoteCallArgument[] constructorArgs)
    {
        TypeName = typeName;
        ConstructorArgs = constructorArgs;
    }
}

[MemoryPackable]
public readonly partial struct ServiceLookupPacket
{
    public readonly string ServiceName { get; }

    public ServiceLookupPacket(string serviceName)
    {
        ServiceName = serviceName;
    }
}

[MemoryPackable]
public readonly partial struct ServiceLookupResultPacket
{
    public readonly bool Found { get; }
    public readonly ulong HandleId { get; }

    public ServiceLookupResultPacket(bool found, ulong handleId)
    {
        Found = found;
        HandleId = handleId;
    }
}

public static class MessageCodec
{
    public static T DecodePayload<T>(ReadOnlySpan<byte> data)
    {
        return MemoryPackSerializer.Deserialize<T>(data)!;
    }
}
