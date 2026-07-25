// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using System.Security.Cryptography;
using System.Text;

namespace TaskForkerLib.Transport;

internal static class EndpointName
{
    public static string StableId(string endpoint, int bytes = 8) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)).AsSpan(0, bytes));
}
