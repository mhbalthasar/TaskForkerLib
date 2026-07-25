// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Remoting;

public sealed class RemoteContractNotSupportedException : NotSupportedException
{
    public RemoteContractNotSupportedException(string message) : base(message) { }
}

internal static class RemoteContract
{
    public static Type Normalize(Type type) => type.IsByRef ? type.GetElementType()! : type;

    public static void ValidateWireType(Type type, string context)
    {
        ArgumentNullException.ThrowIfNull(type);
        var normalized = Normalize(type);
        if (normalized.IsPointer || normalized.IsFunctionPointer || normalized.IsByRefLike)
            throw new RemoteContractNotSupportedException(
                $"{context} uses unsupported type '{type}'. Pointer, function-pointer and " +
                "ref-struct values cannot cross a TaskForkerLib RPC boundary.");
        if (normalized.ContainsGenericParameters)
            throw new RemoteContractNotSupportedException(
                $"{context} uses open generic type '{type}', which cannot cross an RPC boundary.");
    }

    public static RemoteContractNotSupportedException ConcreteHandle(Type type, string context) =>
        new($"{context} produced remote handle data that cannot be assigned to concrete CLR type " +
            $"'{type.FullName}'. Request DummyObject or RemoteObjectReference, or expose an interface " +
            "contract and call As<T>().");
}
