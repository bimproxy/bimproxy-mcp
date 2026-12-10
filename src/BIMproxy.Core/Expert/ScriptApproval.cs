// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Expert;

/// <summary>Codes of the notes the static checks attach to a script: what they allowed only because the user enabled it.</summary>
public static class ScriptNotes
{
    /// <summary>The script uses files, the network or the file functions of Revit (allowed by the user).</summary>
    public const string FilesAndNetwork = "files_and_network";

    /// <summary>The script uses programs, native or dynamic code (allowed by the user).</summary>
    public const string Programs = "programs";

    /// <summary>
    /// Aliases written in a constant position (const field, attribute argument, case label) are not restored: a call
    /// cannot go there.
    /// </summary>
    public const string AliasesInConstants = "aliases_in_constants";
}
