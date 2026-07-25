// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Collections;
using System.Globalization;
using System.Reflection;
using MemoryPack;
using TaskForkerLib.Abstractions;

namespace TaskForkerLib.Remoting;

public enum RemoteMemberKind : byte
{
    Unknown,
    Constructor,
    Method,
    Field,
    Property,
    Event,
    NestedType,
}

public enum RemoteAttributeValueKind : byte
{
    Null,
    Primitive,
    String,
    Type,
    Enum,
    Array,
    Other,
}

/// <summary>Serializable description of one reflected attribute value.</summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteAttributeValueDescriptor(
    string Name,
    string TypeName,
    RemoteAttributeValueKind Kind,
    string? Value);

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteGenericParameterDescriptor(
    string Name,
    int Position,
    int Attributes,
    string[] ConstraintTypeNames);

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteAssemblyDescriptor(
    string FullName,
    string Name,
    string? Version,
    string? CultureName,
    string PublicKeyToken,
    bool IsDynamic,
    string? Location);

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteModuleDescriptor(
    string Name,
    string ScopeName,
    string FullyQualifiedName,
    string ModuleVersionId,
    int MetadataToken);

[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteInterfaceMapDescriptor(
    string InterfaceTypeName,
    string[] InterfaceMethodIds,
    string[] TargetMethodIds);

/// <summary>Serializable <see cref="CustomAttributeData"/> projection.</summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteAttributeDescriptor(
    string AttributeTypeName,
    RemoteAttributeValueDescriptor[] ConstructorArguments,
    RemoteAttributeValueDescriptor[] NamedArguments);

/// <summary>Serializable parameter metadata used by remote member inspection.</summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteParameterDescriptor(
    string Name,
    string ParameterTypeName,
    int Position,
    bool IsOut,
    bool IsOptional,
    bool HasDefaultValue,
    string? DefaultValue);

/// <summary>
/// Stable, serializer-friendly member metadata. Reflection objects themselves never cross
/// the process boundary; <see cref="Id"/> can be passed back to attribute APIs.
/// </summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteMemberDescriptor(
    string Id,
    RemoteMemberKind Kind,
    string Name,
    string DeclaringTypeName,
    string? ValueTypeName,
    RemoteParameterDescriptor[] Parameters,
    string[] GenericParameterNames,
    bool IsPublic,
    bool IsStatic,
    bool IsSpecialName,
    bool CanRead,
    bool CanWrite,
    int MetadataToken,
    string ModuleName,
    RemoteGenericParameterDescriptor[] GenericParameters,
    RemoteAttributeDescriptor[] CustomAttributes);

/// <summary>Stable, serializer-friendly runtime type metadata.</summary>
[MemoryPackable]
[RemoteByValue]
public readonly partial record struct RemoteTypeDescriptor(
    string Name,
    string? Namespace,
    string FullName,
    string AssemblyQualifiedName,
    string? BaseTypeName,
    string[] InterfaceTypeNames,
    bool IsClass,
    bool IsValueType,
    bool IsEnum,
    bool IsInterface,
    bool IsAbstract,
    bool IsSealed,
    bool IsGenericType,
    bool ContainsGenericParameters,
    RemoteGenericParameterDescriptor[] GenericParameters,
    RemoteAssemblyDescriptor Assembly,
    RemoteModuleDescriptor Module,
    RemoteAttributeDescriptor[] CustomAttributes);

internal static class RemoteReflectionDescriptorFactory
{
    private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

    public static RemoteTypeDescriptor DescribeType(Type type)
    {
        return new RemoteTypeDescriptor(
            type.Name,
            type.Namespace,
            TypeName(type),
            type.AssemblyQualifiedName ?? TypeName(type),
            type.BaseType == null ? null : TypeName(type.BaseType),
            type.GetInterfaces().Select(TypeName).Order(StringComparer.Ordinal).ToArray(),
            type.IsClass,
            type.IsValueType,
            type.IsEnum,
            type.IsInterface,
            type.IsAbstract,
            type.IsSealed,
            type.IsGenericType,
            type.ContainsGenericParameters,
            DescribeGenericParameters(type.IsGenericType ? type.GetGenericArguments() : []),
            DescribeAssembly(type.Assembly),
            DescribeModule(type.Module),
            DescribeAttributes(type.CustomAttributes));
    }

