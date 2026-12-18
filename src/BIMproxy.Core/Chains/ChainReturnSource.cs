// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;

namespace BIMproxy.Core.Chains;

/// <summary>The rows a <c>from</c> reference reaches, with their model field path prefix and the classes of the step.</summary>
internal sealed record ChainReturnSource(List<JsonElement> Rows, string[] Prefix, ChainFieldClasses Classes);
