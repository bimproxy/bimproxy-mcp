// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Tools.Links;

/// <summary>
/// Reading the elements of a loaded Revit link: the read tools that accept <c>linkInstanceId</c> read the linked model,
/// return its elements in host coordinates and mark each one with the link instance id. Linked models are read-only.
/// </summary>
public static class LinkedElements
{
    /// <summary>Name of the argument and of the response field that carries the link instance id.</summary>
    public const string ArgumentName = "linkInstanceId";

    /// <summary>Description of the argument.</summary>
    public const string ArgumentDescription = "Link instance id from list_links.";
}
