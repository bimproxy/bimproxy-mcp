// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Materials;

/// <summary>Shapes of the inverse operations recorded by <c>manage_materials</c> 'set_appearance'.</summary>
public static class AppearanceUndoShapes
{
    /// <summary>Key of the colour operation.</summary>
    public const string KeyColor = "appearance.color";

    /// <summary>Key of the texture operation.</summary>
    public const string KeyTexture = "appearance.texture";

    /// <summary>Key of the bump map image operation.</summary>
    public const string KeyBump = "appearance.bump";

    /// <summary>Key of the tint operation.</summary>
    public const string KeyTint = "appearance.tint";

    /// <summary>Prefix of the keys of operations on a property chosen by name: the name follows.</summary>
    public const string PropertyPrefix = "appearance.prop:";

    /// <summary>
    /// Builds the inverse of a texture change: <c>IntValue</c> 1 with the previous path when an image was connected
    /// before, else <c>IntValue</c> 0 and no path.
    /// </summary>
    /// <param name="elementId">Appearance asset element id</param>
    /// <param name="uniqueId">Its unique id</param>
    /// <param name="beforePath">The image path before the change, or null when no image was connected</param>
    /// <returns>The operation</returns>
    public static UndoOperation Texture(long elementId, string uniqueId, string? beforePath) =>
        new(
            elementId,
            uniqueId,
            UndoOperationKind.RestoreMaterial,
            ParameterKey: KeyTexture,
            StringValue: beforePath,
            IntValue: beforePath is null ? 0 : 1);

    /// <summary>Builds the inverse of a bump map image change, like <see cref="Texture"/>.</summary>
    public static UndoOperation Bump(long elementId, string uniqueId, string? beforePath) =>
        Texture(elementId, uniqueId, beforePath) with { ParameterKey = KeyBump };

    /// <summary>Builds the inverse of a tint change: the exact stored RGBA doubles and whether the tint was on.</summary>
    public static UndoOperation Tint(long elementId, string uniqueId, double[] rgba, bool wasOn) =>
        new(elementId, uniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: KeyTint, IntValue: wasOn ? 1 : 0, PointA: rgba);

    /// <summary>Builds the inverse of a change of a number, whole number or switch property chosen by name.</summary>
    public static UndoOperation Number(long elementId, string uniqueId, string name, double before) =>
        new(elementId, uniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: PropertyPrefix + name, DoubleValue: before);

    /// <summary>Builds the inverse of a change of a colour property chosen by name: the exact stored RGBA doubles.</summary>
    public static UndoOperation ColorProperty(long elementId, string uniqueId, string name, double[] rgba) =>
        new(elementId, uniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: PropertyPrefix + name, PointA: rgba);

    /// <summary>Builds the inverse of a colour change: the exact stored RGBA doubles.</summary>
    public static UndoOperation Color(long elementId, string uniqueId, double[] rgba) =>
        new(elementId, uniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: KeyColor, PointA: rgba);
}
