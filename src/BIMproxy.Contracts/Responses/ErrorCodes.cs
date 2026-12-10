// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;

namespace BIMproxy.Contracts.Responses;

/// <summary>Stable error codes. Adding a code is compatible; renaming or removing one is a breaking change.</summary>
public static class ErrorCodes
{
    /// <summary>Arguments are missing, malformed or out of range.</summary>
    [Description("Arguments are missing, malformed or out of range.")]
    public const string InvalidArguments = "invalid_arguments";

    /// <summary>
    /// A category or parameter name matched more than one internal identifier; retry with one of the listed ids.
    /// </summary>
    [Description("A category or parameter name matched more than one internal identifier; retry with one of the listed ids.")]
    public const string AmbiguousName = "ambiguous_name";

    /// <summary>The requested tool does not exist or is not enabled.</summary>
    [Description("The requested tool does not exist or is not enabled.")]
    public const string ToolNotFound = "tool_not_found";

    /// <summary>No Revit instance with BIMproxy is running, or it cannot be reached.</summary>
    [Description("No Revit instance with BIMproxy is running, or it cannot be reached.")]
    public const string RevitUnavailable = "revit_unavailable";

    /// <summary>Several Revit instances are running and none was selected.</summary>
    [Description("Several Revit instances are running and none was selected.")]
    public const string RevitInstanceAmbiguous = "revit_instance_ambiguous";

    /// <summary>Revit did not become available in time (modal dialog, running command, edit mode).</summary>
    [Description("Revit did not become available in time (modal dialog, running command, edit mode).")]
    public const string RevitBusy = "revit_busy";

    /// <summary>A Revit modal dialog is open and blocking execution.</summary>
    [Description("A Revit modal dialog is open and blocking execution.")]
    public const string RevitDialogOpen = "revit_dialog_open";

    /// <summary>The target Revit document is currently in an edit mode (sketch, group, in-place family...).</summary>
    [Description("The target Revit document is currently in an edit mode (sketch, group, in-place family...).")]
    public const string RevitEditMode = "revit_edit_mode";

    /// <summary>The target document is read-only and cannot be modified.</summary>
    [Description("The target document is read-only and cannot be modified.")]
    public const string DocumentReadOnly = "document_read_only";

    /// <summary>The target document kind (project vs family) is not supported by this tool.</summary>
    [Description("The target document kind (project vs family) is not supported by this tool.")]
    public const string WrongDocumentKind = "wrong_document_kind";

    /// <summary>The target document is currently synchronizing with the central model.</summary>
    [Description("The target document is currently synchronizing with the central model.")]
    public const string DocumentSynchronizing = "document_synchronizing";

    /// <summary>No document is open in Revit.</summary>
    [Description("No document is open in Revit.")]
    public const string NoDocument = "no_document";

    /// <summary>The requested document is not open.</summary>
    [Description("The requested document is not open.")]
    public const string DocumentNotFound = "document_not_found";

    /// <summary>The command exceeded its time limit.</summary>
    [Description("The command exceeded its time limit.")]
    public const string Timeout = "timeout";

    /// <summary>The command was cancelled by the client or the user.</summary>
    [Description("The command was cancelled by the client or the user.")]
    public const string Cancelled = "cancelled";

    /// <summary>A protocol or contract limit was exceeded (message size, page size).</summary>
    [Description("A protocol or contract limit was exceeded (message size, page size).")]
    public const string LimitExceeded = "limit_exceeded";

    /// <summary>The model changed since the version token supplied by the AI.</summary>
    [Description("The model changed since the version token supplied by the AI.")]
    public const string StaleModelVersion = "stale_model_version";

    /// <summary>The change history does not cover the supplied model version token.</summary>
    [Description("The change history does not cover the supplied model version token.")]
    public const string ChangesUnavailable = "changes_unavailable";

    /// <summary>The same idempotency key was reused with different arguments.</summary>
    [Description("The same idempotency key was reused with different arguments.")]
    public const string IdempotencyConflict = "idempotency_conflict";

    /// <summary>A text written by the AI contains an alias that BIMproxy never issued.</summary>
    [Description("A text written by the AI contains an alias that BIMproxy never issued.")]
    public const string UnknownAlias = "unknown_alias";

    /// <summary>
    /// A grid or element named by a geometric reference does not exist, two grids do not intersect, or a snap found
    /// nothing.
    /// </summary>
    [Description("A grid or element named by a point reference does not exist, two grids do not intersect, or a snap found nothing; the detail lists grid names.")]
    public const string ReferenceNotFound = "reference_not_found";

    /// <summary>AI access is turned off in the BIMproxy panel in Revit.</summary>
    [Description("AI access is turned off in the BIMproxy panel in Revit.")]
    public const string AiAccessOff = "ai_access_off";

    /// <summary>Unexpected failure inside BIMproxy.</summary>
    [Description("Unexpected failure inside BIMproxy. It is a bug: logged with the correlation id.")]
    public const string InternalError = "internal_error";

