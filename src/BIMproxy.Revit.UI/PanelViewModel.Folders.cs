// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

/// <summary>One allowed folder shown in Settings (Folders).</summary>
public sealed class FolderRow
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="alias">Short user name of the folder.</param>
    /// <param name="path">Full path (shown to the user only, never sent to the AI).</param>
    /// <param name="write">Whether tools may write there.</param>
    /// <param name="remove">Removes the folder.</param>
    /// <param name="toggleWrite">Toggles writing.</param>
    public FolderRow(string alias, string path, bool write, ICommand remove, ICommand toggleWrite)
    {
        Alias = alias;
        Path = path;
        Write = write;
        RemoveCommand = remove;
        ToggleWriteCommand = toggleWrite;
    }

    /// <summary>Gets the alias.</summary>
    public string Alias { get; }

    /// <summary>Gets the full path.</summary>
    public string Path { get; }

    /// <summary>Gets a value indicating whether tools may write in the folder.</summary>
    public bool Write { get; }

    /// <summary>Gets the command removing the folder.</summary>
    public ICommand RemoveCommand { get; }

    /// <summary>Gets the command toggling the write permission.</summary>
    public ICommand ToggleWriteCommand { get; }
}

public sealed partial class PanelViewModel
{
    private string? _foldersValidationError;
    private ICommand? _addFolderCommand;

    /// <summary>Gets the allowed folders (family files, exports).</summary>
    public ObservableCollection<FolderRow> Folders { get; } = [];

    /// <summary>Gets the Folders section header.</summary>
    public string SettingsFoldersSection => UiStrings.Get("Settings_FoldersSection");

    /// <summary>Gets the label of the collapsed Advanced settings row.</summary>
    public string SettingsAdvancedSection => UiStrings.Get("Settings_AdvancedSection");

    /// <summary>Gets the Folders section description.</summary>
    public string SettingsFoldersDescription => UiStrings.Get("Settings_FoldersDescription");

    /// <summary>Gets the write checkbox label.</summary>
    public string SettingsFolderWriteLabel => UiStrings.Get("Settings_FolderWriteLabel");

    /// <summary>Gets the Add button label.</summary>
    public string SettingsFolderAddLabel => UiStrings.Get("Settings_FolderAddLabel");

    /// <summary>Gets the Remove button label.</summary>
    public string SettingsFolderRemoveLabel => UiStrings.Get("Settings_FolderRemoveLabel");

    /// <summary>Gets a value indicating whether no folder is allowed yet.</summary>
    public bool HasNoFolders => Folders.Count == 0;

    /// <summary>Gets the text shown when no folder is allowed.</summary>
    public string SettingsFoldersEmpty => UiStrings.Get("Settings_FoldersEmpty");

    /// <summary>Gets the inline validation error of the Folders section, or null.</summary>
    public string? FoldersValidationError
    {
        get => _foldersValidationError;
        private set
        {
            if (!string.Equals(_foldersValidationError, value, System.StringComparison.Ordinal))
            {
                _foldersValidationError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasFoldersValidationError));
            }
        }
    }

    /// <summary>Gets a value indicating whether a Folders validation error is displayed.</summary>
    public bool HasFoldersValidationError => !string.IsNullOrEmpty(_foldersValidationError);

    /// <summary>Gets the command opening the folder picker and adding the chosen folder.</summary>
    public ICommand AddFolderCommand => _addFolderCommand ??= new RelayCommand(BrowseAndAddFolder);

    private void RefreshFolders(FilesSettings files)
    {
        Folders.Clear();
        foreach (AllowedFolder folder in files.Folders)
        {
            AllowedFolder captured = folder;
            Folders.Add(new FolderRow(
                folder.Alias,
                folder.Path,
                folder.Write,
                new RelayCommand(() => RemoveFolder(captured.Alias)),
                new RelayCommand(() => SetFolderWrite(captured.Alias, !captured.Write))));
        }

        OnPropertyChanged(nameof(HasNoFolders));
    }

    private void BrowseAndAddFolder()
    {
        string? directory = PickFolder();
        if (!string.IsNullOrEmpty(directory))
        {
            AddFolder(directory!);
        }
    }

    // The alias comes from the folder name; the folder can be written to by default. The usual validation rules apply.
    private void AddFolder(string path)
    {
        if (_settingsStore is null)
        {
            return;
        }

        List<AllowedFolder> folders = _settingsStore.Current.EffectiveFiles.Folders.ToList();
        string alias = FilesSettings.DeriveAlias(path, folders.Select(f => f.Alias));
        folders.Add(new AllowedFolder(alias, path.Trim(), true));
        if (!FilesSettings.TryCreate(folders, out FilesSettings? validated, out _))
        {
            // For example a protected folder (a drive root, Windows...) or too many folders: it can still be added read-only.
            folders[folders.Count - 1] = new AllowedFolder(alias, path.Trim(), false);
            if (!FilesSettings.TryCreate(folders, out validated, out _))
            {
                FoldersValidationError = UiStrings.Get("Settings_FoldersInvalid");
                return;
            }
        }

        FoldersValidationError = null;
        _ = _settingsStore.UpdateFiles(validated!);
        RefreshFolders(validated!);
    }

    private void RemoveFolder(string alias) =>
        ApplyFolders(_settingsStore?.Current.EffectiveFiles.Folders.Where(f => f.Alias != alias));

    private void SetFolderWrite(string alias, bool write) =>
        ApplyFolders(_settingsStore?.Current.EffectiveFiles.Folders.Select(f => f.Alias == alias ? f with { Write = write } : f));

    private void ApplyFolders(IEnumerable<AllowedFolder>? folders)
    {
        if (_settingsStore is null || folders is null)
        {
            return;
        }

        if (FilesSettings.TryCreate(folders, out FilesSettings? validated, out _))
        {
            FoldersValidationError = null;
            _ = _settingsStore.UpdateFiles(validated!);
            RefreshFolders(validated!);
        }
        else
        {
            // For example a protected folder (a drive root, Windows, Program Files...) switched to Write.
            FoldersValidationError = UiStrings.Get("Settings_FoldersInvalid");
            if (_settingsStore is not null)
            {
                RefreshFolders(_settingsStore.Current.EffectiveFiles);
            }
        }
    }

    // A folder picker without a Windows Forms reference: the file dialog returns the folder of a placeholder file name.
    private static string? PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = UiStrings.Get("Settings_FolderBrowseTitle"),
            ValidateNames = false,
            CheckFileExists = false,
            CheckPathExists = true,
            FileName = UiStrings.Get("Settings_FolderBrowseFileName"),
        };
        if (dialog.ShowDialog() == true)
        {
            return System.IO.Path.GetDirectoryName(dialog.FileName);
        }

        return null;
    }
}
