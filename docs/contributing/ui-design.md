# BIMproxy UI design

Status: **current** (2026-12-09). This file describes what the code in `src/BIMproxy.Revit.UI/` does today
(`Overlay/`, `Views/`, `Themes/`, `Resources/`).

## 1. Principles

- **Calm and discreet**: neutral greys that sit with Revit's own UI, one accent blue, no decoration. Nothing opens by
  itself except what needs the user (an approval) or shows an action in progress.
- **One place**: everything BIMproxy shows in the model window appears at the **top-right of the active Revit view**,
  under the BIMproxy ribbon button: the menu flyout, or the floating pill with the approval cards below it. Only one of
  the two stacks is shown at a time.
- **Never steal focus**: the overlay windows are owned by the Revit main window, have no taskbar entry and are not
  activated by a click (`WS_EX_NOACTIVATE`), except the menu, which takes focus when the user opens it.
- **Plain words**: the user sees BIMproxy's own labels and friendly client names ("Claude Desktop", "Claude Code",
  otherwise "AI assistant"), never raw client identifiers, error codes or internal calls.
- **Privacy is visible**: anonymization is always on (Protected); "What the AI sees" in History shows the real value
  next to what was sent.

## 2. Tokens (`ResourceDictionary`, `BIMproxy.Revit.UI/Themes/Tokens.{Light,Dark}.xaml`)

No literal colour, size or duration in views: everything comes from these keys.

### Colours

| Key | Light | Dark | Use |
|---|---|---|---|
| `Bn.Bg` | `#F3F3F3` | `#202020` | panel background |
| `Bn.Surface` | `#FFFFFF` | `#2B2B2B` | cards, inputs, buttons |
| `Bn.Surface2` | `#EBEBEB` | `#3A3A3A` | navigation rail, neutral chips |
| `Bn.Selected` | `#E0E0E0` | `#3A3A3A` | selected row / nav item |
| `Bn.Border` | `#E5E5E5` | `#3A3A3A` | 1 px separators, hairline of what floats (lists, cards over the view) |
| `Bn.Field` | `#EFEFEF` | `#3D3D3D` | fill of inputs and pickers: no outline |
| `Bn.QuietOutline` | none | none | outline of cards and fields, drawn in high contrast only |
| `Bn.ControlBorder` | `#8A8A8A` | `#8C8C8C` | outline of radio marks (≥ 3:1 on Bg and Surface) |
| `Bn.Track` | `#E5E5E5` | `#3A3A3A` | progress track |
| `Bn.Text` | `#1A1A1A` | `#F3F3F3` | primary text |
| `Bn.Text2` | `#5C5C5C` | `#C5C5C5` | secondary text (≥ 7:1 light) |
| `Bn.Text3` | `#6B6B6B` | `#A6A6A6` | captions, times (≥ 4.5:1 on Bg and Surface; never on Surface2 or Selected) |
| `Bn.Accent` | `#0067C0` | `#4CC2FF` | working states, primary button, focus ring, links |
| `Bn.Ok` | `#0F7B0F` | `#6CCB5F` | ready, completed |
| `Bn.Warn` | `#9D5D00` | `#FCE100` | queued, confirmation needed |
| `Bn.WarnBg` / `Bn.WarnBorder` | `#FFF7E8` / `#F1D7A6` | `#3A3222` / `#5C4A26` | approval card |
| `Bn.Err` | `#C42B1C` | `#FF99A4` | error, stop button, Open level |
| `Bn.AliasBg` / `Bn.AliasText` | `#E5F1FB` / `#003E73` | `#26324D` / `#C9D7FF` | alias chips and privacy notes |
| `Bn.ToastBg` / `Bn.ToastText` | `#1F1F1F` / `#F3F3F3` | `#F3F3F3` / `#1A1A1A` | toast (inverted) |

The theme follows Revit (`UIThemeManager.CurrentTheme`, Revit 2024+, change event `ThemeChanged`): Windows high-contrast mode switches to system colours.
A unit test (`ThemeContrastTests`) recomputes the contrast of the pairs the views use from the theme files, and checks that
the three themes define the same brushes.

### Typography

