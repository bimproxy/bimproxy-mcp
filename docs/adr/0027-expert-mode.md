# ADR 0027: expert mode (free C# scripts and answers to Revit dialogs)

Status: accepted (2026-12-02). Security-sensitive. Updates `docs/security/threat-model.md` (E2, E4, E5).

Amended 2026-12 by ADR 0037 section 3: nothing below is weakened and no symbol is added to or removed from the
static checks. `execute_csharp` gains `input` (a JSON object of at most 256 KB, sealed with the code; its aliases are restored
inside Revit only, like those of the literals); `ScriptContext` gains `Input`, `Metres`, `ToMetres`, `Degrees`, `ToDegrees`;
the result gains `failures` (Revit failures: a warning is kept, an error rolls the transaction back, `onWarning` and
`acceptWarnings` as for every write; their text leaves as free text) and `changes` by category. "Trust until Revit closes" is
given per document: the first script on another document asks again. After a write script, the deletion of more elements the
session did not create than the deletion threshold rolls the group back and answers `confirmation_required`, in both modes.
`input` is data the approval card does not show: a script that only interprets its input is as powerful as its code allows,
and the user judges the code.

## Context
BIMproxy must be able to do anything in Revit when the user wants it. The tools cover the common work, but a real
project always has a request that no tool covers (rename 300 views by a rule, fix a shared parameter on a family type,
read a property no tool exposes) and Revit dialogs that stop every automatic run. The decision: **safe by default,
unlimited by choice**. The user, and only the user, decides how far the AI may go.

## Decision

### 1. The user's switch, in the panel, and nowhere else
Settings, section "Expert mode" (`settings.json`, `expert`):
- scripts: `off` (default), `ask` (each script is shown and waits for Run), `trust` (until Revit closes);
- sub-options, off by default: `allowFilesAndNetwork` ("Allow scripts to write files and use the network"),
  `allowPrograms` ("Allow scripts to start programs");
- Revit dialogs: `never` (default), `rules` ("With my rules"), `ai` ("As the AI decides"), and the user's rules.

No tool, no argument and no MCP message changes any of it. `BimproxySettingsStore.UpdateExpert` has three callers: the
panel view model, the add-in at start, and the Debug-only dev handler used by the integration tests; a repository rule
test (`ExpertRepositoryRulesTests`) fails when any other file calls it. Turning scripts on from Off shows a clear
warning first (scripts read and change everything; their results are anonymized but a script sees real data). Every
change is written to the audit journal (`expert_settings`). "Trust until Revit closes" ends with the session: at the
next start the add-in puts `trust` back to `ask`, and the change is journaled.

### 2. `execute_csharp` (toolset `expert`, risk Script, reached with `run_write_tool`)
Arguments: `code`, `purpose`, `mode` (`read` or `write`), `timeoutSeconds` (1 to 120, default 30), and the standard
`dryRun`, `modelVersion`, `idempotencyKey`. The code is statements (the body of `Execute(ScriptContext ctx)`, with
`Autodesk.Revit.DB`, `Autodesk.Revit.UI`, `System`, `System.Linq` and `System.Collections.Generic` imported) or classes
with `public void Execute(ScriptContext ctx)`. `ScriptContext` has `Document`, `UIDocument`, `Log(string)`,
`Return(object)` and `Cancellation`; its source is generated into every script assembly, so a script never references a
BIMproxy assembly.

