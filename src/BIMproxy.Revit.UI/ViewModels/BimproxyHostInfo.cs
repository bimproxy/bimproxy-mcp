// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>Immutable host metadata displayed in the BIMproxy panel and expanded Status/Settings pages.</summary>
public sealed record BimproxyHostInfo(
    string RevitVersion,
    string BimproxyVersion,
    PrivacyLevel PrivacyLevel,
    bool IsPersistentAuditJournal,
    IntPtr MainWindowHandle);
