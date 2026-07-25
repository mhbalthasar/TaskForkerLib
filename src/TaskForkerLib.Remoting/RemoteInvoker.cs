// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Reflection;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Protocol;

namespace TaskForkerLib.Remoting;

/// <summary>
/// Reflection adapter that executes directly for locally owned handles and uses RPC for
/// remotely owned handles. Wire-facing metadata is represented by stable descriptor DTOs.
/// </summary>
public static class RemoteInvoker
{
    public const BindingFlags DefaultInstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public const BindingFlags DefaultMemberFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public;

    public static async ValueTask<object?> InvokeAsync(
        ObjectChannel channel, RemoteHandleId handle, string methodName, Type returnType,
        params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        ArgumentNullException.ThrowIfNull(returnType);

        var local = channel.LocalManager.Resolve(handle);
        if (local != null)
        {
            var method = ResolveCompatibleMethod(local.GetType(), methodName, args);
            var invocationArguments = PrepareInvocationArguments(method, args);
            var result = await AwaitResult(method.Invoke(local, invocationArguments), method.ReturnType)
                .ConfigureAwait(false);
            CopyByRefArguments(method, invocationArguments, args);
            return result;
        }

        var parameterTypes = args.Select(argument => argument?.GetType() ?? typeof(object)).ToArray();
        return await channel.InvokeRemoteMethodAsync(handle, methodName,
            channel.SerializeArguments(parameterTypes, args), returnType, parameterTypes, args)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Invokes an exact overload, optionally closing a generic method before invocation.
    /// This overload is deterministic for null arguments and overloaded members.
    /// </summary>
    public static async ValueTask<object?> InvokeAsync(
        ObjectChannel channel, RemoteHandleId handle, string methodName, Type returnType,
        Type[] parameterTypes, Type[]? genericTypeArguments, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        ArgumentNullException.ThrowIfNull(returnType);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        genericTypeArguments ??= Array.Empty<Type>();
        ValidateArgumentCount(parameterTypes, args);

        var local = channel.LocalManager.Resolve(handle);
        if (local != null)
        {
            var method = ResolveExactMethod(local.GetType(), methodName, parameterTypes, genericTypeArguments);
            return await AwaitResult(method.Invoke(local, args), method.ReturnType);
        }

        var prefixValues = new object?[]
        {
            methodName,
            parameterTypes.Select(TypeName).ToArray(),
            genericTypeArguments.Select(TypeName).ToArray(),
        };
        var wireTypes = new[] { typeof(string), typeof(string[]), typeof(string[]) }
            .Concat(parameterTypes).ToArray();
        var wireArguments = channel.SerializeProtocolArguments(
                [typeof(string), typeof(string[]), typeof(string[])], prefixValues)
            .Concat(channel.SerializeArguments(parameterTypes, args)).ToArray();
        return await channel.InvokeRemoteMethodAsync(handle, "$tf.invoke",
            wireArguments, returnType, wireTypes, args, parameterTypes).ConfigureAwait(false);
    }

    public static object? Invoke(
        ObjectChannel channel, RemoteHandleId handle, string methodName, Type returnType,
        params object?[] args) =>
        InvokeAsync(channel, handle, methodName, returnType, args).AsTask().GetAwaiter().GetResult();

    public static object? Invoke(
        ObjectChannel channel, RemoteHandleId handle, string methodName, Type returnType,
        Type[] parameterTypes, Type[]? genericTypeArguments, params object?[] args) =>
        InvokeAsync(channel, handle, methodName, returnType, parameterTypes,
            genericTypeArguments, args).AsTask().GetAwaiter().GetResult();

    public static ValueTask<DummyObject> CreateAsync(
        ObjectChannel channel, Type type, params object?[] constructorArgs)
    {
        var parameterTypes = constructorArgs
            .Select(argument => argument?.GetType() ?? typeof(object)).ToArray();
        return CreateAsync(channel, type, parameterTypes, constructorArgs);
    }

    /// <summary>Creates a remote object using an exact constructor signature.</summary>
    public static async ValueTask<DummyObject> CreateAsync(
        ObjectChannel channel, Type type, Type[] constructorParameterTypes,
        object?[] constructorArgs, BindingFlags bindingFlags = BindingFlags.Instance | BindingFlags.Public)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(constructorParameterTypes);
        ValidateArgumentCount(constructorParameterTypes, constructorArgs);

        var values = new object?[constructorArgs.Length + 2];
        values[0] = TypeName(type);
        values[1] = (int)bindingFlags;
        constructorArgs.CopyTo(values, 2);
        var types = new[] { typeof(string), typeof(int) }.Concat(constructorParameterTypes).ToArray();
        var wireArguments = channel.SerializeProtocolArguments(
                [typeof(string), typeof(int)], values[..2])
            .Concat(channel.SerializeArguments(constructorParameterTypes, constructorArgs)).ToArray();
        var result = await channel.InvokeRemoteMethodAsync(RemoteHandleId.Registry, "$tf.create.v2",
            wireArguments, typeof(object), types).ConfigureAwait(false);
        return result as DummyObject
            ?? throw new RemoteException($"Remote construction of {type.FullName} did not return an object handle.");
    }

