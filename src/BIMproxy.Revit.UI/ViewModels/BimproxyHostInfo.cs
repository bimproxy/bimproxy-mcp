// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>Immutable host metadata displayed in the BIMproxy panel and expanded Status/Settings pages.</summary>
/// <param name="RevitVersion">Revit version number (e.g. "2027").</param>
/// <param name="BimproxyVersion">BIMproxy add-in version.</param>
/// <param name="PrivacyLevel">Configured privacy level.</param>
/// <param name="IsPersistentAuditJournal">True when using SQLite audit journal; false for in-memory fallback.</param>
/// <param name="MainWindowHandle">Native HWND of Revit's main window (owner of the expanded window).</param>
public sealed record BimproxyHostInfo(
    string RevitVersion,
    string BimproxyVersion,
    PrivacyLevel PrivacyLevel,
    bool IsPersistentAuditJournal,
    IntPtr MainWindowHandle);
