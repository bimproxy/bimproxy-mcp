// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace BIMproxy.Server.Tools;

/// <summary>Measures the nesting depth of a JSON value.</summary>
internal static class JsonDepth
{
    /// <summary>Returns the nesting depth: 0 for a scalar, 1 for an object or array of scalars, and so on.</summary>
    /// <param name="element">The value to measure.</param>
    /// <returns>The depth.</returns>
    public static int Of(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                int deepestProperty = 0;
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    int depth = Of(property.Value);
                    if (depth > deepestProperty)
                    {
                        deepestProperty = depth;
                    }
                }

                return deepestProperty + 1;
            case JsonValueKind.Array:
                int deepestItem = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    int depth = Of(item);
                    if (depth > deepestItem)
                    {
                        deepestItem = depth;
                    }
                }

                return deepestItem + 1;
            default:
                return 0;
        }
    }
}