**Where each thing happens**
0. **Aliases**: the AI sees aliases (`PROJECT_1`, `PERSON_3`), not real names, and the server never sees a real value (ADR 0016).
   Before compiling, the server walks the syntax tree and wraps each string literal that contains an alias-shaped token in
   `ScriptContext.Restore(...)` with the literal text as written (regular, verbatim, raw); for an interpolated string only its
   text parts are wrapped (`{ScriptContext.Restore("...")}`). Nothing else is touched: identifiers, comments and literals
   without alias stay as they are. `Restore` is generated into the script assembly and reads a plain dictionary that the add-in fills before the run with the
   real values of ONLY the alias tokens of the code's literals that the document's alias table knows (§3 bis); unknown tokens stay as they are. The code
   sent to Revit, shown on the card and stored in the journal is exactly what the AI wrote. A literal in a constant position
   (const field or local, attribute argument, case label, constant pattern, default value, enum member) cannot take a call:
   it is left unchanged and the result carries the note `aliases_in_constants` ("aliases in constant positions are not
   restored"; also shown on the approval card). Columns of compile errors on a line with a wrapped literal can be a few
   characters off.
1. **Server (never the add-in)**: the server reads the user's settings (`Off` is refused first with `expert_mode_off`;
   nothing is compiled), finds the Revit installation of the target year from the modules loaded in the Revit process
   (RevitAPI, RevitAPIUI and the framework Revit really runs on: .NET Framework 4.8 for 2024, .NET 8 for 2025 and 2026,
   .NET 10 for 2027; nothing is shipped), compiles with Roslyn (`Microsoft.CodeAnalysis.CSharp`, the one dependency of
   expert mode, referenced by `BIMproxy.Server` only; a repository rule test forbids any other project), runs the static
   checks on the syntax tree and the semantic model, and only then sends the assembly bytes to Revit. Compile errors and
   refusals come back with line and column of the AI's own code; nothing reaches Revit. `dryRun` stops there.
2. **Seal**: the server signs (HMAC-SHA256, key = the session token of the pipe, known to the server and the add-in only)
   the source, the assembly, the mode and the sub-options the checks ran with. The add-in refuses anything whose seal does
   not verify, so the code shown to the user is the code that runs, an AI cannot smuggle its own assembly through
   `execute_batch` (also refused outright: `execute_csharp` is never a batch step), and a script cannot be checked with
   permissions the user no longer grants.
3. **Add-in**: the live settings are read again (the user may have switched it off a moment ago). In `ask` mode the add-in
   answers `confirmation_required` and the server shows the same non-blocking approval card as every other approval
   (top-right): the purpose written by the AI, who asked, what the checks allowed because of the user's settings, and
   "Show the code" to read the full code (scrollable, monospace) on the card; Enter does not approve a card that has code.
   Revit stays free while the user reads, because the script is not running yet: the server waits for the decision with the
   timeout of every approval (2 minutes), then replays the same call. Only the click of the user issues the single-use grant
   the add-in consumes (`ApprovalStateMachine`), so the AI cannot approve itself. Refuse, no answer in time and a lost
   connection all return `user_refused`. `trust` skips the card but the script is still listed in the activity feed and the
   history with its code. The script then runs on Revit's main thread through the executor, inside the write pipeline of
   ADR 0020: one `TransactionGroup`, assimilated for `write` (one undo entry, named `BIMproxy: execute_csharp #id`), always
   rolled back for `read`.
4. **Loading**: Revit 2025 and later load the assembly in a collectible `AssemblyLoadContext` that resolves nothing by
   itself and is unloaded afterwards. Revit 2024 (.NET Framework) cannot unload an assembly: it stays in memory until
   Revit closes (documented, warned in the response). Before running, the add-in refuses an assembly that refers to a
   BIMproxy assembly.
5. **Time limit**: a cancellation token the script can observe (`ctx.Cancellation`), a check after the script returns
   (`script_timeout`, everything rolled back). A script stuck in a tight loop cannot be killed: Revit stays busy until it
   returns. This is a documented limit, not a bug.
6. **Failure dialogs**: while a script runs, Revit warnings raised by its own transactions are deleted and counted, and a
   transaction with an error is rolled back, so no failure dialog waits for the user (`Application.FailuresProcessing`).