    /// <summary>The view cannot be captured as an image (schedule, template, browser, unsupported type).</summary>
    [Description("The view cannot be captured as an image (schedule, template, browser, unsupported type).")]
    public const string ViewNotCapturable = "view_not_capturable";

    /// <summary>The image could not be checked for sensitive text (local OCR unavailable), so it was not sent.</summary>
    [Description("The image could not be checked for sensitive text (local OCR unavailable), so it was not sent.")]
    public const string CaptureBlocked = "capture_blocked";

    /// <summary>The request asks for a value that is withheld at the current privacy level.</summary>
    [Description("The request asks for a value that is withheld at the current privacy level.")]
    public const string WithheldByPrivacy = "withheld_by_privacy";

    /// <summary>The operation requires explicit user confirmation before executing.</summary>
    [Description("The operation requires explicit user confirmation before executing.")]
    public const string ConfirmationRequired = "confirmation_required";

    /// <summary>The user declined or cancelled the confirmation prompt.</summary>
    [Description("The user declined or cancelled the confirmation prompt.")]
    public const string ConfirmationDeclined = "confirmation_declined";

    /// <summary>Revit reported a blocking error or unhandled failure while applying a write transaction.</summary>
    [Description("Revit reported a blocking error or unhandled failure while applying a write transaction.")]
    public const string RevitFailure = "revit_failure";

    /// <summary>The action cannot be undone automatically because affected elements changed since or were deleted.</summary>
    [Description("The action cannot be undone automatically because affected elements changed since or were deleted.")]
    public const string UndoConflict = "undo_conflict";

    /// <summary>
    /// The circuit breaker tripped due to repeated identical calls, consecutive failures or abnormal call rate.
    /// </summary>
    [Description("The circuit breaker tripped due to repeated identical calls, consecutive failures or abnormal call rate.")]
    public const string CircuitOpen = "circuit_open";

    /// <summary>
    /// A file or folder is outside the folders the user allowed in BIMproxy settings, or the folder is read-only.
    /// </summary>
    [Description("A file or folder is outside the folders the user allowed in BIMproxy settings, or the folder is read-only.")]
    public const string FolderNotAllowed = "folder_not_allowed";

    /// <summary>Expert mode is off in the BIMproxy settings: only the user can turn it on, in the BIMproxy panel.</summary>
    [Description("Expert mode is off in the BIMproxy settings: only the user can turn it on, in the BIMproxy panel.")]
    public const string ExpertModeOff = "expert_mode_off";

    /// <summary>The user refused the script in the Revit approval dialog, or did not answer in time.</summary>
    [Description("The user refused the script in the Revit approval dialog, or did not answer in time.")]
    public const string UserRefused = "user_refused";

    /// <summary>The script did not compile; the details give the line, column and message of each error.</summary>
    [Description("The script did not compile; the details give the line, column and message of each error. Nothing reached Revit.")]
    public const string ScriptCompileFailed = "script_compile_failed";

    /// <summary>
    /// The script uses an API that the static checks refuse (files, network, programs, native code, BIMproxy itself).
    /// </summary>
    [Description("The script uses an API that the static checks refuse (files, network, programs, native code, BIMproxy itself).")]
    public const string ScriptRefused = "script_refused";

    /// <summary>The script threw an exception in Revit; every change was rolled back.</summary>
    [Description("The script threw an exception in Revit; every change was rolled back.")]
    public const string ScriptFailed = "script_failed";

    /// <summary>The script ran longer than its time limit; every change was rolled back.</summary>
    [Description("The script ran longer than its time limit; every change was rolled back.")]
    public const string ScriptTimeout = "script_timeout";

    /// <summary>
    /// The AI may not register dialog answers: the user did not choose "As the AI decides" in the BIMproxy settings.
    /// </summary>
    [Description("The AI may not register dialog answers: the user did not choose \"As the AI decides\" in the BIMproxy settings.")]
    public const string DialogAnswersOff = "dialog_answers_off";

    /// <summary>
    /// The model changed (or another document answered) between two inner calls of read_chain: nothing is returned,
    /// run the chain again.
    /// </summary>
    [Description("The model changed (or another document answered) between two inner calls of read_chain: nothing is returned, run the chain again.")]
    public const string ModelChangedDuringChain = "model_changed_during_chain";

    /// <summary>
    /// A forEach of execute_batch went over zero rows: the read prefix found nothing, and nothing was changed.
    /// </summary>
    [Description("A forEach of execute_batch went over zero rows: the read prefix found nothing, and nothing was changed.")]
    public const string ChainNoRows = "chain_no_rows";

    /// <summary>
    /// An element is borrowed by another user (or has a newer change in the central model) in a workshared model:
    /// nothing was changed.
    /// </summary>
    [Description("An element is borrowed by another user (or has a newer change in the central model) in a workshared model: nothing was changed.")]
    public const string ElementOwnedByOther = "element_owned_by_other";
}