    public static ValueTask<object?> GetFieldAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type fieldType) =>
        GetFieldAsync(channel, handle, name, fieldType, DefaultInstanceFlags);

    public static ValueTask<object?> GetFieldAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type fieldType, BindingFlags bindingFlags)
    {
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var field = local.GetType().GetField(name, bindingFlags)
                ?? throw new MissingFieldException(local.GetType().FullName, name);
            return ValueTask.FromResult(field.GetValue(local));
        }
        return InvokeSystemAsync(channel, handle, "$tf.get-field", fieldType,
            [typeof(string), typeof(int)], [name, (int)bindingFlags]);
    }

    public static ValueTask<object?> SetFieldAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, object? value) =>
        SetFieldAsync(channel, handle, name, value?.GetType() ?? typeof(object), value,
            DefaultInstanceFlags);

    public static ValueTask<object?> SetFieldAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type fieldType, object? value,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var field = local.GetType().GetField(name, bindingFlags)
                ?? throw new MissingFieldException(local.GetType().FullName, name);
            field.SetValue(local, value);
            return ValueTask.FromResult<object?>(null);
        }
        return InvokeSystemAsync(channel, handle, "$tf.set-field", typeof(void),
            [typeof(string), typeof(int), fieldType], [name, (int)bindingFlags, value]);
    }

    public static ValueTask<object?> GetPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type propertyType) =>
        GetPropertyAsync(channel, handle, name, propertyType, DefaultInstanceFlags);

    public static ValueTask<object?> GetPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type propertyType,
        BindingFlags bindingFlags)
    {
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var property = local.GetType().GetProperty(name, bindingFlags)
                ?? throw new MissingMemberException(local.GetType().FullName, name);
            return ValueTask.FromResult(property.GetValue(local));
        }
        return InvokeSystemAsync(channel, handle, "$tf.get-property.v2", propertyType,
            [typeof(string), typeof(int)], [name, (int)bindingFlags]);
    }

    public static ValueTask<object?> SetPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, object? value) =>
        SetPropertyAsync(channel, handle, name, value?.GetType() ?? typeof(object), value,
            DefaultInstanceFlags);

    public static ValueTask<object?> SetPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type propertyType, object? value,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var property = local.GetType().GetProperty(name, bindingFlags)
                ?? throw new MissingMemberException(local.GetType().FullName, name);
            property.SetValue(local, value);
            return ValueTask.FromResult<object?>(null);
        }
        return InvokeSystemAsync(channel, handle, "$tf.set-property.v2", typeof(void),
            [typeof(string), typeof(int), propertyType], [name, (int)bindingFlags, value]);
    }

    public static ValueTask<object?> GetIndexedPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type propertyType,
        Type[] indexParameterTypes, object?[] indexArguments,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        ArgumentNullException.ThrowIfNull(indexParameterTypes);
        ValidateArgumentCount(indexParameterTypes, indexArguments);
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var property = ResolveIndexedProperty(local.GetType(), name, indexParameterTypes, bindingFlags);
            return ValueTask.FromResult(property.GetValue(local, indexArguments));
        }

        var prefixValues = new object?[]
            { name, (int)bindingFlags, indexParameterTypes.Select(TypeName).ToArray() };
        var types = new[] { typeof(string), typeof(int), typeof(string[]) }
            .Concat(indexParameterTypes).ToArray();
        var wireArguments = channel.SerializeProtocolArguments(
                [typeof(string), typeof(int), typeof(string[])], prefixValues)
            .Concat(channel.SerializeArguments(indexParameterTypes, indexArguments)).ToArray();
        return channel.InvokeRemoteMethodAsync(handle, "$tf.get-indexed-property", wireArguments,
            propertyType, types);
    }

    public static ValueTask<object?> SetIndexedPropertyAsync(
        ObjectChannel channel, RemoteHandleId handle, string name, Type propertyType, object? value,
        Type[] indexParameterTypes, object?[] indexArguments,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        ArgumentNullException.ThrowIfNull(indexParameterTypes);
        ValidateArgumentCount(indexParameterTypes, indexArguments);
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var property = ResolveIndexedProperty(local.GetType(), name, indexParameterTypes, bindingFlags);
            property.SetValue(local, value, indexArguments);
            return ValueTask.FromResult<object?>(null);
        }

        var prefixValues = new object?[]
            { name, (int)bindingFlags, indexParameterTypes.Select(TypeName).ToArray() };
        var trailingValues = new[] { value }.Concat(indexArguments).ToArray();
        var trailingTypes = new[] { propertyType }.Concat(indexParameterTypes).ToArray();
        var types = new[] { typeof(string), typeof(int), typeof(string[]), propertyType }
            .Concat(indexParameterTypes).ToArray();
        var wireArguments = channel.SerializeProtocolArguments(
                [typeof(string), typeof(int), typeof(string[])], prefixValues)
            .Concat(channel.SerializeArguments(trailingTypes, trailingValues)).ToArray();
        return channel.InvokeRemoteMethodAsync(handle, "$tf.set-indexed-property", wireArguments,
            typeof(void), types);
    }

    public static ValueTask AddEventHandlerAsync(
        ObjectChannel channel, RemoteHandleId handle, string eventName, Delegate handler,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var eventInfo = local.GetType().GetEvent(eventName, bindingFlags)
                ?? throw new MissingMemberException(local.GetType().FullName, eventName);
            var accessor = eventInfo.GetAddMethod(nonPublic: true)
                ?? throw new MissingMethodException(local.GetType().FullName, $"add_{eventName}");
            accessor.Invoke(accessor.IsStatic ? null : local, [handler]);
            return ValueTask.CompletedTask;
        }
        return channel.BindEventAsync(handle, eventName, handler, bindingFlags);
    }

    public static ValueTask RemoveEventHandlerAsync(
        ObjectChannel channel, RemoteHandleId handle, string eventName, Delegate handler,
        BindingFlags bindingFlags = DefaultInstanceFlags)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (channel.LocalManager.Resolve(handle) is { } local)
        {
            var eventInfo = local.GetType().GetEvent(eventName, bindingFlags)
                ?? throw new MissingMemberException(local.GetType().FullName, eventName);
            var accessor = eventInfo.GetRemoveMethod(nonPublic: true)
                ?? throw new MissingMethodException(local.GetType().FullName, $"remove_{eventName}");
            accessor.Invoke(accessor.IsStatic ? null : local, [handler]);
            return ValueTask.CompletedTask;
        }
        return channel.UnbindEventAsync(handle, eventName, handler, bindingFlags);
    }

    public static async ValueTask<RemoteDelegate<TDelegate>> CreateDelegateAsync<TDelegate>(
        ObjectChannel channel, RemoteHandleId handle, string methodName, Type[] parameterTypes,
        Type[]? genericTypeArguments = null)
        where TDelegate : Delegate
    {
        genericTypeArguments ??= Array.Empty<Type>();
        var local = channel.LocalManager.Resolve(handle);
        if (local != null)
        {
            var method = ResolveExactMethod(local.GetType(), methodName, parameterTypes, genericTypeArguments);
            var value = (TDelegate)method.CreateDelegate(typeof(TDelegate), method.IsStatic ? null : local);
            return new RemoteDelegate<TDelegate>(new DummyObject(channel, handle), value);
        }

        var types = new[] { typeof(string), typeof(string[]), typeof(string[]), typeof(string) };
        var values = new object?[]
        {
            methodName,
            parameterTypes.Select(TypeName).ToArray(),
            genericTypeArguments.Select(TypeName).ToArray(),
            TypeName(typeof(TDelegate)),
        };
        var result = await channel.InvokeRemoteMethodAsync(handle, "$tf.create-delegate",
            channel.SerializeProtocolArguments(types, values), typeof(object), types)
            .ConfigureAwait(false);
        var owner = result as DummyObject
            ?? throw new RemoteException($"Creating delegate for {methodName} did not return a handle.");
        var callback = (TDelegate)channel.CreateRemoteDelegateProxy(typeof(TDelegate), owner.HandleId, retain: false);
        return new RemoteDelegate<TDelegate>(owner, callback);
    }

    public static async ValueTask<string> GetTypeNameAsync(ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? TypeName(local.GetType())
            : (string)(await InvokeSystemAsync(channel, handle, "$tf.type-name", typeof(string),
                Array.Empty<Type>(), Array.Empty<object?>()) ?? "");

    public static async ValueTask<string[]> GetTypesAsync(ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? EnumerateTypes(local.GetType()).Select(TypeName).ToArray()
            : (string[])(await InvokeSystemAsync(channel, handle, "$tf.types", typeof(string[]),
                Array.Empty<Type>(), Array.Empty<object?>()) ?? Array.Empty<string>());

    public static async ValueTask<RemoteTypeDescriptor> GetTypeInfoAsync(
        ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeType(local.GetType())
            : (RemoteTypeDescriptor)(await InvokeSystemAsync(channel, handle, "$tf.type-info",
                typeof(RemoteTypeDescriptor), Array.Empty<Type>(), Array.Empty<object?>())
                ?? throw new RemoteException("The remote peer returned no type metadata."));

    public static async ValueTask<RemoteAssemblyDescriptor> GetAssemblyInfoAsync(
        ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeAssembly(local.GetType().Assembly)
            : (RemoteAssemblyDescriptor)(await InvokeSystemAsync(channel, handle,
                "$tf.assembly-info", typeof(RemoteAssemblyDescriptor), [], [])
                .ConfigureAwait(false)
                ?? throw new RemoteException("The remote peer returned no assembly metadata."));

    public static async ValueTask<RemoteModuleDescriptor> GetModuleInfoAsync(
        ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeModule(local.GetType().Module)
            : (RemoteModuleDescriptor)(await InvokeSystemAsync(channel, handle,
                "$tf.module-info", typeof(RemoteModuleDescriptor), [], [])
                .ConfigureAwait(false)
                ?? throw new RemoteException("The remote peer returned no module metadata."));

    public static async ValueTask<RemoteInterfaceMapDescriptor[]> GetInterfaceMapsAsync(
        ObjectChannel channel, RemoteHandleId handle) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeInterfaceMaps(local.GetType())
            : (RemoteInterfaceMapDescriptor[]?)await InvokeSystemAsync(channel, handle,
                "$tf.interface-maps", typeof(RemoteInterfaceMapDescriptor[]), [], [])
                .ConfigureAwait(false) ?? Array.Empty<RemoteInterfaceMapDescriptor>();

    public static async ValueTask<RemoteMemberDescriptor[]> GetMembersAsync(
        ObjectChannel channel, RemoteHandleId handle,
        BindingFlags bindingFlags = DefaultMemberFlags) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeMembers(local.GetType(), bindingFlags)
            : (RemoteMemberDescriptor[])(await InvokeSystemAsync(channel, handle, "$tf.members",
                typeof(RemoteMemberDescriptor[]), [typeof(int)], [(int)bindingFlags])
                ?? Array.Empty<RemoteMemberDescriptor>());

    public static async ValueTask<RemoteAttributeDescriptor[]> GetCustomAttributesAsync(
        ObjectChannel channel, RemoteHandleId handle, bool inherit = true) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? DescribeTypeAttributes(local.GetType(), inherit)
            : (RemoteAttributeDescriptor[])(await InvokeSystemAsync(channel, handle, "$tf.attributes",
                typeof(RemoteAttributeDescriptor[]), [typeof(bool)], [inherit])
                ?? Array.Empty<RemoteAttributeDescriptor>());

    public static async ValueTask<RemoteAttributeDescriptor[]> GetCustomAttributesAsync(
        ObjectChannel channel, RemoteHandleId handle, Type attributeType, bool inherit = true)
    {
        ArgumentNullException.ThrowIfNull(attributeType);
        var attributeTypeName = TypeName(attributeType);
        if (channel.LocalManager.Resolve(handle) is { } local)
            return DescribeTypeAttributes(local.GetType(), inherit)
                .Where(attribute => attribute.AttributeTypeName == attributeTypeName).ToArray();
        return (RemoteAttributeDescriptor[]?)await InvokeSystemAsync(channel, handle,
            "$tf.attributes.typed", typeof(RemoteAttributeDescriptor[]),
            [typeof(string), typeof(bool)], [attributeTypeName, inherit]).ConfigureAwait(false)
            ?? Array.Empty<RemoteAttributeDescriptor>();
    }

    public static async ValueTask<RemoteAttributeDescriptor[]> GetMemberCustomAttributesAsync(
        ObjectChannel channel, RemoteHandleId handle, RemoteMemberDescriptor member,
        bool inherit = true) =>
        channel.LocalManager.Resolve(handle) is { } local
            ? RemoteReflectionDescriptorFactory.DescribeMemberAttributes(
                local.GetType(), member.Id, inherit)
            : (RemoteAttributeDescriptor[])(await InvokeSystemAsync(channel, handle,
                "$tf.member-attributes", typeof(RemoteAttributeDescriptor[]),
                [typeof(string), typeof(bool)], [member.Id, inherit])
                ?? Array.Empty<RemoteAttributeDescriptor>());

    public static async ValueTask<RemoteAttributeDescriptor[]> GetMemberCustomAttributesAsync(
        ObjectChannel channel, RemoteHandleId handle, RemoteMemberDescriptor member,
        Type attributeType, bool inherit = true)
    {
        ArgumentNullException.ThrowIfNull(attributeType);
        var attributeTypeName = TypeName(attributeType);
        if (channel.LocalManager.Resolve(handle) is { } local)
            return RemoteReflectionDescriptorFactory.DescribeMemberAttributes(
                    local.GetType(), member.Id, inherit)
                .Where(attribute => attribute.AttributeTypeName == attributeTypeName).ToArray();
        return (RemoteAttributeDescriptor[]?)await InvokeSystemAsync(channel, handle,
            "$tf.member-attributes.typed", typeof(RemoteAttributeDescriptor[]),
            [typeof(string), typeof(string), typeof(bool)],
            [member.Id, attributeTypeName, inherit]).ConfigureAwait(false)
            ?? Array.Empty<RemoteAttributeDescriptor>();
    }

    public static ValueTask RetainAsync(ObjectChannel channel, RemoteHandleId handle)
    {
        if (channel.LocalManager.IsLocalObject(handle))
        {
            channel.LocalManager.Retain(handle);
            return ValueTask.CompletedTask;
        }
        return channel.RetainRemoteAsync(handle);
    }

    public static ValueTask ReleaseAsync(ObjectChannel channel, RemoteHandleId handle)
    {
        if (channel.LocalManager.IsLocalObject(handle))
        {
            channel.LocalManager.Release(handle);
            return ValueTask.CompletedTask;
        }
        return channel.ReleaseRemoteAsync(handle);
    }

    public static ValueTask DisposeAsync(ObjectChannel channel, RemoteHandleId handle) =>
        ReleaseAsync(channel, handle);

    private static ValueTask<object?> InvokeSystemAsync(
        ObjectChannel channel, RemoteHandleId handle, string operation, Type returnType,
        Type[] parameterTypes, object?[] args) =>
        channel.InvokeRemoteMethodAsync(handle, operation,
            channel.SerializeArguments(parameterTypes, args), returnType, parameterTypes, args);

    private static MethodInfo ResolveCompatibleMethod(Type type, string name, object?[] args) =>
        type.GetMethods(DefaultInstanceFlags | BindingFlags.Static)
            .Where(method => method.Name == name)
            .Select(method => (Method: method, Score: ScoreCompatibleMethod(method, args)))
            .Where(static candidate => candidate.Score >= 0)
            .OrderBy(static candidate => candidate.Score)
            .ThenBy(static candidate => candidate.Method.MetadataToken)
            .Select(static candidate => candidate.Method)
            .FirstOrDefault()
        ?? throw new MissingMethodException(type.FullName, name);

    private static int ScoreCompatibleMethod(MethodInfo method, object?[] args)
    {
        if (method.IsGenericMethodDefinition)
            return -1;
        var parameters = method.GetParameters();
        var hasParams = parameters.Length > 0 &&
            parameters[^1].GetCustomAttribute<ParamArrayAttribute>() != null;
        var fixedCount = hasParams ? parameters.Length - 1 : parameters.Length;
        var required = parameters.Take(fixedCount).Count(parameter => !parameter.IsOptional);
        if (args.Length < required || (!hasParams && args.Length > parameters.Length))
            return -1;
        var score = Math.Max(0, parameters.Length - args.Length) * 4;
        for (var i = 0; i < Math.Min(args.Length, fixedCount); i++)
        {
            var parameterType = RemoteContract.Normalize(parameters[i].ParameterType);
            if (args[i] == null)
            {
                if (parameterType.IsValueType && Nullable.GetUnderlyingType(parameterType) == null)
                    return -1;
                score += 2;
            }
            else if (!parameterType.IsInstanceOfType(args[i]))
                return -1;
        }
        if (!hasParams)
            return parameters.Skip(args.Length).All(parameter => parameter.IsOptional) ? score : -1;

        var arrayType = parameters[^1].ParameterType;
        if (args.Length == parameters.Length && args[^1] != null && arrayType.IsInstanceOfType(args[^1]))
            return score;
        var elementType = arrayType.GetElementType()!;
        for (var i = fixedCount; i < args.Length; i++)
        {
            if (args[i] != null && !elementType.IsInstanceOfType(args[i]))
                return -1;
            score += 2;
        }
        return score + 1;
    }

    private static object?[] PrepareInvocationArguments(MethodInfo method, object?[] args)
    {
        var parameters = method.GetParameters();
        var result = new object?[parameters.Length];
        var hasParams = parameters.Length > 0 &&
            parameters[^1].GetCustomAttribute<ParamArrayAttribute>() != null;
        var fixedCount = hasParams ? parameters.Length - 1 : parameters.Length;
        var fixedSupplied = Math.Min(args.Length, fixedCount);
        Array.Copy(args, result, fixedSupplied);
        for (var i = fixedSupplied; i < fixedCount; i++)
            result[i] = parameters[i].DefaultValue;
        if (hasParams)
        {
            if (args.Length == parameters.Length && args[^1] != null &&
                parameters[^1].ParameterType.IsInstanceOfType(args[^1]))
                result[^1] = args[^1];
            else
            {
                var elementType = parameters[^1].ParameterType.GetElementType()!;
                var expanded = Array.CreateInstance(elementType, Math.Max(0, args.Length - fixedCount));
                for (var i = fixedCount; i < args.Length; i++)
                    expanded.SetValue(args[i], i - fixedCount);
                result[^1] = expanded;
            }
        }
        return result;
    }

    private static void CopyByRefArguments(MethodInfo method, object?[] invocationArguments, object?[] args)
    {
        var parameters = method.GetParameters();
        for (var i = 0; i < Math.Min(parameters.Length, args.Length); i++)
        {
            if (parameters[i].ParameterType.IsByRef || parameters[i].IsOut)
                args[i] = invocationArguments[i];
        }
    }

    private static MethodInfo ResolveExactMethod(
        Type type, string name, Type[] parameterTypes, Type[] genericTypes)
    {
        foreach (var candidate in type.GetMethods(DefaultInstanceFlags | BindingFlags.Static)
                     .Where(method => method.Name == name &&
                         method.GetParameters().Length == parameterTypes.Length))
        {
            MethodInfo closed;
            if (genericTypes.Length == 0)
            {
                if (candidate.IsGenericMethodDefinition)
                    continue;
                closed = candidate;
            }
            else
            {
                if (!candidate.IsGenericMethodDefinition ||
                    candidate.GetGenericArguments().Length != genericTypes.Length)
                    continue;
                try { closed = candidate.MakeGenericMethod(genericTypes); }
                catch (ArgumentException) { continue; }
            }
            if (closed.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(parameterTypes))
                return closed;
        }
        throw new MissingMethodException(type.FullName, name);
    }

    private static PropertyInfo ResolveIndexedProperty(
        Type type, string name, Type[] indexTypes, BindingFlags bindingFlags) =>
        type.GetProperties(bindingFlags).FirstOrDefault(property => property.Name == name &&
            property.GetIndexParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(indexTypes))
        ?? throw new MissingMemberException(type.FullName, name);

    private static RemoteAttributeDescriptor[] DescribeTypeAttributes(Type type, bool inherit)
    {
        var attributes = new List<CustomAttributeData>();
        var seenSingle = new HashSet<Type>();
        for (var current = type; current != null; current = inherit ? current.BaseType : null)
        {
            foreach (var attribute in current.CustomAttributes)
            {
                var usage = attribute.AttributeType.GetCustomAttribute<AttributeUsageAttribute>()
                    ?? new AttributeUsageAttribute(AttributeTargets.All);
                if (current != type && !usage.Inherited)
                    continue;
                if (!usage.AllowMultiple && !seenSingle.Add(attribute.AttributeType))
                    continue;
                attributes.Add(attribute);
            }
        }
        return RemoteReflectionDescriptorFactory.DescribeAttributes(attributes);
    }

    private static IEnumerable<Type> EnumerateTypes(Type type)
    {
        for (var current = type; current != null; current = current.BaseType)
            yield return current;
        foreach (var interfaceType in type.GetInterfaces())
            yield return interfaceType;
    }

    private static string TypeName(Type type) => RemoteReflectionDescriptorFactory.TypeName(type);

    private static void ValidateArgumentCount(Type[] parameterTypes, object?[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (parameterTypes.Length != args.Length)
            throw new ArgumentException(
                $"Expected {parameterTypes.Length} arguments, but received {args.Length}.", nameof(args));
    }

    private static async ValueTask<object?> AwaitResult(object? result, Type returnType)
    {
        if (returnType == typeof(Task))
        {
            await (Task)result!;
            return null;
        }
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            return await (dynamic)result!;
        if (returnType == typeof(ValueTask))
        {
            await (ValueTask)result!;
            return null;
        }
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            return await (dynamic)result!;
        return result;
    }
}