7. **Result**: `ctx.Return` is serialized to JSON by the add-in (primitives, collections, dictionaries, Revit ids and
   points, elements by id, name and category, the script's own types by public members, any other object by
   `ToString()`), at most 1 MB. The JSON and every `ctx.Log` line are `ModelText` of class FreeText: they leave through
   the `EgressFilter` like any response, they are listed in `untrustedFields`, and at Strict the result is masked as a
   whole. Known sensitive values are replaced inside the JSON text; a script that builds a sensitive value from pieces
   can still leak it (see the limits below).
8. **History and audit**: the journal entry of the call keeps the full code, the purpose, the mode, the timeout, the
   approval (`approved-script`, `trusted-script`, `refused-user`), the duration and the response (with the result size);
   the compiled binary is replaced by its size. Undo works like any write: `undo_action` deletes what a script only
   created; when a script modified or deleted existing elements, `undo_action` is unavailable (reason `use_revit_undo`)
   and the single Revit undo entry does it.

### 3. Static checks: an allow-list on symbols
`ScriptStaticChecker` evaluates Roslyn's semantic model, not names in the text. Every referenced symbol (types, members, invoked
methods, constructors, attributes, casts, `typeof`, extension methods) AND the type of every expression (so a `var` or a property
that returns a forbidden type is caught where it appears) must be on the allow-list, or the script is refused with the symbol
named in the error (`'System.Reflection.Assembly' is not allowed in a script (it is not on the allow-list)`).

| Strict (no sub-option) allows | Refused, whatever its name |
|---|---|
| `Autodesk.Revit.DB*` (not `.Events`), `Exceptions`, `Creation`, `ApplicationServices`, `Utility`, `UI.Selection`; of `Autodesk.Revit.UI` only `UIDocument`, `UIApplication`, `TaskDialog` and its enums | other Revit UI types (windows, `RevitCommandId`), every event (subscription outlives the script) |
| `System` primitives and core value types, `String`, `Math`, `Convert`, `DateTime`, `TimeSpan`, `Guid`, `Nullable`, tuples, `Action`/`Func`/`Predicate`, exceptions | `System.Reflection*`; `System.Type` members other than `Name`/`FullName`; `Delegate` and `MulticastDelegate` (`Method`, `Target`, `GetInvocationList`, `DynamicInvoke`, `CreateDelegate`, `GetMethodInfo`), `BeginInvoke`/`EndInvoke`; `StackTrace`, `StackFrame`, `Process`; `Environment`, `AppDomain`, `GC`, `Activator`, `Marshal`, `RuntimeHelpers` |
| `System.Text` (`StringBuilder`), `.Globalization`, `.RegularExpressions`, `.Json` (`Nodes`, `JsonDocument`, `JsonElement`, `Utf8JsonReader`/`Writer` and their options only), `System.Collections*`, `System.Numerics` | `System.Windows*` (WPF, `Application`, `Dispatcher`, `Clipboard`, `DataContext`), `System.Windows.Forms`, `Microsoft.VisualBasic*`, `System.Management*`, `System.Data*`, registry; `JsonSerializer`, `JsonSerializerOptions` and everything under `System.Text.Json.Serialization*` |
| `System.Linq.Enumerable` (and groupings), `CancellationToken` (`IsCancellationRequested`, `ThrowIfCancellationRequested`) | `System.Linq.Expressions`, `Queryable`, `ParallelEnumerable`; `System.Threading` (threads, tasks, mutexes, `CancellationToken.Register`/`WaitHandle`); `dynamic`, `unsafe`, pointers, `DllImport`/`LibraryImport`/`ComImport`/`CoClass` |
| the script's own types, including the generated `ScriptContext` | |

