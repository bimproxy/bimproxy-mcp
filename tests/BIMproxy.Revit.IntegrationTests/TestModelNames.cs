// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Names stored inside the generated test models (tests/models/*.rvt, written by the dev generator of the add-in). They are
/// fixture values: every test refers to these constants, so a renamed fixture is changed in one place.
/// </summary>
internal static class TestModelNames
{
    public const string Level00 = "BIMproxy L00";
    public const string Level01 = "BIMproxy L01";
    public const string Level02 = "BIMproxy L02";
    public const string LevelRoof = "BIMproxy Roof";
    public const string SharedTag = "BIMproxy Shared Tag";
    public const string Wall1Comment = "BIMproxy Wall 1 note";
    public const string Wall2Comment = "BIMproxy Wall 2 note";
}