`Segoe UI Variable Text` (fallback `Segoe UI`); monospace `Cascadia Mono` (fallback `Consolas`) for aliases and JSON only.
Five sizes: **11** caption (times), **12** secondary (second line of a row, group titles, explanations under a group),
**13** body (default, every row label), **14** section title, **18** page title. Weights: 400, and 600 for titles and
the current state only: a row label is never bold.

### Spacing, shape, motion

- 4 px grid: 4, 8, 12, 16, 20, 24, 32, 40. Panel padding 12–16; page padding 24. Row height 40 (one line) / 56 (two
  lines) / 48 (history). The content of a page of the window is at most 640 px wide, aligned left.
- Radii: 4 (chips), 8 (buttons, inputs, nav items), 12 (cards and grouped lists), full (switches, pills). 1 px borders; no shadows in the panel,
  one soft shadow (`0 8 24 #0000001F`) for the floating expanded window only.
- Durations 150 ms (hover, press), 200 ms (expand, collapse, toast), 250 ms (mode switch); ease-out cubic.
  Ring spin 1.2 s linear; pulse 1.6 s. **Reduced motion** (Windows "Show animations" off): no spin, no pulse, a static
  icon, instant transitions.
- Touch and click targets ≥ 28 px high in the panel (Revit density), icon-only buttons 28 × 28 with a 44 px hit area
  where space allows.

### Icons

One open-licence stroke set compatible with Apache-2.0 (Fluent UI System Icons, MIT), 16 and 20 px, 1.5 px stroke, as
`Geometry` resources. Never Apple fonts or SF Symbols. The BIMproxy mark is the padlock cube: a single **filled** path
(`Icon.BimproxyMark`, 120 x 120 source box, non-zero fill) drawn with the primary text brush (black on light, white on
dark) and stretched to its content bounds, so the empty margin is cropped (`VectorIcon.IsFilled`). The ribbon button
renders it the same way at 16 and 32 px (`RibbonIconRenderer`) with the state dot on top. No word mark.

## 3. Components

### Overlay (top-right of the active view, `Overlay/`)