- **"Files and network"** additionally unlocks `System.IO` (`Path` is always allowed), `System.Net*`, `System.Xml*`, and the Revit
  methods that touch files: `Document.Save/SaveAs/SaveToProjectAsImage/Export*/Import`, `ViewSchedule.Export`, `TransmissionData`
  `Write*/Read*`, `Application.OpenDocumentFile/OpenIFCDocument/New*Document`, `UIApplication.OpenAndActivateDocument/PostCommand`, any
  Revit method with a `string` parameter whose name contains path, file, folder, director, uri or url (`LoadFamily(filename)`), and
  the setters of such properties (`SharedParametersFilename`). Nothing else.
- **"Start programs"** unlocks EVERYTHING: no check is made at all. The settings text, the card and the result say it plainly:
  full trust, no guarantee.

**Added to the allow-list after a second security review:**
- **Persistence**: a type of a script may implement or derive only from `ISelectionFilter`, `IFamilyLoadOptions`, `IFailuresPreprocessor`, the
  plain contracts (`IDisposable`, `IComparable`, `IEquatable<T>`, `System.Collections*` interfaces), exceptions and plain objects or records.
  Destructors and static constructors are refused; so is every `Register*`/`Unregister*`/`AddTrigger`/`AddRule`/`AddService` member
  (`Encoding.RegisterProvider`, `UpdaterRegistry`, `ExternalServiceRegistry`, `RegisterFailuresProcessor`...), any Revit type named `*Registry*`,
  static setters of `CultureInfo`, `AppDomain` and `AppContext`. These are lifted ONLY by "Start programs", never by "Files and network".
- **Revit file/network/settings surface as a member allow-list**: on `Application`/`ControlledApplication` only `VersionNumber`, `VersionName`,
  `Language` and `Create` are allowed (`Documents` is refused: cross-document writes), on `UIApplication` only `ActiveUIDocument` and `Application`;
  `ParameterUtils`, `CoordinationModelLinkUtils`, `ModelPathUtils`, `RevitLinkType`, `CADLinkType`, `PrintManager`, `ModelPath`, `ExternalResource*`,
  `ExternalData*` are refused; so is any Revit method with a `ModelPath`, `ExternalResourceReference` or `IDictionary<string,string>` parameter or a
  `string` parameter named like a path, and any member named `Close`, `Print*`, `SubmitPrint`, `*Cloud*`, `Download*`, `*Ini*`, `*LibraryPaths`,
  `OpenSharedParameterFile`, `Sync*`, `Reload*`, `Save*`, `Export*`, `Import*`, `Link*`, `Open*Document*`, `New*Document`, `PostCommand`. "Files and
  network" unlocks this IO subset.
- **File-like properties anywhere**: a settable `string` property whose name contains path, file, folder, director, uri or url on a type outside the
  script is refused wherever it appears (read, write, deconstruction target).
- **TaskDialog**: only the static `TaskDialog.Show` overloads; no instance, no `FooterText`/`MainContent`/hyperlinks.
- **Regex**: constructors and static methods without a `TimeSpan` match timeout are refused (a call whose options argument is a constant that includes
  `RegexOptions.NonBacktracking` and whose timeout, if any, is not `Regex.InfiniteMatchTimeout`, and `Escape`/`Unescape`, are fine): no catastrophic backtracking freezes Revit.
- **Path**: `GetTempFileName`, `GetFullPath`, `GetTempPath`, `GetRelativePath` are refused (files group); `Environment` was never on the list.
- **Invisible characters**: code and purpose containing Unicode Cf or Cc characters (zero-width, bidi U+202A-202E and U+2066-2069, controls other
  than tab, CR, LF) are refused: what the user reads is what runs. The approval card shows the number of lines of code. (Superseded by the third review
  below: the text is read per Unicode scalar and the fillers are listed.)

