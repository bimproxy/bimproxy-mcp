// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Expert;
using BIMproxy.Server.Expert;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>
/// The allow-list of ADR 0027 §3, evaluated on symbols: everything outside it is refused in strict mode with the symbol named (every bypass of the security
/// review is a case here), "files and network" lifts only its group, and "start programs" lifts everything.
/// </summary>
public sealed class ScriptStaticCheckerTests
{
    private static readonly ScriptPolicy Files = new(AllowFilesAndNetwork: true, AllowPrograms: false);
    private static readonly ScriptPolicy Programs = new(AllowFilesAndNetwork: false, AllowPrograms: true);

    public static TheoryData<string, string> FilesAndNetworkCode() => new()
    {
        { "io-file", "System.IO.File.ReadAllText(\"x.txt\");" },
        { "io-directory", "var names = System.IO.Directory.GetFiles(\"c:\\\\\");" },
        { "io-stream", "using (var reader = new System.IO.StreamReader(\"x.txt\")) { reader.ReadToEnd(); }" },
        { "io-subnamespace", "var zip = typeof(System.IO.Compression.ZipFile);" },
        { "net-webclient", "var client = new System.Net.WebClient();" },
        { "net-http", "var client = new System.Net.Http.HttpClient();" },
        { "net-sockets", "var client = new System.Net.Sockets.TcpClient();" },
        { "xml-file", "var document = System.Xml.Linq.XDocument.Load(\"x.xml\");" },
        { "revit-saveas", "ctx.Document.SaveAs(\"x.rvt\");" },
        { "revit-save", "ctx.Document.Save();" },
        { "revit-export", "ctx.Document.Export(\"c:\\\\x\", \"name\", new List<ElementId>(), new DWGExportOptions());" },
        { "revit-open", "ctx.Document.Application.OpenDocumentFile(\"x.rvt\");" },
        { "revit-load-family", "Family family; ctx.Document.LoadFamily(\"x.rfa\", out family);" },
        { "revit-file-name-parameter", "ctx.Document.Application.SharedParametersFilename = \"x.txt\";" },
        { "revit-file-name-read", "var f = ctx.Document.Application.SharedParametersFilename;" },
        { "file-property-read", "var o = new ImageExportOptions(); var f = o.FilePath;" },
        { "file-property-deconstruction", "var o = new ImageExportOptions(); string t; (o.FilePath, t) = (\"a\", \"b\");" },
        { "revit-open-shared-parameter-file", "var d = ctx.Document.Application.OpenSharedParameterFile();" },
        { "revit-library-paths", "var p = ctx.Document.Application.GetLibraryPaths();" },
        { "revit-print-manager", "var p = ctx.Document.PrintManager;" },
        { "revit-close", "ctx.Document.Close(false);" },
        { "revit-model-path-utils", "var m = ModelPathUtils.ConvertUserVisiblePathToModelPath(\"x\");" },
        { "revit-link-type", "var t = typeof(RevitLinkType);" },
        { "revit-cad-link-type", "var t = typeof(CADLinkType);" },
        { "revit-external-resource", "var t = typeof(ExternalResourceReference);" },
        { "revit-parameter-utils", "var t = typeof(ParameterUtils);" },
        { "revit-application-other-member", "var f = ctx.Document.Application.CurrentUsersDataFolderPath;" },
        { "path-temp-file", "var f = System.IO.Path.GetTempFileName();" },
        { "path-full-path", "var f = System.IO.Path.GetFullPath(\"x\");" },
        { "path-temp-path", "var f = System.IO.Path.GetTempPath();" },
        { "revit-publish-coordinates", "ctx.Document.PublishCoordinates(null);" },
        { "revit-acquire-coordinates", "ctx.Document.AcquireCoordinates(null);" },
        { "revit-enable-worksharing", "ctx.Document.EnableWorksharing(\"Shared Levels and Grids\", \"Workset1\");" },
        { "revit-close-call-document-through-uidocument", "ctx.UIDocument.Document.Close(false);" },
        { "revit-close-through-a-local-alias", "var d = ctx.Document; d.Close(false);" },
        { "revit-close-family-document-without-save", "var f = new FilteredElementCollector(ctx.Document).OfClass(typeof(Family)).FirstElement() as Family; var fd = ctx.Document.EditFamily(f); fd.Close(false);" },
        { "revit-close-family-document-with-save", "var fd = ctx.Document.EditFamily(null); fd.Close(true);" },
        { "revit-close-family-document-default-save", "var fd = ctx.Document.EditFamily(null); fd.Close();" },
        { "storage-schema-builder", "var b = new Autodesk.Revit.DB.ExtensibleStorage.SchemaBuilder(System.Guid.NewGuid());" },
        { "storage-entity-set", "var s = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(System.Guid.NewGuid()); var e = new Autodesk.Revit.DB.ExtensibleStorage.Entity(s); e.Set(\"a\", 1);" },
        { "storage-element-setentity", "var s = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(System.Guid.NewGuid()); ctx.Document.ProjectInformation.SetEntity(new Autodesk.Revit.DB.ExtensibleStorage.Entity(s));" },
        { "storage-element-deleteentity", "var s = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(System.Guid.NewGuid()); ctx.Document.ProjectInformation.DeleteEntity(s);" },
    };

