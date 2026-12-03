// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Privacy;

/// <summary>
/// Data class of an output value. It decides how the egress filter treats the value (docs/adr/0016-anonymization.md).
/// A text whose class is unknown is <see cref="FreeText"/> (the most protective class for free text).
/// </summary>
public enum DataClass
{
    /// <summary>Free text written by people (comments, notes, text parameters, title block contents). Default.</summary>
    FreeText = 0,

    /// <summary>Technical names of model objects (levels, views, types, families). Sent with known sensitive terms aliased.</summary>
    Technical = 1,

    /// <summary>Numbers and geometry. Not text; listed for completeness of the classification.</summary>
    Geometry = 2,

    /// <summary>Project identity: client, project name and number, organization, issuer, status.</summary>
    ProjectIdentity = 3,

    /// <summary>A person: user names, authors, owners, "drawn/checked/approved by".</summary>
    Person = 4,

    /// <summary>A location: address, site name, geographic coordinates.</summary>
    Location = 5,

    /// <summary>A file name or path: model, central model, links, imports, exports, user folders.</summary>
    FilePath = 6,

    /// <summary>
    /// Revit interface text that never carries model data: labels of built-in parameters and names of built-in
    /// categories. Never aliased or masked, so a sensitive value that happens to be a substring of a label is not
    /// substituted inside it.
    /// </summary>
    RevitUi = 7,
}

/// <summary>Anonymization level. <see cref="Protected"/> is the default from installation.</summary>
public enum PrivacyLevel
{
    /// <summary>Everything in Protected, plus: free texts fully masked.</summary>
    Strict = 0,

    /// <summary>Default. Sensitive values replaced by stable typed aliases, everywhere they appear.</summary>
    Protected = 1,

    /// <summary>No anonymization. Only by explicit user choice, never when an enterprise policy forbids it.</summary>
    Open = 2,
}