| Part | Behaviour |
|---|---|
| Anchor | Top-right of the drawing area of the active view, inset 12 px, read on the Revit main thread through an `ExternalEvent` (re-read every 500 ms while something is shown, and on view activation). Nothing is shown at the main window place first: while a requested reading has not arrived (up to 2 s) the overlay stays hidden or does not move, so there is no visible jump (`OverlayPlacement.Decide`). Only when no reading arrived within 2 s (Revit busy, modal dialog) it falls back to the top-right of the Revit main window below the ribbon. A window is positioned before it is shown. Hidden when Revit is minimized. Per-monitor DPI. |
| Window | Borderless WPF window owned by Revit's main window, max width 320, radius 14, hairline border, theme tokens. 150 ms fade plus 6 px slide, none when the system disables client-area animations. |
| Menu | Opened and closed by the ribbon button; closes on click outside, Escape or a row click. Header: status dot, client display name, one-line state ("Connected · access on", "Waiting for the AI", "Access off") and, at the right, the privacy level in use with its shield (a quiet button that opens the BIMproxy window on Settings). When the safety stop has paused the AI, a band says so with a **Resume** button. Then the notice of a new version when there is one, the AI access switch, the rows "Status", "History" and "Settings" (the three pages of the window), and a one-line footer with the version and a bimproxy.com link (opens the browser only on click). |
| Pill | One pill at a time, three states, no setting (ADR 0032, `OverlayScheduler`, `PendingPillText`). **Working** (after 400 ms): "BIMproxy is working…", a thin progress line instead of a spinner, no button; while Undo all runs: "Undoing…", no button. **Pending** (the set of the AI's changes in the active document is not empty and the AI is not acting): "1 AI change" / "{0} AI changes", **Undo all** (plain) then **Keep** (accented, right); it stays until the user chooses, and the count is a link that shows the elements in the view when the live view is on. **Attention**: a failure ("Couldn't finish" and **See details**, 6 s, hover pauses, then back to Pending), a set that cannot be undone together ("Undo with Ctrl+Z", long sentence in the tooltip, and **Keep**, for as long as the set exists) or a refused Undo all ("Changed since — nothing undone", long sentence in the tooltip, and **Keep**, until the set changes). Priority: approval, failure, working, then Pending or the blocked sentence. A write that succeeds shows nothing by itself and a read finishes silently; there is no "done" pill and no "Show the pill" setting. French: "1 modif.", "{0} modif.", "Échec de l'opération", "Garder", "Tout annuler", "Annulation…". Only the keys `Overlay_Pending_*`, `Overlay_Keep*`, `Overlay_UndoAll*`, `Overlay_UndoingAll`, `Overlay_Blocked`, `Overlay_UndoRefused` and the existing `Overlay_Working`, `Overlay_Failed`, `Overlay_SeeDetails` are used. |
| Approval cards | Title, one-line summary, "Requested by <client>", **Refuse** and **Allow**. They stay until answered or expired; at most 3 are visible, then "+N more". An approval that arrives while the menu is open closes the menu. Priority: approval, failure, working, then the pending set (`OverlayScheduler` in Core). |
| Connection | No connect or disconnect toast: the connection state lives in the ribbon button badge and in the menu header. |

Test clients and internal calls (such as the `list_documents` the add-in issues itself) are kept in the audit journal
but never appear in the pill, the compact list or the Recent list of Status.

### Docked pane and BIMproxy window (`BimproxyPanel.xaml`, `Views/`)

The dockable pane is still registered (Revit needs it for layouts) but is **hidden by default** and never opened at
start-up. Its content: header with the title and a gear button, the AI access card with a thin progress bar along its
bottom edge, a short "Recent" list (one line per action) with a "See all" link to History, and a small centred toast
slot.

The BIMproxy window (opened from the menu or the pane, or a click on a row) has **three pages**: Status, History and
Settings. It opens on Status the first time; a preferences file that names a page of an older version opens Status too.
Its navigation rail starts with the BIMproxy mark (filled padlock cube, primary text colour), lists the three pages
(regular weight, the selected one semibold with the accent bar; Status carries the count of what waits for the user)
and ends with the **AI access** switch, the only one of the window, with one caption in the second text level:
"Connected", "Waiting for the AI" or "Off"; no error wording there, errors live on Status and in History.

**Status page** (`Views/StatusPage.xaml`): one column of grouped lists, 640 px at most, in this order. A warning card
when the safety stop has paused the AI (what happened, when it resumes, **Resume**). "Needs you" with the approval card
when an action waits for an answer. "Now" with the action in progress. Connection (AI client, session state).
Protection (the privacy level in use with its shield, the approval mode, the audit journal, and the script mode only
when scripts are on; privacy, approval and scripts open the matching place in Settings). Recent (the last actions, one
line each, then "See all" to History). Environment (versions). Nothing on this page is a setting.

**History page**: master-detail. The list (search box, day groups, one row per call: plain label in regular weight,
tool and duration in small grey text, time at the right). The detail: plain label, date, the facts of the call as
label and value lines (tool, client, duration, decision, error code when there is one) and the tabs "What the AI
sees", "Request", "Raw response" as a segmented control.

**Confirmations**: a short dark toast (4 s) at the bottom of the page, in the window and in the pane, for approvals
answered, the safety stop resumed and AI access turned off. Never for an error. There is no setting to hide them.

**Settings page** (`Views/SettingsPage.xaml`): grouped rounded lists. A group is a small grey title, one card of rows and,
when needed, one line of explanation under the card. A row is one line: label left (regular weight), one control right;
a second line in small grey text only when the label alone is not enough. Groups, in this order: Privacy (three choice
rows Protected, Strict, Open with what each one does; under the card, the level in use and when a change applies; Open
asks for a confirmation in a warning card whose default button keeps the protection), Approval (the master switch, the
three kinds of actions when it is on, and next to "Delete" and "Change" the number from which a card appears; without
cards, one line under the group gives these numbers), Folders for the
AI (one row per allowed folder: alias, full path in small grey text, a "Write" switch and a Remove icon button; "Add a
folder..." at the bottom opens the folder picker and the alias is derived from the folder name), Display (live view),
Updates (the switch, the installed version with its action, and under the card what is sent and to
whom), then "Advanced": "Expert mode" that shows the script mode in force, and "Automatic pause".

**Sub-pages of Settings.** "Automatic pause" (the safety stop for loops, as number fields) and "Expert
mode" open in place of the main list, with a back row at the top that names the page it returns to. Escape and Alt+Left
go back (while a confirmation card is open, Escape answers the card). Leaving Settings for another page forgets the
sub-page: Settings always opens on its main list. The keyboard focus follows: it lands on the back row when a sub-page
opens, and on the row that opened it when it closes.

**Expert mode page** (`Views/ExpertSettingsSection.xaml`, ADR 0027): one sentence of introduction, then four groups.
Scripts (three choice rows: Off, Ask each time, Trust until Revit closes; the warning card of the step being confirmed
and the "could not sign" card sit in the group). Script permissions, only while scripts are on (two switches with
their full label and explanation; the confirmation card sits in the group). Revit dialogs (three choice rows: Never,
With my rules, As the AI decides). Dialog rules, only when answers are on (one row per rule: the dialog id or text,
the answer chosen in a picker of the twelve known buttons, a Remove icon button; then "Add a rule"). Every warning
keeps its text and its number of steps. In a warning card the safe answer comes first, is the default button and is
also the cancel button: Enter and Escape both change nothing.

**Controls of the settings rows** (`Controls/`, styles in `Themes/Controls.xaml`):

| Control | Use |
|---|---|
| `SettingsGroup` | title, card, explanation under the card |
| `SettingRow` | label, optional second line, one control at the right; `IsLocked` shows a lock and keeps the row focusable when the organization manages the setting |
| `Bn.Picker` (combo box) | one value among a known list that is too long for choice rows (the answer of a dialog rule): field of 28 px, list under it with a check on the selected value |
| `ChoiceRow` | one choice among a few, with a radio mark; the selection comes from the view model only, so a choice that needs a confirmation stays on the previous value; a group of choice rows is one tab stop and the arrow keys move inside it |
| `NavRow` | a row that is a button: opens a sub-page (value in force and chevron at the right) or starts an action (accent label) |
| number field (`Bn.NumberInput`) | right aligned, outlined with `Bn.ControlBorder`; Up and Down step by 1, Page Up and Page Down by 10; red outline while the value is refused |

Only the switch of a row toggles it: a click elsewhere on the row does nothing, so a safety setting never changes by
accident. The hover of a row that is a button is a rounded area inside the card.

On the first run, when the user has no allowed folder, BIMproxy adds `Documents\BIMproxy` (alias `BIMproxy`, write allowed) once; the
`defaultFolderOffered` flag of `settings.json` keeps it from coming back after the user removes it. Every control of the window
(check boxes, text boxes, expanders, lists) takes its colours from the tokens; no control keeps the system look.

**History rows** say what happened in words: the second line is `tool · plain reason` for every non-success call
("Cancelled" or "Refused" for calls stopped by a rule or a choice, "Retried by the AI" for requests the AI adjusted, the
friendly error label for real errors). The icon keeps its meaning (grey cross, grey circle, red triangle, info circle for
an undo conflict) and its tooltip repeats the reason. The raw error code shows only in the details pane. Undo messages are
neutral ("This action can no longer be undone from BIMproxy."); the details of an undo conflict add "Revit's own Undo
(Ctrl+Z) still works if needed." Size, position and mode are saved per user in
`%LOCALAPPDATA%\BIMproxy\ui.json`.

**History detail**: one **Undo this action** button (primary, accent) in the header of the selected call, next to its state badge. It is always
there and is disabled (grey, themed) when BIMproxy cannot undo that call: reads, calls that changed nothing, deletions and calls already undone.

Reusable controls (`Controls/`): `StateBadge`, `ActionRow`, `ApprovalCard`, `AiViewTable`, `Toast`, `AccessSwitch`,
`SettingsGroup`, `SettingRow`, `ChoiceRow`, `NavRow`. Colour is never the only carrier of a state; icon-only buttons have an
`AutomationProperties.Name`.

## 4. States (one set, everywhere)

| State | Icon | Colour | Short label |
|---|---|---|---|
| Disconnected | unplugged | Text3 | Disconnected |
| Ready | circle | Ok | Ready |
| Request received | arrow in | Accent | Request received |
| Queued | clock | Warn | Waiting for Revit |
| Reading | lines | Accent | Reading the model |
| Modifying | pencil | Accent | Modifying the model |
| Regenerating | circular arrow | Accent | Regenerating the model |
| Capturing | camera | Accent | Capturing a view |
| Confirmation needed | exclamation circle | Warn | Needs your permission |
| Completed | check | Ok | Completed · 38 ms |
| Cancelled / declined | cross | Text3 | Cancelled |
| Error | triangle | Err | Error |

Mapping from `ActivityState`: Received → Request received, Queued and WaitingForRevit (with its cause) → Queued,
Reading → Reading, Completed, Cancelled, Failed → Error. Modifying, Regenerating, Capturing and Confirmation arrive with
the write tools.

**Ribbon button**: the BIMproxy button (it toggles the menu) carries a 12 px badge at its bottom right: none when Disconnected, Ok when
Ready, Accent while working, Warn when the user is needed, Err after an error until opened. Tooltip = state label +
privacy level.

## 5. Accessibility and performance

- Keyboard: Tab order follows reading order (the rail, its switch, then the page from top to bottom). A group of
  choice rows and the detail tabs are one tab stop each: the arrow keys move inside. Escape closes the menu; Escape or
  Alt+Left leaves a sub-page of Settings. Enter and Escape act on an approval card only when it has focus. In a
  warning card that asks a question, Enter and Escape both give the safe answer.
- Names: every control a user can act on has a name for screen readers (its visible text, or
  `AutomationProperties.Name`): a switch is named by its row, an icon button names its object ("Remove Exports"), a
  second line or a tooltip is also the help text. A selected choice row says "selected" and exposes the selection
  pattern. Checked by `AccessibilityRulesTests`.
- Structure: page titles are headings of level 1, group titles of level 2 (`controls:Heading.Level`; on Revit 2024
  the level is set when the platform offers it).
- Live regions: assertive for approval cards, the questions of the privacy and expert warnings and the "could not
  sign" card; polite for notices, validation texts, the pill and the toast.
- WCAG AA contrast for all text (checked for the token pairs above by `ThemeContrastTests`); visible 2 px `Bn.Accent`
  focus ring for the keyboard, never after a click (`FocusRing`); Windows high-contrast mode switches to system colours.
- Per-monitor DPI; vector icons only.
- UI thread of Revit: updates batched, no synchronous I/O; journal and history queries off the UI thread.

## 6. Texts

English in `Strings.resx`, French in `Strings.fr.resx` (same keys in both, checked by a test), short and concrete:
"Reading the model", not "Processing request". Tool names are shown as is in History details only.

Connection texts are plain and short: "Connected", "Waiting for the AI", "Off" / "Access off".

## 7. Decisions

- **Colours**: Windows 11 (Fluent) palette, accent Windows blue `#0067C0` (dark `#4CC2FF`).
- **Style**: Apple-like simplicity: grouped lists in rounded cards, a basic switch (40 x 22 track, 16 px thumb, no
  shadow), few borders, generous spacing, plain-language labels.
- **One anonymization mode**: Protected, always; the first group of Settings is one line saying what is replaced.
- **Ribbon**: BIMproxy has its own tab with one panel "AI assistant" and one large button carrying the state badge.
  Revit offers no supported way to add a button to the Quick Access Toolbar or the title bar. In the Family Editor Revit adds its own
  "Family Editor" panel (Load into Project) to every tab, custom tabs included; the API has no way to remove it from the BIMproxy tab (no
  `RibbonTab` type, `RibbonPanel.Visible` only concerns the add-in's own panels), so it is accepted.
- **Three pages**: the window has Status, History and Settings. What waits for the user and the action in progress are
  at the top of Status, with the approval count on its rail item. There is no notifications switch: confirmations are
  short, rare and always shown.
- **Top-right anchor (maintainer decision, 2026-12-01)**: menu, pill and approvals share one anchor; settings are one click away (the privacy level of the menu header, or the Settings row).
  The former design with an always-open docked panel, an "Answer in Claude Desktop" card and connection toasts is gone.
