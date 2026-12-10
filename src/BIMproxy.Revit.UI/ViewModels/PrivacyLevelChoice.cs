// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Settings;

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>What a click on a privacy level did.</summary>
public enum PrivacyChoiceOutcome
{
    /// <summary>Nothing changed (the level was already chosen, or the name is not a level).</summary>
    Unchanged,

    /// <summary>The level was written to the settings.</summary>
    Applied,

    /// <summary>Open was clicked: the user must confirm before anything is written.</summary>
    NeedsConfirmation,

    /// <summary>The settings file could not be written; nothing changed.</summary>
    SaveFailed,
}

/// <summary>
/// The rules of the privacy level selector of the Settings page, without WPF so they are unit tested. Protected and Strict are written with one
/// click; Open is written only after <see cref="Confirm"/>, and a click on another level cancels a pending Open. A change applies at the next
/// Revit start: <see cref="Running"/> never changes (ADR 0016). Only the panel creates this object; the AI has no tool for it.
/// </summary>
public sealed class PrivacyLevelChoice
{
    private readonly BimproxySettingsStore? _store;

    /// <summary>Initializes a new instance of the <see cref="PrivacyLevelChoice"/> class.</summary>
    /// <param name="store">The live settings (null before they are attached: the choice then only shows the running level).</param>
    /// <param name="running">The level the running session uses.</param>
    public PrivacyLevelChoice(BimproxySettingsStore? store, PrivacyLevel running)
    {
        _store = store;
        Running = running;
    }

    /// <summary>Gets the level the running session uses.</summary>
    public PrivacyLevel Running { get; }

    /// <summary>Gets the level written in the settings: the one the next Revit start applies.</summary>
    public PrivacyLevel Requested => _store?.RequestedPrivacyLevel ?? Running;

    /// <summary>Gets a value indicating whether the chosen level differs from the one in use.</summary>
    public bool IsChangePending => Requested != Running;

    /// <summary>Gets a value indicating whether Open waits for the user's confirmation.</summary>
    public bool OpenConfirmationPending { get; private set; }

    /// <summary>Chooses a level.</summary>
    /// <param name="name"><c>protected</c>, <c>strict</c> or <c>open</c>.</param>
    /// <returns>What happened.</returns>
    public PrivacyChoiceOutcome Choose(string? name)
    {
        PrivacyLevel? level = name switch
        {
            "protected" => PrivacyLevel.Protected,
            "strict" => PrivacyLevel.Strict,
            "open" => PrivacyLevel.Open,
            _ => null,
        };
        if (level is null)
        {
            return PrivacyChoiceOutcome.Unchanged;
        }

        if (level == PrivacyLevel.Open)
        {
            if (Requested == PrivacyLevel.Open)
            {
                return PrivacyChoiceOutcome.Unchanged;
            }

            OpenConfirmationPending = true;
            return PrivacyChoiceOutcome.NeedsConfirmation;
        }

        OpenConfirmationPending = false;
        return Write(level.Value);
    }

    /// <summary>Confirms Open (only when it waits for the confirmation).</summary>
    /// <returns>What happened.</returns>
    public PrivacyChoiceOutcome Confirm()
    {
        if (!OpenConfirmationPending)
        {
            return PrivacyChoiceOutcome.Unchanged;
        }

        OpenConfirmationPending = false;
        return Write(PrivacyLevel.Open);
    }

    /// <summary>Cancels the Open confirmation: the safe choice, nothing is written.</summary>
    public void Cancel() => OpenConfirmationPending = false;

    private PrivacyChoiceOutcome Write(PrivacyLevel level)
    {
        if (_store is null || level == Requested)
        {
            return PrivacyChoiceOutcome.Unchanged;
        }

        return _store.RequestPrivacyLevel(level) ? PrivacyChoiceOutcome.Applied : PrivacyChoiceOutcome.SaveFailed;
    }
}