**Third review (security audit before v0.1, 2026-12-02), added to the allow-list:**
- **JSON is not a reflection engine**: `System.Text.Json` is allowed only as `Nodes`, `JsonDocument`/`JsonElement`/`JsonProperty`/`JsonValueKind`,
  `Utf8JsonReader`/`Utf8JsonWriter` and their options. `JsonSerializer`, `JsonSerializerOptions` and `System.Text.Json.Serialization*` (type info, property
  getters and setters, `JsonObjectCreationHandling`) are refused: through them a script could read `Application.Username`, set
  `SharedParametersFilename`, reach every open document or the loaded add-ins. The generic `JsonValue.Create<T>`, `JsonArray.Add<T>` and the like only take
  strings, numbers, dates, guids and JSON nodes (any other `T` is serialized by reflection).
- **Writes are read from the operation tree**, not from the parent of a name: assignment, compound assignment, `??=`, `++`/`--` and every target of a
  (nested) deconstruction. A write to a property of `System.Globalization` (`CultureInfo.CurrentCulture`, `DefaultThreadCurrentCulture`, and the
  `NumberFormat` of the current culture) is refused wherever it hides; setting a property in the initializer of an object the script just created is fine.
  The checker also walks the operation tree for what the syntax hides: implicit calls (collection initializer `Add`, `Deconstruct`, `foreach` enumerator
  methods, user conversion and operator methods) go through the same member checks as an explicit call.
- **Invisible characters, per Unicode scalar**: a tag character (U+E0000-E007F) is a surrogate pair in UTF-16 and slipped through a per-`char` check, so the
  text is read per scalar. Refused: Cf and Cc (except tab, CR, LF), the tag characters, the fillers U+115F, U+1160, U+3164, U+FFA0, U+2800 (Braille blank),
  U+17B4-17B5, U+034F, the variation selectors (U+FE00-FE0F, U+E0100-E01EF, Mongolian U+180B-180F) and a lone surrogate. An emoji with a variation selector in a
  string is refused too: write the message in plain text.
- **Direct self-recursion is refused in strict** (a method, local function, lambda held by a variable, property accessor or operator that uses itself). The
  rule belongs to "Start programs", not to "Files and network". Mutual recursion (A calls B calls A) and recursion through a delegate that is passed around
  are NOT detected (see the honest limits).
- **UIDocument and Selection are restricted** to `Selection` (`GetElementIds`, `SetElementIds`), `ActiveView` and `ActiveGraphicalView` (read only),
  `ShowElements`, `Document` and `RefreshActiveView`. `PickObject`, `PickObjects`, `PickPoint`, `PickBox`, `PromptFor*`, `PostRequestFor*`, `GetOpenUIViews`,
  `SaveAndClose` and the other members are refused: they block until the user acts or outlive the script.
- **`Document.Close` is always refused in the files group**, with any argument and on any document: a document held in a local (`var d = ctx.Document;
  d.Close(false);`) cannot be told apart from the document of the call by a syntax check. After every run the add-in closes (without saving) any family
  document the script opened with `EditFamily` and left open, and warns (`family_documents_closed`, `family_documents_left_open`).
- **Extensible storage**: reading (`Schema.Lookup`, `Element.GetEntity`, `Entity.Get`) is allowed; writing hidden persistent data into the model
  (`SchemaBuilder`, `FieldBuilder`, `Entity.Set*`, `Entity.Clear`, `Element.SetEntity`, `Element.DeleteEntity`, schema erasure) is in the "files" group.
- **Revit members that write into linked files** (`Document.PublishCoordinates`, `Document.AcquireCoordinates`) join the Revit file list of the files group.

### 3 bis. Self-protection and secrets
- **Never an object of BIMproxy in the script**: aliases are restored with a plain `Dictionary<string,string>` built before the run
  that contains ONLY the alias tokens found in the code's string literals (the server extracts them with Roslyn, the add-in checks
  them against the code and the document's alias table); `ScriptContext.Restore` is generated into the script assembly and reads
  that map. There is no delegate, no callback, no BIMproxy type reachable from the script (and in strict no reflection to look for one).