    public static RemoteMemberDescriptor[] DescribeMembers(Type type, BindingFlags bindingFlags)
    {
        return type.GetMembers(bindingFlags)
            .Where(static member => ToKind(member) != RemoteMemberKind.Unknown)
            .Select(DescribeMember)
            .OrderBy(static member => member.Kind)
            .ThenBy(static member => member.Name, StringComparer.Ordinal)
            .ThenBy(static member => member.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public static RemoteMemberDescriptor DescribeMember(MemberInfo member)
    {
        var method = member as MethodBase;
        var field = member as FieldInfo;
        var property = member as PropertyInfo;
        var eventInfo = member as EventInfo;
        var accessor = property?.GetMethod ?? property?.SetMethod ?? eventInfo?.AddMethod ?? eventInfo?.RemoveMethod;
        var valueType = member switch
        {
            MethodInfo info => info.ReturnType,
            FieldInfo info => info.FieldType,
            PropertyInfo info => info.PropertyType,
            EventInfo info => info.EventHandlerType,
            Type info => info,
            _ => null,
        };
        var parameters = member switch
        {
            MethodBase info => info.GetParameters(),
            PropertyInfo info => info.GetIndexParameters(),
            _ => Array.Empty<ParameterInfo>(),
        };

        return new RemoteMemberDescriptor(
            MemberId(member),
            ToKind(member),
            member.Name,
            member.DeclaringType == null ? "" : TypeName(member.DeclaringType),
            valueType == null ? null : TypeName(valueType),
            parameters.Select(DescribeParameter).ToArray(),
            method?.IsGenericMethodDefinition == true
                ? method.GetGenericArguments().Select(static type => type.Name).ToArray()
                : Array.Empty<string>(),
            method?.IsPublic ?? field?.IsPublic ?? accessor?.IsPublic ?? (member as Type)?.IsPublic ?? false,
            method?.IsStatic ?? field?.IsStatic ?? accessor?.IsStatic ?? false,
            method?.IsSpecialName ?? field?.IsSpecialName ?? property?.IsSpecialName ?? eventInfo?.IsSpecialName ?? false,
            property?.CanRead ?? false,
            property?.CanWrite ?? false,
            GetMetadataToken(member),
            member.Module.Name,
            DescribeGenericParameters(method?.IsGenericMethod == true
                ? method.GetGenericArguments()
                : []),
            DescribeAttributes(member.CustomAttributes));
    }

    public static RemoteAttributeDescriptor[] DescribeAttributes(IEnumerable<CustomAttributeData> attributes)
    {
        return attributes.Select(static attribute => new RemoteAttributeDescriptor(
                TypeName(attribute.AttributeType),
                attribute.ConstructorArguments.Select((argument, index) =>
                    DescribeAttributeValue(index.ToString(CultureInfo.InvariantCulture), argument)).ToArray(),
                attribute.NamedArguments.Select(argument =>
                    DescribeAttributeValue(argument.MemberName, argument.TypedValue)).ToArray()))
            .OrderBy(static attribute => attribute.AttributeTypeName, StringComparer.Ordinal)
            .ToArray();
    }

    public static MemberInfo ResolveMember(Type type, string memberId)
    {
        return type.GetMembers(AllMembers).FirstOrDefault(member =>
                ToKind(member) != RemoteMemberKind.Unknown &&
                string.Equals(MemberId(member), memberId, StringComparison.Ordinal))
            ?? throw new MissingMemberException(type.FullName, memberId);
    }

    public static RemoteAttributeDescriptor[] DescribeMemberAttributes(
        Type type, string memberId, bool inherit)
    {
        var member = ResolveMember(type, memberId);
        var attributes = member.CustomAttributes.ToList();
        if (inherit && member is MethodInfo method)
        {
            var baseDefinition = method.GetBaseDefinition();
            if (baseDefinition != method)
            {
                var derivedTypes = attributes.Select(static attribute => attribute.AttributeType)
                    .ToHashSet();
                attributes.AddRange(baseDefinition.CustomAttributes.Where(attribute =>
                {
                    var usage = attribute.AttributeType.GetCustomAttribute<AttributeUsageAttribute>()
                        ?? new AttributeUsageAttribute(AttributeTargets.All);
                    return usage.Inherited && (usage.AllowMultiple || !derivedTypes.Contains(attribute.AttributeType));
                }));
            }
        }
        return DescribeAttributes(attributes);
    }

    public static RemoteAssemblyDescriptor DescribeAssembly(Assembly assembly)
    {
        var name = assembly.GetName();
        var token = name.GetPublicKeyToken();
        string? location;
        try { location = assembly.IsDynamic ? null : assembly.Location; }
        catch (NotSupportedException) { location = null; }
        return new RemoteAssemblyDescriptor(
            assembly.FullName ?? name.FullName ?? name.Name ?? "",
            name.Name ?? "",
            name.Version?.ToString(),
            string.IsNullOrEmpty(name.CultureName) ? null : name.CultureName,
            token is { Length: > 0 } ? Convert.ToHexString(token) : "",
            assembly.IsDynamic,
            location);
    }

    public static RemoteModuleDescriptor DescribeModule(Module module)
    {
        string fullyQualifiedName;
        try { fullyQualifiedName = module.FullyQualifiedName; }
        catch (NotSupportedException) { fullyQualifiedName = module.Name; }
        return new RemoteModuleDescriptor(
            module.Name,
            module.ScopeName,
            fullyQualifiedName,
            module.ModuleVersionId.ToString("D", CultureInfo.InvariantCulture),
            GetMetadataToken(module));
    }

    public static RemoteInterfaceMapDescriptor[] DescribeInterfaceMaps(Type type)
    {
        if (type.IsInterface || type.ContainsGenericParameters)
            return [];
        var result = new List<RemoteInterfaceMapDescriptor>();
        foreach (var interfaceType in type.GetInterfaces().OrderBy(TypeName, StringComparer.Ordinal))
        {
            try
            {
                var map = type.GetInterfaceMap(interfaceType);
                result.Add(new RemoteInterfaceMapDescriptor(
                    TypeName(interfaceType),
                    map.InterfaceMethods.Select(MemberId).ToArray(),
                    map.TargetMethods.Select(MemberId).ToArray()));
            }
            catch (ArgumentException)
            {
                // Runtime-generated and partially open types may not expose an interface map.
            }
        }
        return result.ToArray();
    }

    public static RemoteGenericParameterDescriptor[] DescribeGenericParameters(
        IEnumerable<Type> genericParameters) =>
        genericParameters.Where(static type => type.IsGenericParameter)
            .Select(static type => new RemoteGenericParameterDescriptor(
                type.Name,
                type.GenericParameterPosition,
                (int)type.GenericParameterAttributes,
                type.GetGenericParameterConstraints().Select(TypeName).ToArray()))
            .OrderBy(static parameter => parameter.Position)
            .ToArray();

    public static string TypeName(Type type) =>
        type.AssemblyQualifiedName ?? type.FullName ?? type.Name;

    private static RemoteParameterDescriptor DescribeParameter(ParameterInfo parameter)
    {
        string? defaultValue = null;
        if (parameter.HasDefaultValue)
            defaultValue = FormatValue(parameter.DefaultValue);
        return new RemoteParameterDescriptor(
            parameter.Name ?? $"arg{parameter.Position}",
            TypeName(parameter.ParameterType),
            parameter.Position,
            parameter.IsOut,
            parameter.IsOptional,
            parameter.HasDefaultValue,
            defaultValue);
    }

    private static RemoteAttributeValueDescriptor DescribeAttributeValue(
        string name, CustomAttributeTypedArgument argument) =>
        new(name, TypeName(argument.ArgumentType), AttributeValueKind(argument),
            FormatValue(argument.Value));

    private static RemoteAttributeValueKind AttributeValueKind(CustomAttributeTypedArgument argument)
    {
        if (argument.Value == null)
            return RemoteAttributeValueKind.Null;
        if (argument.ArgumentType.IsArray)
            return RemoteAttributeValueKind.Array;
        if (argument.ArgumentType == typeof(string))
            return RemoteAttributeValueKind.String;
        if (argument.ArgumentType == typeof(Type))
            return RemoteAttributeValueKind.Type;
        if (argument.ArgumentType.IsEnum)
            return RemoteAttributeValueKind.Enum;
        return argument.ArgumentType.IsPrimitive || argument.ArgumentType == typeof(decimal)
            ? RemoteAttributeValueKind.Primitive
            : RemoteAttributeValueKind.Other;
    }

    private static string? FormatValue(object? value)
    {
        if (value == null)
            return null;
        if (value is Type type)
            return TypeName(type);
        if (value is IEnumerable<CustomAttributeTypedArgument> values)
            return "[" + string.Join(", ", values.Select(static item => FormatValue(item.Value))) + "]";
        if (value is string text)
            return text;
        if (value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        if (value is IEnumerable sequence)
            return "[" + string.Join(", ", sequence.Cast<object?>().Select(FormatValue)) + "]";
        return value.ToString();
    }

    internal static string MemberId(MemberInfo member)
    {
        var declaringType = member.DeclaringType == null ? "" : TypeName(member.DeclaringType);
        var parameters = member switch
        {
            MethodBase method => method.GetParameters().Select(parameter => TypeName(parameter.ParameterType)),
            PropertyInfo property => property.GetIndexParameters().Select(parameter => TypeName(parameter.ParameterType)),
            _ => Enumerable.Empty<string>(),
        };
        var genericArity = member is MethodInfo methodInfo && methodInfo.IsGenericMethodDefinition
            ? methodInfo.GetGenericArguments().Length
            : 0;
        return $"{(byte)ToKind(member)}|{declaringType}|{member.Name}|{genericArity}|{string.Join(";", parameters)}";
    }

    private static RemoteMemberKind ToKind(MemberInfo member) => member.MemberType switch
    {
        MemberTypes.Constructor => RemoteMemberKind.Constructor,
        MemberTypes.Method => RemoteMemberKind.Method,
        MemberTypes.Field => RemoteMemberKind.Field,
        MemberTypes.Property => RemoteMemberKind.Property,
        MemberTypes.Event => RemoteMemberKind.Event,
        MemberTypes.NestedType => RemoteMemberKind.NestedType,
        MemberTypes.TypeInfo => RemoteMemberKind.NestedType,
        _ => RemoteMemberKind.Unknown,
    };

    private static int GetMetadataToken(MemberInfo member)
    {
        try { return member.MetadataToken; }
        catch (InvalidOperationException) { return 0; }
    }

    private static int GetMetadataToken(Module module)
    {
        try { return module.MetadataToken; }
        catch (InvalidOperationException) { return 0; }
    }
}
