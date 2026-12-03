// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Responses;
using ModelText = BIMproxy.Contracts.Model.ModelText;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Expert.Compatibility;

namespace BIMproxy.Revit.Expert;

/// <summary>What a script did, as seen by the add-in.</summary>
/// <param name="ResultJson">What the script returned with <c>ctx.Return</c>, as JSON, or null.</param>
/// <param name="Logs">Lines written with <c>ctx.Log</c>.</param>
/// <param name="Duration">Time the script took.</param>
/// <param name="WarningsDeleted">Revit warnings dismissed during the script.</param>
/// <param name="ErrorsRolledBack">Transactions rolled back because of a Revit error during the script.</param>
/// <param name="Unloadable">Whether the assembly of the script was unloaded (Revit 2025 and later).</param>
/// <param name="FamilyDocumentsClosed">Family documents the script opened (EditFamily) and left open, closed without saving after the run.</param>
/// <param name="FamilyDocumentsLeftOpen">Family documents the script opened that Revit refused to close.</param>
internal sealed record ScriptRunOutcome(
    string? ResultJson,
    IReadOnlyList<string> Logs,
    TimeSpan Duration,
    int WarningsDeleted,
    int ErrorsRolledBack,
    bool Unloadable,
    int FamilyDocumentsClosed,
    int FamilyDocumentsLeftOpen);

/// <summary>
/// Loads a compiled script and runs it on Revit's main thread (ADR 0027 §2). The call is already inside one <c>TransactionGroup</c> of the write
/// pipeline; the script opens its own transactions. The time limit is a cancellation token the script can observe, plus a check after it returns:
/// a script that never returns cannot be stopped (documented limit).
/// </summary>
internal static class ScriptRunner
{
    private const string ContextTypeName = "ScriptContext";
    private const string WrapperTypeName = "ExpertScript.ScriptMain";
    private const string EntryMethodName = "Execute";
    private const int MaxLogLineLength = 2000;

    /// <summary>Runs a script.</summary>
    /// <param name="app">Revit application.</param>
    /// <param name="document">The document the script works on.</param>
    /// <param name="assembly">The compiled assembly.</param>
    /// <param name="timeout">Time limit.</param>
    /// <param name="maxResultBytes">Maximum size of the returned JSON.</param>
    /// <param name="aliasMap">Alias to real value for ONLY the tokens found in the string literals of the code: a plain dictionary, never an object of BIMproxy.</param>
    /// <param name="filterLeaf">Filters every leaf string of the result as free text (egress), before serialization.</param>
    /// <param name="callToken">Cancellation token of the call (the user can cancel in the panel).</param>
    /// <returns>The outcome.</returns>
    public static ScriptRunOutcome Run(UIApplication app, Document document, byte[] assembly, TimeSpan timeout, int maxResultBytes, IReadOnlyDictionary<string, string> aliasMap, Func<string, string> filterLeaf, CancellationToken callToken)
    {
        using LoadedScript loaded = LoadedScript.Load(assembly);
        Assembly script = loaded.Assembly;

        // A script that refers to BIMproxy was not compiled by BIMproxy: refuse before running any of it.
        foreach (AssemblyName reference in script.GetReferencedAssemblies())
        {
            if (reference.Name is { } name && (name.Equals("BIMproxy", StringComparison.OrdinalIgnoreCase) || name.StartsWith("BIMproxy.", StringComparison.OrdinalIgnoreCase)))
            {
                throw new BimproxyException(
                    ErrorCodes.ScriptRefused,
                    "The script refers to BIMproxy itself and was not run.",
                    "Scripts can only use the Revit API and the .NET framework.");
            }
        }

        Type contextType = script.GetType(ContextTypeName, throwOnError: false)
            ?? throw Internal("The script has no ScriptContext type.");
        MethodInfo entry = FindEntry(script, contextType)
            ?? throw Internal("The script has no Execute(ScriptContext) method.");
        ConstructorInfo constructor = contextType.GetConstructor([typeof(Document), typeof(UIDocument), typeof(CancellationToken)])
            ?? throw Internal("The script context has an unexpected shape.");

        using var timeLimit = new CancellationTokenSource(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(callToken, timeLimit.Token);
        object context = constructor.Invoke([document, ActiveUiDocumentOf(app, document), linked.Token]);

        contextType.GetField("_aliases", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, CopyOf(aliasMap));

        using var failures = new ScriptFailureGuard(app.Application);
        List<Document> openBefore = OpenDocuments(app);
        (int Closed, int LeftOpen) familyDocuments = (0, 0);
        var clock = Stopwatch.StartNew();
        string? json;
        string[] logs;
        try
        {
            object? target = entry.IsStatic ? null : Activator.CreateInstance(entry.DeclaringType!);
            _ = entry.Invoke(target, [context]);

            // What the script returned is read and serialized INSIDE the guarded block (getters of its own types run script code): a failure or a
            // slow getter is a script failure or a timeout, never an internal error.
            bool hasReturned = contextType.GetProperty("HasReturned")!.GetValue(context) is true;
            json = hasReturned
                ? ScriptResultSerializer.Serialize(contextType.GetProperty("ReturnedValue")!.GetValue(context), script, maxResultBytes, filterLeaf)
                : null;
            logs = ((IEnumerable<string>)contextType.GetProperty("Logs")!.GetValue(context)!)
                .Select(line => filterLeaf(line.Length > MaxLogLineLength ? line.Substring(0, MaxLogLineLength) : line))
                .ToArray();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException && timeLimit.IsCancellationRequested)
        {
            throw Timeout(timeout);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException cancelled)
        {
            // The user cancelled the call in the BIMproxy panel.
            throw new OperationCanceledException(cancelled.Message, cancelled, callToken);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw Failed(ex.InnerException);
        }
        catch (BimproxyException)
        {
            throw;
        }
#pragma warning disable CA1031 // Any other failure while the script's own code runs (its getters, its types) is reported as script_failed, with filtered text only.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            throw Failed(ex);
        }
        finally
        {
            // A script may open a family document with EditFamily (a script cannot close it: Document.Close is refused); it must not stay open.
            familyDocuments = CloseFamilyDocumentsOpenedSince(app, openBefore);
        }

        clock.Stop();
        if (timeLimit.IsCancellationRequested || clock.Elapsed > timeout)
        {
            throw Timeout(timeout);
        }

        if (document.IsModifiable)
        {
            throw new BimproxyException(
                ErrorCodes.ScriptFailed,
                "The script ended with a transaction still open. Every change was rolled back.",
                "Commit or roll back every Transaction you start (use 'using' and call Commit()), then retry.");
        }

        return new ScriptRunOutcome(json, logs, clock.Elapsed, failures.WarningsDeleted, failures.ErrorsRolledBack, LoadedScript.IsUnloadable, familyDocuments.Closed, familyDocuments.LeftOpen);
    }

