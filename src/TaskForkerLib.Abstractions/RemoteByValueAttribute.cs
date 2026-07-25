// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Abstractions;

/// <summary>
/// Declares that a type is intentionally transferred as an immutable value snapshot.
/// </summary>
/// <remarks>
/// Applying this attribute is an explicit wire-contract decision. The type must also be
/// supported by the configured serializer on both peers. Types without this contract are
/// transferred as remote handles, even when a serializer could technically encode them.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class RemoteByValueAttribute : Attribute
{
}
