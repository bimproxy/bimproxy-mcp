// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Enum helpers whose API differs between .NET Framework (Revit 2024) and .NET (Revit 2025 and later).</summary>
internal static class EnumValues
{
    /// <summary>Gets every value of the enum <typeparamref name="TEnum"/>.</summary>
    /// <typeparam name="TEnum">The enum type.</typeparam>
    /// <returns>The values.</returns>
    public static TEnum[] All<TEnum>()
        where TEnum : struct, Enum =>
#if NET
        Enum.GetValues<TEnum>();
#else
        (TEnum[])Enum.GetValues(typeof(TEnum));
#endif
}
