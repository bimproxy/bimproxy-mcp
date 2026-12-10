// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Serialization;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Writes;

namespace BIMproxy.Audit.Sqlite;

/// <summary>
/// Canonical JSON context for persisted audit entries, JSON Lines export records, and undo records (same
/// options as <c>AuditJsonContext</c>: camelCase, not indented).
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(AuditEntry))]
[JsonSerializable(typeof(AuditRecord))]
[JsonSerializable(typeof(UndoRecord))]
internal sealed partial class SqliteAuditJsonContext : JsonSerializerContext;