- **The user's settings cannot be changed by a script, even with "Start programs"**: before the run the add-in snapshots
  `EffectiveExpert`, the approval mode, the allowed folders, the thresholds, the privacy level and the number of pending approvals;
  after the run (also when it failed) it compares; on any difference it puts the values back, writes a `script_tamper` entry in the
  journal and fails the call with `script_refused` (the pipeline rolls the model back). The privacy level is put back too.
- **The `expert` section of `settings.json` is signed** (length-prefixed fields, so no text can be moved between fields; control characters are refused
  in rules; when the key file cannot be written the panel says so and expert mode stays Off): HMAC-SHA256 with a random key stored next to the settings and protected with
  DPAPI for the current Windows user. The signature is `counter.hmac`: the counter is signed, goes up with every new choice, and the last counter is kept
  in a DPAPI-protected file (`expert.counter`) next to the key. A signed section with a lower counter (an older, more permissive section copied back) is
  refused like an unsigned one. Turning expert mode off signs the default content, so the counter advances and an older permissive section cannot come back.
  A counter that cannot be read (file missing, corrupt, DPAPI failure, or a key from before the counter existed) makes every earlier section untrusted
  (Off); the next signature, which only a user action in the panel can trigger, rotates the key (new key, counter restarting at 1, both files replaced
  through temporary files), so no signature made with the old key can be replayed and the user simply turns expert mode on again. A section that is not signed by this installation (hand edit, other computer, script) is read as
  Off with every sub-option off, in the add-in and in the server. It stops edits by anything that cannot use the user's DPAPI key; code
  running as the same user with file access (a script with "Files and network" or "Start programs") can still sign: residual risk.
- **The user's approval is bound to the code**: the card message and the grant carry the SHA-256 of the sealed code; the add-in
  consumes the grant only for that exact hash (and tool, and call).
- **Results through the egress filter before serialization**: every leaf string of the object a script returns (and dictionary keys,
  element names, `ToString()` of foreign objects) and every log line is filtered as FreeText, then the JSON is a `ModelText`;
  exception messages are FreeText with local paths masked. At Strict every string is masked and numbers survive.
- **Read mode is verified**: the rollback of the group must end in `RolledBack`, otherwise the call fails with `revit_failure`
  ("the model may hold changes"). In write mode the group must still be open to be assimilated (otherwise `revit_failure`), and a script with no
  recorded change returns the warning `no_recorded_changes`.
- **The result is read inside the guarded block**: the returned object is serialized (its getters are script code) before the time limit and the
  open-transaction checks; any failure there is `script_failed` or `script_timeout`, with filtered text only. The pending-approval count is no longer part
  of the tamper snapshot (it changes legitimately when the user or another call acts during a long script).

### 4. Answers to Revit dialogs
`Never` keeps the behaviour of ADR 0020 §5 (a dialog during a call: rolled back, `revit_dialog_open`). `With my rules`:
the dialogs that match a rule of the user (dialog id as a whole, or part of the dialog text; `*` is any characters;
Revit gives no dialog title; the first rule wins) are answered with the chosen button (`DialogBoxShowingEventArgs.
OverrideResult`). `As the AI decides` adds the tool `set_dialog_answers`: refused with `dialog_answers_off` unless the
user chose this, it registers answers for the AI's next call that can raise a dialog (write tools, scripts, open and
save), after which they are discarded; the user's rules still apply, and a dialog that matches nothing keeps the safe
default. Every automatic answer is written to the journal (`dialog_answer`) with the dialog id, the button, the source and
the dialog text anonymized with the project's alias table (masked entirely when no project is known, as when opening a
model).

## What the static checks cannot stop (honest list)
They are a guard rail, not a sandbox.
- **"Start programs" is full trust: no guarantee at all.** No check runs; the script can read the files and secrets of the user, sign
  a settings section, call native code and reach any object of the Revit process. Only the user's approval, the self-protection of
  §3 bis (which a determined script can still defeat) and the history remain.
