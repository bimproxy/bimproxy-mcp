// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Materials;

/// <summary>Shapes of the inverse operations recorded by <c>manage_materials</c> 'set_appearance' (kept pure so they can be unit-tested).</summary>
public static class AppearanceUndoShapes
{
    /// <summary>Key of the colour operation.</summary>
    public const string KeyColor = "appearance.color";

    /// <summary>Key of the texture operation.</summary>
    public const string KeyTexture = "appearance.texture";

    /// <summary>
    /// Builds the inverse of a texture change: <c>IntValue</c> 1 with the previous path when an image was connected before,
    /// else <c>IntValue</c> 0 and no path (undo then removes the connected image).
    /// </summary>
    /// <param name="elementId">Appearance asset element id.</param>
    /// <param name="uniqueId">Its unique id.</param>
    /// <param name="beforePath">The image path before the change, or null when no image was connected.</param>
    /// <returns>The operation.</returns>
    public static UndoOperation Texture(long elementId, string uniqueId, string? beforePath) =>
        new(
            elementId,
            uniqueId,
            UndoOperationKind.RestoreMaterial,
            ParameterKey: KeyTexture,
            StringValue: beforePath,
            IntValue: beforePath is null ? 0 : 1);

    /// <summary>Builds the inverse of a colour change: the exact stored RGBA doubles.</summary>
    /// <param name="elementId">Appearance asset element id.</param>
    /// <param name="uniqueId">Its unique id.</param>
    /// <param name="rgba">The four stored doubles before the change.</param>
    /// <returns>The operation.</returns>
    public static UndoOperation Color(long elementId, string uniqueId, double[] rgba) =>
        new(elementId, uniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: KeyColor, PointA: rgba);
}
