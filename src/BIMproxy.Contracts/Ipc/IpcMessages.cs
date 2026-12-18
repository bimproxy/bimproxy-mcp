// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;

namespace BIMproxy.Contracts.Ipc;

/// <summary>Constants of the BIMproxy IPC protocol (JSON-RPC 2.0 over a length-prefixed named pipe).</summary>
public static class IpcProtocol
{
    /// <summary>Version of the IPC protocol.</summary>
    public const int Version = 3;

    /// <summary>First message of every connection.</summary>
    public const string HelloMethod = "bimproxy/hello";

    /// <summary>Executes a tool.</summary>
    public const string ToolsCallMethod = "bimproxy/tools/call";

    /// <summary>Returns the state of the host (open documents, busy state).</summary>
    public const string HostStatusMethod = "bimproxy/host/status";

    /// <summary>Notification cancelling a pending request.</summary>
    public const string CancelMethod = "$/cancelRequest";

    /// <summary>One-way notification sent by the host reporting progress on an in-flight tool call.</summary>
    public const string ProgressMethod = "bimproxy/progress";

    /// <summary>Prefix of development-only methods, compiled in Debug builds only.</summary>
    public const string DevMethodPrefix = "bimproxy/dev/";
}

/// <summary>JSON-RPC 2.0 message. A single type covers requests, notifications and responses.</summary>
public sealed record JsonRpcMessage
{
    /// <summary>Gets the JSON-RPC version, always "2.0".</summary>
    public string Jsonrpc { get; init; } = "2.0";

    /// <summary>Gets the request id; null for notifications.</summary>
    public long? Id { get; init; }

    /// <summary>Gets the method name; null for responses.</summary>
    public string? Method { get; init; }

    /// <summary>Gets the parameters of a request or notification.</summary>
    public JsonElement? Params { get; init; }

    /// <summary>Gets the result of a successful response.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Gets the error of a failed response.</summary>
    public JsonRpcError? Error { get; init; }
}

/// <summary>
/// JSON-RPC 2.0 error object. Used for protocol-level failures only; tool failures are
/// <c>ToolCallResult.IsError</c>.
/// </summary>
public sealed record JsonRpcError(int Code, string Message, string? BimproxyCode);

/// <summary>JSON-RPC error codes used by BIMproxy.</summary>
public static class JsonRpcErrorCodes
{
    /// <summary>Invalid JSON.</summary>
    public const int ParseError = -32700;

    /// <summary>Not a valid request object.</summary>
    public const int InvalidRequest = -32600;

    /// <summary>Unknown method.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>Invalid parameters.</summary>
    public const int InvalidParams = -32602;

    /// <summary>Internal error.</summary>
    public const int InternalError = -32603;

    /// <summary>Missing or invalid session token.</summary>
    public const int Unauthorized = -32001;

    /// <summary>Incompatible protocol version.</summary>
    public const int ProtocolMismatch = -32002;

    /// <summary>Request cancelled.</summary>
    public const int RequestCancelled = -32800;
}

/// <summary>Parameters of <see cref="IpcProtocol.HelloMethod"/>.</summary>
public sealed record HelloParams(int ProtocolVersion, string Token, string ClientName, string ClientVersion);

/// <summary>Result of <see cref="IpcProtocol.HelloMethod"/>.</summary>
public sealed record HelloResult(int ProtocolVersion, string HostKind, string HostVersion, string BimproxyVersion, string InstanceId);

/// <summary>Parameters of <see cref="IpcProtocol.ToolsCallMethod"/>.</summary>
/// <param name="Internal">Optional and backward compatible: true when the server issues the call itself</param>
/// <param name="ChainDefinition">Optional: the chain definition as the AI sent it</param>
/// <param name="Tool">Tool name</param>
/// <param name="Arguments">Tool arguments as received from the MCP client</param>
/// <param name="CallId">Identifier of the call</param>
/// <param name="ClientName">Name of the MCP client, for the audit journal</param>
/// <param name="ChainId">Optional and backward compatible</param>
/// <param name="ChainStep">Optional: 1-based step of the chain this inner call runs</param>
/// <param name="ExpectedActiveDocumentId">
/// Optional and backward compatible: the active document the server last saw, sent with a live write that names no document;
/// the add-in refuses the write when another document is active
/// </param>
public sealed record ToolCallParams(
    string Tool,
    JsonElement Arguments,
    string CallId,
    string? ClientName,
    bool Internal = false,
    string? ChainId = null,
    int? ChainStep = null,
    string? ChainDefinition = null,
    string? ExpectedActiveDocumentId = null);

/// <summary>Result of <see cref="IpcProtocol.ToolsCallMethod"/>: the exact MCP content returned to the AI.</summary>
public sealed record ToolCallResult(IReadOnlyList<ContentBlock> Content, bool IsError);

/// <summary>An MCP content block.</summary>
public sealed record ContentBlock(string Type, string? Text, string? Data, string? MimeType)
{
    /// <summary>Creates a text block.</summary>
    public static ContentBlock FromText(string text) => new("text", text, null, null);

    /// <summary>Creates an image block.</summary>
    public static ContentBlock FromImage(string base64Data, string mimeType) => new("image", null, base64Data, mimeType);
}

/// <summary>Parameters of <see cref="IpcProtocol.CancelMethod"/>.</summary>
public sealed record CancelParams(long Id);

/// <summary>Parameters of <see cref="IpcProtocol.ProgressMethod"/>.</summary>
public sealed record ProgressParams(string CallId, int Progress, int Total);

/// <summary>Result of <see cref="IpcProtocol.HostStatusMethod"/>.</summary>
public sealed record HostStatusResult(string HostKind, string HostVersion, int ProcessId, IReadOnlyList<HostDocumentStatus> Documents);

/// <summary>State of one open document.</summary>
/// <param name="PathName">Full path; empty for a document never saved</param>
/// <param name="DocumentId">Opaque document id</param>
/// <param name="Title">Document title</param>
/// <param name="IsModified">Whether the document has unsaved changes</param>
/// <param name="IsActive">Whether it is the active document</param>
/// <param name="IsFamilyDocument">Whether it is a family document</param>
public sealed record HostDocumentStatus(string DocumentId, string Title, string PathName, bool IsModified, bool IsActive, bool IsFamilyDocument);
