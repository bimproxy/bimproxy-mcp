// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

/// <summary>Names of the failures Revit defines in <c>BuiltInFailures</c>, found once per Revit session by reflection.</summary>
internal static class RevitFailureNames
{
    private static readonly Lazy<FailureNames> Table = new(Build);

    /// <summary>Gets the table of names, keyed by failure GUID.</summary>
    internal static FailureNames Current => Table.Value;

    private static FailureNames Build()
    {
        var entries = new List<KeyValuePair<Guid, string>>();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        foreach (Type group in typeof(BuiltInFailures).GetNestedTypes(BindingFlags.Public).OrderBy(static t => t.Name, StringComparer.Ordinal))
        {
            foreach (PropertyInfo property in group.GetProperties(flags).Where(static p => p.PropertyType == typeof(FailureDefinitionId)).OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                if (property.GetValue(null) is FailureDefinitionId id)
                {
                    entries.Add(new KeyValuePair<Guid, string>(id.Guid, group.Name + "." + property.Name));
                }
            }
        }

        return new FailureNames(entries);
    }
}
