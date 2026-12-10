# Folders chosen by the user

Tools that read or write files (family files, later exports) only use folders the user allowed. Nothing else on the
disk is reachable, and the AI never sees a full path.

## Where
Settings window, section "Folders for the AI" (alias, folder with a Browse button, "Allow writing", Remove). The same
data lives in `%LOCALAPPDATA%\BIMproxy\settings.json`:

```json
{
  "files": {
    "allowedFolders": [
      { "alias": "families", "path": "D:\\Libraries\\Revit", "write": false },
      { "alias": "exports", "path": "\\\\server\\share\\BIMproxy", "write": true }
    ]
  }
}
```

- `alias`: 1 to 32 letters, digits, `_` or `-`; unique (case-insensitive). It is the only name the AI sees.
  A folder added in the settings window gets the alias `folder` (`folder2`, ...), not its name, because a folder name can be
  a client or a project name: only a generic name (`exports`, `families`, `pdf`, `checkpoints`, `documents`...) is kept as
  the alias. You can type any alias; the alias reaches the AI as text of class `Technical`, so a known value of the model
  inside it (a project or client name) is replaced by its alias, but a name that is not in Project Information is sent as typed.
- `path`: absolute local path (`C:\...`) or UNC path (`\\server\share\...`). Relative, drive-relative (`C:dir`) and
  device paths (`\\?\`) are refused. A folder that is invalid in the file is ignored, with a log warning.
- `write`: whether tools may write there. Reading is always allowed in an allowed folder. Default false.
- No folder is allowed by default. Paths are file paths for the anonymizer (`DataClass.FilePath`): they are never
  sent to the AI.

## Rules enforced by `AllowedFolders` (Core)
- `Resolve(alias, relativePath, requireWrite, egress)`: the alias must exist (as sent, or in the form the AI received: see `Find`) and (for writes) be writable; the path must be
  relative, without drive or leading slash, without characters invalid in file names, and must stay below the folder
  after normalization (`..` that escapes is refused). Failures use the error code `folder_not_allowed`.
- `ToRelative(fullPath)`: gives the alias and a relative path with `/` separators for responses.
- Link folders (junctions, symbolic links) are not followed when listing.

## Tools
- `list_family_files` (read, toolset `families`): `.rfa` files below an alias, with optional subfolder and name filter.
- `load_family` (write): loads one of them. Overwriting an existing family needs `overwrite: true` and `confirm`.
- `list_export_settings` (read, toolset `export`): DWG/DXF and DGN setups, saved sheet sets, IFC versions, whether the NWC
  exporter is installed, and the allowed folders with their write flag (aliases only).
- `export` (toolset `export`, risk View: it writes files, never the model): `pdf`, `dwg`, `dxf`, `dgn`, `dwf`, `ifc`, `nwc`,
  `fbx`, `gbxml`, `image`, `schedule_csv`, `room_data_csv` into `Resolve(alias, subfolder, requireWrite: true)`.

## How exports write
- Revit writes into a hidden staging folder (`.bimproxy-export-<guid>`) inside the target folder; the files are moved to their
  place once the export is over, and the staging folder is always deleted. A cancelled or failed export leaves nothing.
- Nothing is overwritten without `confirm`: when a file of the same name exists the call is refused (`confirmation_required`)
  and nothing is written. Names that are known in advance are checked before Revit starts working.
- One file per view (dwg, dxf, dgn, fbx, image, non-combined pdf, schedule_csv) is named after the view, with `fileName` as a
  prefix when given. Revit may write extra files (CAD references): they keep Revit's names.
- IFC, DWF and gbXML run in a transaction that is always rolled back; the model is not modified.
- The responses give the alias and relative paths (data class `FilePath`), never full paths. The exported files are written
  for the user as they are in the model: anonymization applies to what the AI receives, not to these files.
- `room_data_csv` is written by BIMproxy (UTF-8 with a byte order mark, CRLF, quoted when needed). Text cells that a
  spreadsheet would run as a formula (`=`, `+`, `-`, `@`) are prefixed with an apostrophe.