    // Each of these must be refused in strict mode and by "files and network" too: only "start programs" lifts them.
    public static TheoryData<string, string> BypassCode() => new()
    {
        { "type-assembly", "var a = typeof(string).Assembly;" },
        { "gettype-assembly", "var a = ctx.GetType().Assembly;" },
        { "type-getmethod", "var m = typeof(string).GetMethod(\"Trim\");" },
        { "type-getproperty-restorefunc", "var p = ctx.GetType().GetProperty(\"RestoreFunc\");" },
        { "type-getfield-aliases", "var f = typeof(ScriptContext).GetField(\"_aliases\", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);" },
        { "type-gettype-by-name", "var t = System.Type.GetType(\"System.String\");" },
        { "activator", "var o = System.Activator.CreateInstance(typeof(object));" },
        { "assembly-load", "var a = System.Reflection.Assembly.Load(\"System.Xml\");" },
        { "assembly-executing", "var a = System.Reflection.Assembly.GetExecutingAssembly();" },
        { "binding-flags", "var x = System.Reflection.BindingFlags.NonPublic;" },
        { "exception-targetsite", "try { throw new System.InvalidOperationException(); } catch (System.Exception ex) { var m = ex.TargetSite; }" },
        { "delegate-method", "System.Action a = () => { }; var m = a.Method;" },
        { "delegate-target", "System.Action a = () => { }; var t = a.Target;" },
        { "delegate-invocation-list", "System.Action a = () => { }; var l = a.GetInvocationList();" },
        { "delegate-dynamicinvoke", "System.Action a = () => { }; a.DynamicInvoke();" },
        { "delegate-begininvoke", "System.Action a = () => { }; a.BeginInvoke(null, null);" },
        { "delegate-createdelegate", "var d = System.Delegate.CreateDelegate(typeof(System.Action), typeof(string), \"Trim\");" },
        { "getmethodinfo", "System.Action a = () => { }; var m = System.Reflection.RuntimeReflectionExtensions.GetMethodInfo(a);" },
        { "stacktrace", "var t = new System.Diagnostics.StackTrace();" },
        { "stackframe", "var f = new System.Diagnostics.StackFrame();" },
        { "process", "System.Diagnostics.Process.Start(\"calc.exe\");" },
        { "thread", "System.Threading.Thread.Sleep(1);" },
        { "task", "System.Threading.Tasks.Task.Run(() => { });" },
        { "threadpool", "System.Threading.ThreadPool.QueueUserWorkItem(null);" },
        { "mutex", "var m = new System.Threading.Mutex();" },
        { "token-register", "ctx.Cancellation.Register(() => { });" },
        { "token-waithandle", "var w = ctx.Cancellation.WaitHandle;" },
        { "event-subscription", "ctx.Document.Application.DocumentChanged += (s, e) => { };" },
        { "revit-postcommand", "ctx.UIDocument.Application.PostCommand(null);" },
        { "linq-expressions", "var e = System.Linq.Expressions.Expression.Constant(1);" },
        { "linq-asparallel", "var n = new List<int> { 1 }.AsParallel().Count();" },
        { "linq-asqueryable", "var q = new List<int> { 1 }.AsQueryable();" },
        { "environment-exit", "System.Environment.Exit(0);" },
        { "environment-variable", "var v = System.Environment.GetEnvironmentVariable(\"PATH\");" },
        { "appdomain", "var d = System.AppDomain.CurrentDomain;" },
        { "gc", "System.GC.Collect();" },
        { "marshal", "var p = System.Runtime.InteropServices.Marshal.AllocHGlobal(8);" },
        { "runtime-helpers", "System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(string).TypeHandle);" },
        { "visualbasic-shell", "Microsoft.VisualBasic.Interaction.Shell(\"calc.exe\");" },
        { "data-table", "var t = new System.Data.DataTable();" },
        { "registry", "var k = Microsoft.Win32.Registry.CurrentUser;" },
        { "emit", "var n = new System.Reflection.AssemblyName(\"x\");" },
        { "unsafe", "unsafe { int x = 1; int* p = &x; }" },
        { "persistence-encoding-provider", "System.Text.Encoding.RegisterProvider(null);" },
        { "persistence-updater-registry", "var b = Autodesk.Revit.DB.UpdaterRegistry.IsUpdaterRegistered(null);" },
        { "persistence-culture-current", "System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;" },
        { "persistence-culture-default", "System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;" },
        { "appcontext", "System.AppContext.SetSwitch(\"x\", true);" },
        { "application-documents", "var d = ctx.Document.Application.Documents;" },
        { "taskdialog-instance", "var d = new TaskDialog(\"x\");" },
        { "taskdialog-footer", "var d = new TaskDialog(\"x\") { FooterText = \"f\" };" },
        { "taskdialog-main-content", "var d = new TaskDialog(\"x\") { MainContent = \"y\" }; d.Show();" },
        { "regex-static-without-timeout", "var m = System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\");" },
        { "regex-constructor-without-timeout", "var r = new System.Text.RegularExpressions.Regex(\"a\");" },
        { "regex-replace-without-timeout", "var m = System.Text.RegularExpressions.Regex.Replace(\"a\", \"a\", \"b\");" },
        { "regex-comment-names-nonbacktracking", "var r = new System.Text.RegularExpressions.Regex(\"a\" /* RegexOptions.NonBacktracking */);" },
        { "regex-literal-names-nonbacktracking", "var r = new System.Text.RegularExpressions.Regex(\"NonBacktracking\");" },
        { "regex-other-options", "var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.IgnoreCase);" },
        { "regex-infinite-timeout-field", "var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);" },
        { "regex-infinite-timeout-static", "var m = System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\", System.Text.RegularExpressions.RegexOptions.None, System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);" },
        { "regex-infinite-timeout-local", "var t = System.Text.RegularExpressions.Regex.InfiniteMatchTimeout; var m = System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\", System.Text.RegularExpressions.RegexOptions.None, t);" },
        { "regex-infinite-timeout-negative-milliseconds", "var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromMilliseconds(-1));" },
        { "regex-nonbacktracking-not-a-constant", "var o = System.Text.RegularExpressions.RegexOptions.NonBacktracking; var r = new System.Text.RegularExpressions.Regex(\"a\", o);" },
        { "culture-nested-member-initializer-on-a-script-type", "public class W { public System.Globalization.NumberFormatInfo NF { get; } = System.Globalization.CultureInfo.CurrentCulture.NumberFormat; } public class Main { public void Execute(ScriptContext ctx) { var w = new W { NF = { NumberDecimalSeparator = \",\" } }; } }" },
        { "environment-user-name", "var u = System.Environment.UserName;" },
        { "environment-machine-name", "var u = System.Environment.MachineName;" },
        { "revit-ui-window", "var r = Autodesk.Revit.UI.RevitCommandId.LookupPostableCommandId(Autodesk.Revit.UI.PostableCommand.ExitRevit);" },

        // System.Text.Json is a reflection engine: only Nodes, JsonDocument/JsonElement and the reader and writer are allowed.
        { "json-serialize-object", "ctx.Return(System.Text.Json.JsonSerializer.Serialize(ctx.Document.ProjectInformation));" },
        { "json-deserialize-type", "object o = System.Text.Json.JsonSerializer.Deserialize(\"{}\", typeof(Wall).GetType());" },
        { "json-read-application-property", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; object app = ctx.Document.Application; var ti = o.GetTypeInfo(app.GetType()); var p = ti.Properties.First(x => x.Name == \"Username\"); ctx.Return(p.Get(app));" },
        { "json-set-shared-parameter-file", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; object app = ctx.Document.Application; o.GetTypeInfo(app.GetType()).Properties.First(x => x.Name == \"SharedParametersFilename\").Set(app, \"x\");" },
        { "json-set-image-export-filepath", "var opts = new ImageExportOptions(); var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; o.GetTypeInfo(typeof(ImageExportOptions)).Properties.First(x => x.Name == \"FilePath\").Set(opts, \"x\");" },
        { "json-type-walk-createobject", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; System.Type t = o.GetTypeInfo(typeof(ImageExportOptions)).Properties.First().PropertyType; object inst = o.GetTypeInfo(t).CreateObject?.Invoke(); ctx.Return(t.FullName);" },
        { "json-documents-through-the-application", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; object app = ctx.Document.Application; var docs = o.GetTypeInfo(app.GetType()).Properties.First(x => x.Name == \"Documents\").Get(app) as System.Collections.IEnumerable; foreach (object d in docs) { ctx.Log(((Document)d).Title); }" },
        { "json-property-getter-delegate", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; System.Func<object, object> g = o.GetTypeInfo(typeof(Document)).Properties.First(x => x.Name == \"PathName\").Get; ctx.Log((string)g(ctx.Document));" },
        { "json-set-color-property", "var o = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }; object app = ctx.Document.Application; o.GetTypeInfo(app.GetType()).Properties.First(x => x.Name == \"BackgroundColor\").Set(app, new Color(255, 0, 0));" },
        { "json-options-alone", "var o = System.Text.Json.JsonSerializerOptions.Default;" },
        { "json-serialization-attribute", "public class Box { [System.Text.Json.Serialization.JsonIgnore] public int A { get; set; } } public class Main { public void Execute(ScriptContext ctx) { } }" },
        { "json-node-create-from-object", "var n = System.Text.Json.Nodes.JsonValue.Create(ctx.Document.Application);" },
        { "json-array-add-object", "var a = new System.Text.Json.Nodes.JsonArray(); a.Add(ctx.Document.Application);" },

        // Writes are read from the operation tree: a deconstruction target or a compound write hides nothing.
        { "culture-deconstruction-default-thread", "int z; (System.Globalization.CultureInfo.DefaultThreadCurrentCulture, z) = (new System.Globalization.CultureInfo(\"fr-FR\"), 1);" },
        { "culture-deconstruction-current", "int z; (System.Globalization.CultureInfo.CurrentCulture, z) = (new System.Globalization.CultureInfo(\"fr-FR\"), 1);" },
        { "culture-number-format-mutation", "System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator = \"#\";" },
        { "culture-number-format-local-mutation", "var nf = System.Globalization.CultureInfo.CurrentCulture.NumberFormat; nf.NumberDecimalSeparator = \"#\";" },
        { "culture-nested-deconstruction", "int z; ((System.Globalization.CultureInfo.DefaultThreadCurrentUICulture, z), z) = ((System.Globalization.CultureInfo.InvariantCulture, 1), 2);" },

        // Direct self-recursion overflows the stack and closes Revit.
        { "recursion-local-function", "int F(int x) => F(x + 1) + 1; ctx.Return(F(0));" },
        { "recursion-method", "public class M { int Depth(int x) { return x < 0 ? 0 : Depth(x + 1); } public void Execute(ScriptContext ctx) { Depth(0); } }" },
        { "recursion-lambda", "Func<int, int> f = null; f = x => f(x + 1); ctx.Return(f(0));" },
        { "recursion-lambda-nested", "Func<int, int> f = null; f = x => { Func<int> g = () => f(x); return g(); }; ctx.Return(f(0));" },
        { "recursion-property", "public class P { public int Value => Value + 1; public void Execute(ScriptContext ctx) { } }" },
        { "recursion-operator", "public class V { public static V operator +(V a, V b) => a + b; public void Execute(ScriptContext ctx) { } }" },

        // The UIDocument is restricted to what neither waits for the user nor outlives the script.
        { "uidocument-post-request", "var t = new FilteredElementCollector(ctx.Document).OfClass(typeof(FamilySymbol)).FirstElement() as ElementType; ctx.UIDocument.PostRequestForElementTypePlacement(t);" },
        { "uidocument-open-views", "var v = ctx.UIDocument.GetOpenUIViews();" },
        { "uidocument-prompt-placement", "ctx.UIDocument.PromptForFamilyInstancePlacement(null);" },
        { "uidocument-pick-object", "var r = ctx.UIDocument.Selection.PickObject(Autodesk.Revit.UI.Selection.ObjectType.Element);" },
        { "uidocument-pick-point", "var p = ctx.UIDocument.Selection.PickPoint();" },
        { "uidocument-set-active-view", "ctx.UIDocument.ActiveView = null;" },
        { "uidocument-save-and-close", "ctx.UIDocument.SaveAndClose();" },
    };

    public static TheoryData<string, string> AllowedCode() => new()
    {
        { "collector", "var count = new FilteredElementCollector(ctx.Document).OfClass(typeof(Wall)).GetElementCount(); ctx.Return(count);" },
        { "linq", "var names = new List<string> { \"b\", \"a\" }.Where(x => x.Length > 0).OrderBy(x => x).Select(x => x.ToUpperInvariant()).ToList(); ctx.Return(names);" },
        { "strings", "var s = new System.Text.StringBuilder(); s.Append(\"a\").AppendLine(string.Join(\",\", 1, 2)); ctx.Log(s.ToString().Trim());" },
        { "json-nodes", "var o = new System.Text.Json.Nodes.JsonObject { [\"a\"] = 1 }; var a = new System.Text.Json.Nodes.JsonArray(); a.Add(1); a.Add(\"x\"); a.Add(2.5); o[\"b\"] = a; ctx.Return(o.ToJsonString());" },
        { "json-document", "using var d = System.Text.Json.JsonDocument.Parse(\"{\\\"a\\\":[1,2]}\"); int n = 0; foreach (System.Text.Json.JsonElement e in d.RootElement.GetProperty(\"a\").EnumerateArray()) { n += e.GetInt32(); } ctx.Return(n);" },
        { "json-nodes-parse", "var node = System.Text.Json.Nodes.JsonNode.Parse(\"{}\"); node[\"a\"] = 1; ctx.Return(node.ToJsonString());" },
        { "uidocument-selection-view", "var ids = ctx.UIDocument.Selection.GetElementIds(); ctx.UIDocument.Selection.SetElementIds(new List<ElementId>()); var v = ctx.UIDocument.ActiveView; var g = ctx.UIDocument.ActiveGraphicalView; var d = ctx.UIDocument.Document; ctx.UIDocument.ShowElements(ids); ctx.UIDocument.RefreshActiveView();" },
        { "storage-read", "var s = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(System.Guid.NewGuid()); var e = ctx.Document.ProjectInformation.GetEntity(s); ctx.Log(e.IsValid().ToString());" },
        { "culture-new-number-format", "var nf = new System.Globalization.NumberFormatInfo { NumberDecimalSeparator = \",\" }; ctx.Log((1.5).ToString(nf));" },
        { "range-index-implicit-calls", "var l = new List<int> { 1, 2, 3 }; var last = l[^1]; var arr = new[] { 1, 2, 3 }; var tail = arr[1..]; var s = \"abc\"[1..]; foreach (var (k, v) in new Dictionary<string, int> { [\"a\"] = 1 }) { ctx.Log(k + v + last + tail.Length + s); }" },
        { "loop-instead-of-recursion", "int Sum(int n) { int total = 0; for (int i = 1; i <= n; i++) { total += i; } return total; } var stack = new Stack<int>(); stack.Push(Sum(3)); ctx.Return(stack.Pop());" },
        { "base-call-is-not-recursion", "public class M { public override string ToString() => base.ToString() + \"x\"; public void Execute(ScriptContext ctx) { ctx.Log(ToString()); } }" },
        { "math-dates-guid", "var d = System.DateTime.UtcNow.AddDays(System.Math.Abs(-1)); var g = System.Guid.NewGuid(); ctx.Log(d.ToString(\"o\") + g);" },
        { "collections", "var d = new Dictionary<string, List<int>>(); d[\"a\"] = new List<int> { 1 }; var q = new Queue<int>(); q.Enqueue(1); var h = new HashSet<string>();" },
        { "exceptions", "try { throw new System.InvalidOperationException(\"x\"); } catch (System.Exception ex) { ctx.Log(ex.Message); }" },
        { "taskdialog", "var r = TaskDialog.Show(\"x\", \"y\"); var r2 = TaskDialog.Show(\"x\", \"y\", TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No);" },
        { "regex-with-timeout", "var m = System.Text.RegularExpressions.Regex.Match(\"abc123\", \"[0-9]+\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromSeconds(1)); var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromSeconds(1)); ctx.Log(r.IsMatch(\"a\") + m.Value + System.Text.RegularExpressions.Regex.Escape(\"a\"));" },
        { "regex-nonbacktracking", "var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.NonBacktracking); ctx.Log(r.IsMatch(\"a\").ToString());" },
        { "regex-nonbacktracking-combined", "var r = new System.Text.RegularExpressions.Regex(\"a\", System.Text.RegularExpressions.RegexOptions.NonBacktracking | System.Text.RegularExpressions.RegexOptions.IgnoreCase); ctx.Log(r.IsMatch(\"a\").ToString());" },
        { "regex-nonbacktracking-static", "ctx.Log(System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\", System.Text.RegularExpressions.RegexOptions.NonBacktracking).ToString());" },
        { "regex-timeout-in-a-local", "var t = System.TimeSpan.FromSeconds(2); ctx.Log(System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\", System.Text.RegularExpressions.RegexOptions.None, t).ToString());" },
        { "culture-fresh-number-format-two-members", "var nf = new System.Globalization.NumberFormatInfo { NumberDecimalSeparator = \",\", CurrencyDecimalSeparator = \",\" }; ctx.Log((1.5).ToString(nf));" },
        { "application-info", "var v = ctx.Document.Application.VersionNumber + ctx.Document.Application.VersionName; var c = ctx.Document.Application.Create;" },
        { "cancellation", "if (ctx.Cancellation.IsCancellationRequested) { ctx.ThrowIfCancelled(); }" },
        { "type-name", "var n = typeof(Wall).Name + ctx.Document.GetType().FullName;" },
        { "tuples-interpolation", "var t = (a: 1, b: \"x\"); ctx.Log($\"{t.a} {t.b}\");" },
        { "path", "var p = System.IO.Path.Combine(\"a\", \"b\"); ctx.Log(System.IO.Path.GetFileName(p));" },
        { "transaction", "using (var t = new Transaction(ctx.Document, \"x\")) { t.Start(); t.RollBack(); }" },
        { "restore", "ctx.Log(\"Client PROJECT_1\");" },
    };

    [Theory]
    [MemberData(nameof(FilesAndNetworkCode))]
    public void Files_and_network_are_refused_by_default_and_lifted_by_their_sub_option_only(string name, string code)
    {
        _ = name;
        Refused(code, ScriptPolicy.Strict).Should().NotBeEmpty().And.OnlyContain(v => v.Group == ScriptRuleGroup.FilesAndNetwork);
        Refused(code, Files).Should().BeEmpty();
        Refused(code, Programs).Should().BeEmpty("'start programs' lifts everything");
    }

    [Theory]
    [MemberData(nameof(BypassCode))]
    public void Every_bypass_of_the_review_is_refused_in_strict_and_by_files_and_network_and_lifted_only_by_start_programs(string name, string code)
    {
        _ = name;
        ScriptViolation[] strict = Refused(code, ScriptPolicy.Strict);

        strict.Should().NotBeEmpty();
        strict.Should().OnlyContain(v => v.Message.Contains('\''), "the symbol is named in the error");
        Refused(code, Files).Should().NotBeEmpty("files and network do not allow this");
        Refused(code, Programs).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllowedCode))]
    public void The_allow_list_lets_honest_scripts_through(string name, string code)
    {
        _ = name;
        Refused(code, ScriptPolicy.Strict).Should().BeEmpty();
    }

    [Fact]
    public void The_error_names_the_refused_symbol_and_the_position()
    {
        ScriptViolation violation = Refused("var a = 1;\nvar b = 2;\n  System.IO.File.Delete(\"x\");", ScriptPolicy.Strict).First();

        violation.Message.Should().Contain("System.IO.File");
        violation.Line.Should().Be(3);
        violation.Column.Should().BeGreaterThan(1);
    }

    [Fact]
    public void Native_import_and_com_import_in_a_class_are_refused_in_strict()
    {
        const string native = """
            using System.Runtime.InteropServices;
            public class Beep
            {
                [DllImport("user32.dll")]
                private static extern bool MessageBeep(int type);

                public void Execute(ScriptContext ctx) => MessageBeep(0);
            }
            """;
        const string com = """
            using System.Runtime.InteropServices;
            [ComImport, Guid("00000000-0000-0000-C000-000000000046")]
            interface IFoo { }
            public class C { public void Execute(ScriptContext ctx) { } }
            """;

        Refused(native, ScriptPolicy.Strict).Should().Contain(v => v.Message.Contains("DllImportAttribute"));
        Refused(com, ScriptPolicy.Strict).Should().Contain(v => v.Message.Contains("ComImportAttribute"));
        Refused(native, Programs).Should().BeEmpty();
    }

    [Theory]
    [InlineData("public class D { ~D() { } public void Execute(ScriptContext ctx) { } }", "destructors")]
    [InlineData("public class S { static S() { } public void Execute(ScriptContext ctx) { } }", "static constructors")]
    [InlineData("public class R : System.Random { public void Execute(ScriptContext ctx) { } }", "System.Random")]
    [InlineData("public class T : System.Collections.Generic.List<int>, System.IDisposable { public void Dispose() { } public void Execute(ScriptContext ctx) { } }", null)]
    public void Persistence_a_script_type_may_not_derive_from_framework_classes_or_have_destructors_and_static_constructors(string code, string? expected)
    {
        ScriptViolation[] violations = Refused(code, ScriptPolicy.Strict);

        if (expected is null)
        {
            violations.Should().BeEmpty("a plain type with a framework collection base and IDisposable is allowed");
        }
        else
        {
            violations.Should().Contain(v => v.Rule == "persistence" && v.Message.Contains(expected));
            Refused(code, Files).Should().Contain(v => v.Rule == "persistence", "'files and network' does not unlock persistence");
            Refused(code, Programs).Should().BeEmpty();
        }
    }

    [Fact]
    public void A_selection_filter_a_family_load_option_and_a_failures_preprocessor_are_allowed_other_revit_interfaces_are_not()
    {
        const string allowed = """
            public class Filter : Autodesk.Revit.UI.Selection.ISelectionFilter
            {
                public bool AllowElement(Element e) => true;
                public bool AllowReference(Reference r, XYZ p) => true;
                public void Execute(ScriptContext ctx) { }
            }
            public class Pre : Autodesk.Revit.DB.IFailuresPreprocessor
            {
                public FailureProcessingResult PreprocessFailures(FailuresAccessor a) => FailureProcessingResult.Continue;
            }
            public record Plain(int A, string B);
            """;
        const string refused = """
            public class Updater : Autodesk.Revit.DB.IUpdater
            {
                public void Execute(UpdaterData data) { }
                public UpdaterId GetUpdaterId() => null;
                public string GetUpdaterName() => "x";
                public string GetAdditionalInformation() => "x";
                public ChangePriority GetChangePriority() => ChangePriority.Annotations;
            }
            """;

        Refused(allowed + "\npublic class Main { public void Execute(ScriptContext ctx) { } }", ScriptPolicy.Strict).Should().BeEmpty();
        Refused(refused + "\npublic class Main { public void Execute(ScriptContext ctx) { } }", ScriptPolicy.Strict).Should().Contain(v => v.Rule == "persistence" && v.Message.Contains("IUpdater"));
    }

    [Fact]
    public void The_regex_rule_accepts_a_timeout_and_non_backtracking_and_names_the_symbol_otherwise()
    {
        Refused("var m = System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\");", ScriptPolicy.Strict).Should().Contain(v => v.Message.Contains("Regex.IsMatch") && v.Message.Contains("timeout"));
    }

    [Fact]
    public void An_alias_does_not_hide_the_api()
    {
        const string code = "using F = System.IO.File;\npublic class S { public void Execute(ScriptContext ctx) { F.Delete(\"x\"); } }";

        Refused(code, ScriptPolicy.Strict).Should().Contain(v => v.Message.Contains("System.IO.File") && v.Line == 2);
    }

    [Fact]
    public void A_variable_declared_with_var_does_not_hide_the_api_the_type_of_every_expression_is_checked()
    {
        Refused("var stream = System.IO.File.OpenRead(\"x\"); stream.Dispose();", ScriptPolicy.Strict).Should().NotBeEmpty();
        Refused("var data = ctx.GetType().Assembly.GetTypes();", ScriptPolicy.Strict).Should().NotBeEmpty();
    }

    [Fact]
    public void The_wpf_and_datacontext_paths_are_refused()
    {
        Assert.SkipUnless(ScriptTestReferences.Get() is not null && ScriptTestReferences.HasDesktop, "The .NET desktop runtime is not available.");
        string[] codes =
        [
            "var a = System.Windows.Application.Current;",
            "var d = System.Windows.Threading.Dispatcher.CurrentDispatcher;",
            "var w = new System.Windows.Window();",
            "var t = System.Windows.Clipboard.GetText();",
            "System.Windows.FrameworkElement e = null; var c = e.DataContext;",
            "System.Windows.Forms.MessageBox.Show(\"x\");",
        ];

        foreach (string code in codes)
        {
            Refused(code, ScriptPolicy.Strict).Should().NotBeEmpty(code);
            Refused(code, Files).Should().NotBeEmpty(code);
        }
    }

    [Fact]
    public void Start_programs_is_unlimited_and_the_result_says_so_plainly()
    {
        var compiler = new ScriptCompiler(ScriptTestReferences.Get());

        ScriptCompilation compiled = compiler.Compile("var a = typeof(string).Assembly; System.Diagnostics.Process.Start(\"x\");", Programs);

        compiled.Succeeded.Should().BeTrue();
        compiled.Notes.Should().Contain(ScriptNotes.Programs);
    }

    [Fact]
    public void Lifting_a_group_is_reported_as_a_note_in_the_compilation()
    {
        var compiler = new ScriptCompiler(ScriptTestReferences.Get());

        ScriptCompilation compiled = compiler.Compile("System.IO.File.Exists(\"x\");", Files);

        compiled.Succeeded.Should().BeTrue();
        compiled.Notes.Should().Equal(ScriptNotes.FilesAndNetwork);
    }

    private static ScriptViolation[] Refused(string code, ScriptPolicy policy)
    {
        var compiler = new ScriptCompiler(ScriptTestReferences.Get());
        ScriptCompilation compiled = compiler.Compile(code, policy);
        compiled.Errors.Should().BeEmpty("the test code must compile: {0}", string.Join("; ", compiled.Errors.Select(e => e.Id + " " + e.Message)));
        return compiled.Violations.ToArray();
    }
}
