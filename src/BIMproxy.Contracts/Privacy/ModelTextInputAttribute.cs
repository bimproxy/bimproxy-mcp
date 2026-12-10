// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Contracts.Privacy;

/// <summary>
/// Marks a write-request property whose string value ends up as model text in Revit, so the write pipeline
/// rehydrates BIMproxy aliases before applying the change (docs/adr/0020-write-pipeline.md §6).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class ModelTextInputAttribute : Attribute;
