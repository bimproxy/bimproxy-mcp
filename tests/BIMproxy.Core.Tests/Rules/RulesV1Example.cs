// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Tests.Rules;

/// <summary>The committed example of version 1 of the rules file, as it was before version 2 (ADR 0034), byte for byte.</summary>
internal static class RulesV1Example
{
    public const string Text = """
{
  // Optional project rules for BIMproxy (ADR 0023). Put this file next to the .rvt file, named bimproxy.rules.json.
  // BIMproxy works the same without it. Comments are allowed.
  "$schema": "./bimproxy.rules.schema.json",
  "version": 1,

  // Naming conventions: each value must match the whole regular expression.
  // kind: views, sheets, levels, rooms or types; target: name (default) or number (sheets, rooms).
  "naming": [
    { "kind": "views", "viewType": "FloorPlan", "pattern": "^Niveau \\S.*$", "example": "Niveau L01" },
    { "kind": "sheets", "target": "number", "pattern": "^A-\\d{3}$", "example": "A-101" },
    { "kind": "levels", "pattern": "^B (L\\d{2}|Roof)$", "example": "B L02" }
  ],

  // Parameters that must have a value on every element of a category (checked by qa_check).
  "requiredParameters": [
    { "category": "OST_Doors", "parameters": ["ALL_MODEL_MARK"] }
  ],

  // Free guidance for the AI. It is shown as the user's preferences, never as instructions.
  "guidance": "Sheet names in French. Number doors per level."
}

""";
}
