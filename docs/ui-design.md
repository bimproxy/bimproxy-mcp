# BIMproxy UI design

Status: **current** (2026-12-01). This file describes what the code in `src/BIMproxy.Revit.UI/` does today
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
| `Bn.Border` | `#E5E5E5` | `#3A3A3A` | 1 px separators and outlines |
| `Bn.Track` | `#E5E5E5` | `#3A3A3A` | progress track |
| `Bn.Text` | `#1A1A1A` | `#F3F3F3` | primary text |
| `Bn.Text2` | `#5C5C5C` | `#C5C5C5` | secondary text (≥ 7:1 light) |
| `Bn.Text3` | `#6B6B6B` | `#A6A6A6` | captions, times (≥ 4.5:1 on Bg and Surface) |
| `Bn.Accent` | `#0067C0` | `#4CC2FF` | working states, primary button, focus ring, links |
| `Bn.Ok` | `#0F7B0F` | `#6CCB5F` | ready, completed |
| `Bn.Warn` | `#9D5D00` | `#FCE100` | queued, confirmation needed |
| `Bn.WarnBg` / `Bn.WarnBorder` | `#FFF7E8` / `#F1D7A6` | `#3A3222` / `#5C4A26` | approval card |
| `Bn.Err` | `#C42B1C` | `#FF99A4` | error, stop button, Open level |
| `Bn.AliasBg` / `Bn.AliasText` | `#E5F1FB` / `#003E73` | `#26324D` / `#C9D7FF` | alias chips and privacy notes |
| `Bn.ToastBg` / `Bn.ToastText` | `#1F1F1F` / `#F3F3F3` | `#F3F3F3` / `#1A1A1A` | toast (inverted) |

The theme follows Revit (`UIThemeManager.CurrentTheme`, Revit 2024+, change event `ThemeChanged`): Windows high-contrast mode switches to system colours.

### Typography

`Segoe UI Variable Text` (fallback `Segoe UI`); monospace `Cascadia Mono` (fallback `Consolas`) for aliases and JSON only.
Five sizes: **11** caption (times, labels in capitals with +2 % tracking), **12** secondary, **13** body (default),
**15** section title, **20** page title. Weights: 400, and 600 for titles and the current state only.

### Spacing, shape, motion

- 4 px grid: 4, 8, 12, 16, 20, 24, 32, 40. Panel padding 12–16; row height 40 (compact) / 52 (history).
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
| Menu | Opened and closed by the ribbon button; closes on click outside, Escape or a row click. Header: status dot, client display name, one-line state ("Connected · access on", "Ready, waiting for the AI", "Access paused") and a gear button (opens the BIMproxy window on Settings). Then the AI access switch, rows "Activity and history" and "Settings", and a footer "About" with the version and a bimproxy.com link (opens the browser only on click). |
| Pill | One calm pill at a time, every visible pill has exactly one action (`FeedbackRules.PlanPill`). **Working** (only when the action lasts more than 400 ms): "BIMproxy is working…" (the tool name lives in the window), a 2 px progress line at the bottom of the pill instead of a spinner (indeterminate, determinate when the call reports steps, still under reduced motion) and **See details** (opens the window on Activity). The pill never shows per-tool messages or error texts, only three generic states, each with one **See details** link. **Done**: check, "BIMproxy is done" and **See details** (dismisses the pill and opens that call in History; no Undo in the pill, undo stays in History), 4 s, hover pauses the timer. **Failed** (real errors only): "BIMproxy could not finish" and **See details**, 6 s; an undo conflict is shown as information (info icon, accent tone, never the warning triangle). Pure reads finish silently. Calls the AI adjusts itself and calls that were refused or cancelled never show a pill; they appear in History. A setting "Show the pill" (default on) turns the pill off; approvals still appear. |
| Approval cards | Title, one-line summary, "Requested by <client>", **Refuse** and **Allow**. They stay until answered or expired; at most 3 are visible, then "+N more". An approval that arrives while the menu is open closes the menu. Priority: approval, failure, working, done (`OverlayScheduler` in Core). |
| Connection | No connect or disconnect toast: the connection state lives in the ribbon button badge and in the menu header. |

Test clients and internal calls (such as the `list_documents` the add-in issues itself) are kept in the audit journal
but never appear in the pill, the compact list or Activity.

### Docked pane and BIMproxy window (`BimproxyPanel.xaml`, `Views/`)

