// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections.Concurrent;
using System.Reflection;
using System.Numerics;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Protocol;

public class TypeClassifier
{
    private static readonly HashSet<Type> BuiltInSnapshotTypes = new()
    {
        typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort),
        typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float),
        typeof(double), typeof(decimal), typeof(char), typeof(string),
        typeof(Guid), typeof(DateTime), typeof(DateTimeOffset),
        typeof(TimeSpan), typeof(Uri), typeof(Version),
        typeof(nint), typeof(nuint),
        typeof(BigInteger), typeof(Complex),
        typeof(void),
    };

    private readonly ConcurrentDictionary<Type, bool> _cache = new();

    private readonly ConcurrentDictionary<Type, byte> _userSnapshotTypes = new();

    public TypeClassifier()
    {
    }

    public TypeClassifier(IEnumerable<Type> additionalSimpleTypes)
    {
        foreach (var t in additionalSimpleTypes)
            AddSnapshotType(t);
    }

    /// <summary>
    /// Returns whether a type has an explicit or built-in by-value wire contract.
    /// </summary>
    public bool IsByValueType(Type type) => IsSnapshotType(type);

    /// <summary>
    /// Returns whether values of <paramref name="type"/> have an explicit immutable-snapshot
    /// wire contract. Mutable arrays, including <see cref="byte"/> arrays, are not snapshots
    /// unless an application explicitly registers that exact type.
    /// </summary>
    public bool IsSnapshotType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _cache.GetOrAdd(type, ClassifySnapshotType);
    }

    /// <summary>
    /// Compatibility name for <see cref="IsByValueType"/>.
    /// </summary>
    public bool IsSimpleType(Type type) => IsSnapshotType(type);

    private bool ClassifySnapshotType(Type type)
    {
        if (BuiltInSnapshotTypes.Contains(type) || type.IsEnum)
            return true;
        if (_userSnapshotTypes.ContainsKey(type))
            return true;
        if (type.IsArray)
            return false;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
            return IsSnapshotType(type.GetGenericArguments()[0]);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return type.GetGenericArguments().All(IsSnapshotType);
        return type.GetCustomAttribute<RemoteByValueAttribute>() != null &&
               IsValidSnapshotContractType(type);
    }

    public bool IsRemoteCapable(Type type)
    {
        return type.IsInterface;
    }

    /// <summary>
    /// Explicitly opts a serializer-supported type into value-snapshot transfer.
    /// </summary>
    public void AddSnapshotType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!IsValidSnapshotContractType(type, allowArray: true))
            throw new ArgumentException(
                $"Type '{type}' cannot be used as a remote value snapshot.", nameof(type));
        _userSnapshotTypes.TryAdd(type, 0);
        _cache.TryRemove(type, out _);
    }

    public void AddByValueType(Type type) => AddSnapshotType(type);

    public void AddByValueTypes(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        foreach (var type in types)
            AddByValueType(type);
    }

    /// <summary>
    /// Compatibility alias for <see cref="AddByValueType"/>.
    /// </summary>
    public void AddUserSimpleType(Type type)
    {
        AddByValueType(type);
    }

    public void AddUserSimpleTypes(IEnumerable<Type> types)
    {
        AddByValueTypes(types);
    }

    public static TypeClassifier Default { get; } = new();

    private static bool IsValidSnapshotContractType(Type type, bool allowArray = false)
    {
        if (type.IsByRef || type.IsPointer || type.IsFunctionPointer || type.IsByRefLike ||
            type.ContainsGenericParameters || type == typeof(void) ||
            typeof(Delegate).IsAssignableFrom(type))
            return false;
        if (type.IsArray)
            return allowArray && type.GetArrayRank() == 1 &&
                   IsValidSnapshotContractType(type.GetElementType()!, allowArray: true);
        return !type.IsInterface && !type.IsAbstract;
    }
}
