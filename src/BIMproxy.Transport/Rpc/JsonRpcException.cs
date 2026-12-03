// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Transport.Rpc;

/// <summary>A JSON-RPC error response, raised on the caller side or thrown by a handler to produce one.</summary>
public sealed class JsonRpcException : Exception
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="code">JSON-RPC error code.</param>
    /// <param name="message">Error message.</param>
    /// <param name="bimproxyCode">BIMproxy error code, when applicable.</param>
    public JsonRpcException(int code, string message, string? bimproxyCode = null)
        : base(message)
    {
        Code = code;
        BimproxyCode = bimproxyCode;
    }

    /// <summary>Gets the JSON-RPC error code.</summary>
    public int Code { get; }

    /// <summary>Gets the BIMproxy error code, when applicable.</summary>
    public string? BimproxyCode { get; }
}