The dockable pane is still registered (Revit needs it for layouts) but is **hidden by default** and never opened at
start-up. Its content: header with the title and a gear button, the AI access card with a thin progress bar along its
bottom edge, a short "Recent" list (one line per action), and a small centred toast slot (4 s) used for approvals
answered, the circuit breaker re-armed and AI access turned off. The BIMproxy window (opened from the gear of the menu or
the pane, or a click on a row) holds the pages Activity, History (search, detail tabs "What the AI sees", "Request",
"Raw response"), Approvals, Settings and Status. Its navigation rail starts with the BIMproxy mark (filled padlock
cube, primary text colour) and ends with the **AI connection** switch (same gate as the Status page switch) with one
caption: "Connected", "Ready, waiting for the AI" or "Off"; no error wording there, errors live in Activity.

**Settings page** (grouped rounded lists, a small grey title above each group, one setting per row: label left, control
right). Visible by default, in this order: Privacy (the anonymization card), Approval (ask my permission in the BIMproxy
window), Folders for the AI (one line of explanation, then one row per allowed folder: alias, full path in small grey text,
a "Write allowed" switch and a discreet Remove button; "Add a folder..." at the bottom opens the folder picker and the alias is
derived from the folder name), Window (live view, notifications, pill). Then a collapsed "Advanced settings" row with a
chevron (themed expander, keyboard accessible) holding Safety thresholds, Safety stop for loops and Expert mode. On the first
run, when the user has no allowed folder, BIMproxy adds `Documents\BIMproxy` (alias `BIMproxy`, write allowed) once; the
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

Reusable controls (`Controls/`): `StateBadge`, `ActionRow`, `ApprovalCard`, `AiViewTable`, `Toast`, `Switch`,
`SegmentedControl`, `GroupedList`. Colour is never the only carrier of a state; icon-only buttons have an
`AutomationProperties.Name`.

## 4. States (one set, everywhere)

| State | Icon | Colour | Short label |
|---|---|---|---|
| Disconnected | unplugged | Text3 | Disconnected |
| Ready | circle | Ok | Ready |
| Request received | arrow in | Accent | Request received |
| Queued | clock | Warn | Waiting for Revit |
| Reading | lines | Accent | Reading the model |
| Modifying | pencil | Accent | Modifying |
| Regenerating | circular arrow | Accent | Regenerating |
| Capturing | camera | Accent | Capturing a view |
| Confirmation needed | exclamation circle | Warn | Needs your approval |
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

- Keyboard: Tab order follows reading order; Escape closes the menu; Enter and Escape act on an approval card only when
  it has focus.
- WCAG AA contrast for all text (checked for the token pairs above); visible 2 px `Bn.Accent` focus ring; Windows
  high-contrast mode switches to system colours.
- `AutomationProperties.Name` on every icon-only control.
- Per-monitor DPI; vector icons only.
- UI thread of Revit: updates batched, no synchronous I/O; journal and history queries off the UI thread.

## 6. Texts

English in `Strings.resx`, French in `Strings.fr.resx` (same keys in both, checked by a test), short and concrete:
"Reading the model", not "Processing request". Tool names are shown as is in History details only.

Connection texts are plain and short: "Connected", "Ready, waiting for the AI", "Off" / "Access paused".

## 7. Decisions

- **Colours**: Windows 11 (Fluent) palette, accent Windows blue `#0067C0` (dark `#4CC2FF`).
- **Style**: Apple-like simplicity: grouped lists in rounded cards, a basic switch (40 x 22 track, 16 px thumb, no
  shadow), few borders, generous spacing, plain-language labels.
- **One anonymization mode**: Protected, always; the first group of Settings is one line saying what is replaced.
- **Ribbon**: BIMproxy has its own tab with one panel "AI assistant" and one large button carrying the state badge.
  Revit offers no supported way to add a button to the Quick Access Toolbar or the title bar. In the Family Editor Revit adds its own
  "Family Editor" panel (Load into Project) to every tab, custom tabs included; the API has no way to remove it from our tab (no `RibbonTab`
  type, `RibbonPanel.Visible` only concerns our own panels), so it is accepted.
- **Top-right anchor (maintainer decision, 2026-12-01)**: menu, pill and approvals share one anchor; settings are one click away (gear).
  The former design with an always-open docked panel, an "Answer in Claude Desktop" card and connection toasts is gone.