- **Inside the allow-list a script can still do everything the Revit API does**: delete elements, purge, change worksets, unload
  links, change parameters, run `Transaction` code that Revit rejects. Only the approval, the single undo entry and the history limit it.
- **Inside the allow-list, still possible**: a script type can call code that runs while the script runs only; but a regex with `NonBacktracking` or
  a long `for` loop still costs time; a script can fill the model with elements (undoable as one entry).
- **Loops**: a script that never returns blocks Revit; the time limit only rolls back after it returns (documented limit).
- **Memory**: a huge allocation can crash Revit; nothing limits it.
- **An open transaction** left by a script: Revit may refuse the rollback of the group; the call fails with `script_failed`
  (or `revit_failure` in read mode) and the user may have to finish in Revit.
- **Leaks to the AI**: results are anonymized as text, leaf by leaf. A value a script transforms (hash, encoding, one character per
  item) is not recognized as sensitive; what it writes into the model (a text note) is the user's model.
- **Compile-time**: the checks run on the code compiled against the user's own Revit API; another minor version at run time can
  still fail to bind (`script_failed`).
- **Dialog rules**: a broad pattern (`*`) answers every dialog with one button.
- **Aliases**: only exact alias tokens in string literals are restored, at run time; not in constant positions, not when built from
  pieces.
- **Revit 2024** cannot unload a script assembly (it stays until Revit closes).
- **Files-and-network scripts can still sign the settings** (same-user DPAPI), see §3 bis. They can also reset the counter file: the anti-replay stops a
  copy of an old file, not code that runs as the user.
- **A script can send real names to the AI (de-anonymization).** Nothing stops a script from reading the project name, the client, the file path or any other
  real value and returning it in a form the egress filter does not recognize (character codes as numbers, one character per item, a hash, a value rebuilt
  from pieces), from restoring every alias through string literals, or from reading linked documents. This is inherent: a script sees real data, and its
  result goes to the AI. Expert mode in strict (no sub-option) is therefore NOT a privacy boundary. The approval card and the panel must say so plainly.
- **"Files and network" is, in practice, full trust.** A script that may write files can write into the user's Startup folder, install or edit a Revit add-in
  (`.addin` manifests), replace `settings.json` and the counter, or send any file over the network. The option exists so the AI can export and import, but the
  user must read it as "this script runs with all my user rights"; it is not a narrow permission, and it is described like "Start programs" in the panel.
- **Stack overflow**: unbounded recursion overflows the stack, which kills Revit and cannot be caught by any `try`. Direct self-recursion is refused in strict
  (third review), but mutual recursion and recursion through delegates passed around are not detected, and "Start programs" has no check at all. A
  deep but finite recursion can still overflow. Use loops and an explicit stack.
- **Extensible storage and dialog texts**: reading extensible storage is allowed in strict and can expose data other add-ins keep in the model.

## Rejected options
- Compiling in Revit: ships Roslyn into every Revit session (size, load time, conflicts with other add-ins).
- A namespace allow-list instead of a deny-list: the Revit API alone is hundreds of namespaces and types; an allow-list
  would refuse honest scripts all the time and give a false feeling of safety.
- Letting the AI change the settings after a user confirmation in the chat: the chat is the AI's channel; the panel is
  the user's.
- A modal Revit dialog for the approval (first version): it froze the queue while the user read; replaced by the
  approval card.
- A separate process for scripts: it would need the Revit API objects across a boundary; not possible.

## Consequences
- New dependency `Microsoft.CodeAnalysis.CSharp` 4.14.0 in `BIMproxy.Server` (about 15 MB in the package).
- New error codes: `expert_mode_off`, `user_refused`, `script_compile_failed`, `script_refused`, `script_failed`,
  `script_timeout`, `dialog_answers_off`. The earlier empty toolset `script` is replaced by `expert`.
- `describe_capabilities` reports the script permission the user chose (`disabled`, `ask_each_time`,
  `trusted_until_revit_closes`).
