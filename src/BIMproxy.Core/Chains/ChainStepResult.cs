// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Chains;

/// <summary>The merged, anonymized response of one chain step, with the model fields of its tool.</summary>
public sealed record ChainStepResult(JsonElement Envelope, IReadOnlyList<ModelField> ModelFields);
