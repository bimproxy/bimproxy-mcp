// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>
/// The language of the panel: English until the user chooses another one in the menu at the foot of the left rail. The
/// choice is saved in <c>ui.json</c>, applies at once (every text is read again) and wins over the language of Revit and Windows.
/// </summary>
public sealed partial class PanelViewModel
{
    private static readonly LanguageChoice[] Languages = BuildLanguages();

    /// <summary>Gets the languages of the menu, each named in its own language.</summary>
    public IReadOnlyList<LanguageChoice> LanguageChoices => Languages;

    /// <summary>Gets the code (<c>en</c> or <c>fr</c>) of the language the panel shows.</summary>
    public string LanguageCode => UiLanguage.Normalize(_preferences.Language);

    /// <summary>Gets the accessible name of the language menu.</summary>
    public string LanguagePickerAutomation => UiStrings.Get("Language_PickerAutomation");

    /// <summary>Gets or sets the language shown; setting it applies it at once and saves it.</summary>
    public LanguageChoice SelectedLanguage
    {
        get => Languages[LanguageCode == UiLanguage.French ? 1 : 0];
        set
        {
            if (value is not null)
            {
                SetLanguage(value.Code);
            }
        }
    }

    /// <summary>Puts the saved language in force (called once, before any text is read).</summary>
    private void ApplyStartLanguage() =>
        UiStrings.Culture = CultureInfo.GetCultureInfo(UiLanguage.Normalize(_preferences.Language));

    /// <summary>Switches the panel to a language: saves the choice, then makes every text read again.</summary>
    private void SetLanguage(string code)
    {
        string normalized = UiLanguage.Normalize(code);
        if (string.Equals(normalized, LanguageCode, System.StringComparison.Ordinal))
        {
            return;
        }

        _preferences = _preferences with { Language = normalized };
        _ = _preferences.TrySave(_preferencesPath);
        UiStrings.Culture = CultureInfo.GetCultureInfo(normalized);

        // An empty name tells every binding that all the properties changed: each text asks UiStrings again.
        OnPropertyChanged(string.Empty);

        // Rows built from texts (activity, history, folders, reports) are rebuilt in the new language.
        RebuildActivityLists();
        RebuildHistoryItems();
        if (_settingsStore is not null)
        {
            RefreshFolders(_settingsStore.Current.EffectiveFiles);
        }

        _shownReportRows = null;
        ApplyReports();
        NotifyHeadlineAndRibbon();
    }

    private static LanguageChoice[] BuildLanguages()
    {
        var list = new List<LanguageChoice>();
        foreach (string code in UiLanguage.Supported)
        {
            list.Add(new LanguageChoice(code, UiLanguage.NativeName(code)));
        }

        return list.ToArray();
    }
}