    private static List<Document> OpenDocuments(UIApplication app)
    {
        var documents = new List<Document>();
        foreach (Document open in app.Application.Documents)
        {
            documents.Add(open);
        }

        return documents;
    }

    private static (int Closed, int LeftOpen) CloseFamilyDocumentsOpenedSince(UIApplication app, List<Document> before)
    {
        var opened = new List<Document>();
        foreach (Document candidate in app.Application.Documents)
        {
            if (candidate.IsFamilyDocument && !before.Any(known => known.Equals(candidate)))
            {
                opened.Add(candidate);
            }
        }

        int closed = 0;
        int leftOpen = 0;
        foreach (Document family in opened)
        {
            try
            {
                if (family.Close(false))
                {
                    closed++;
                }
                else
                {
                    leftOpen++;
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                leftOpen++;
            }
        }

        return (closed, leftOpen);
    }

    // A plain dictionary of the framework, filled here: nothing of BIMproxy is shared with the script.
    private static Dictionary<string, string> CopyOf(IReadOnlyDictionary<string, string> map)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in map)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static MethodInfo? FindEntry(Assembly script, Type contextType)
    {
        MethodInfo? generated = script.GetType(WrapperTypeName, throwOnError: false)?.GetMethod(EntryMethodName, BindingFlags.Public | BindingFlags.Static);
        if (generated is not null)
        {
            return generated;
        }

        return script.GetTypes()
            .Where(t => t != contextType && t.IsClass && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .FirstOrDefault(m => string.Equals(m.Name, EntryMethodName, StringComparison.Ordinal)
                && m.GetParameters() is { Length: 1 } parameters
                && parameters[0].ParameterType == contextType);
    }

    // The UIDocument exists only for the document the user is looking at.
    private static UIDocument? ActiveUiDocumentOf(UIApplication app, Document document)
    {
        UIDocument? active = app.ActiveUIDocument;
        return active is not null && string.Equals(DocumentResolver.GetId(active.Document), DocumentResolver.GetId(document), StringComparison.Ordinal)
            ? active
            : null;
    }

    private static BimproxyException Timeout(TimeSpan timeout) =>
        new(
            ErrorCodes.ScriptTimeout,
            "The script ran longer than its time limit of " + ((int)Math.Ceiling(timeout.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture) + " s. Every change was rolled back.",
            "Do less per call, check ctx.Cancellation in long loops (ctx.ThrowIfCancelled()), or raise 'timeoutSeconds' (at most 120).");

    private static BimproxyException Failed(Exception exception) =>
        new(
            ErrorCodes.ScriptFailed,
            "The script threw an exception. Every change was rolled back.",
            "Fix the code and retry. Revit exceptions usually name what was wrong; check the element ids and the transaction use.",
            new Dictionary<string, ModelText>(StringComparer.Ordinal)
            {
                ["exception"] = new ModelText(exception.GetType().FullName ?? exception.GetType().Name, false, DataClass.Technical),

                // Exception text can carry names and local paths of the model: free text, with the local paths masked first.
                ["message"] = new ModelText(EgressFilter.MaskLocalPaths(exception.Message), false, DataClass.FreeText),
            });

    private static BimproxyException Internal(string message) =>
        new(ErrorCodes.InternalError, message, "This is a bug in BIMproxy: the script was not run.");
}
