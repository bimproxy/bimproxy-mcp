// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BIMproxy.Server.Expert;

/// <summary>What the user allowed scripts to do, beyond the allow-list (the two sub-options of expert mode).</summary>
/// <param name="AllowFilesAndNetwork">System.IO, System.Net*, System.Xml*, and the Revit methods that read or write files (save, export, import, open).</param>
/// <param name="AllowPrograms">Everything: no check is made. The user chose full trust; BIMproxy gives no guarantee.</param>
internal sealed record ScriptPolicy(bool AllowFilesAndNetwork, bool AllowPrograms)
{
    /// <summary>Gets the policy of a user who allowed nothing (the default).</summary>
    public static ScriptPolicy Strict { get; } = new(false, false);
}

/// <summary>The group of a violation: which sub-option, if any, would lift it.</summary>
internal enum ScriptRuleGroup
{
    /// <summary>Lifted by "Allow scripts to write files and use the network".</summary>
    FilesAndNetwork,

    /// <summary>Lifted only by "Allow scripts to start programs" (full trust, no check at all).</summary>
    Programs,
}

/// <summary>One thing a script uses that the static checks refuse.</summary>
/// <param name="Rule">Stable identifier of the rule.</param>
/// <param name="Group">The group of the rule.</param>
/// <param name="Line">Line in the code of the AI, 1-based.</param>
/// <param name="Column">Column in the code of the AI, 1-based.</param>
/// <param name="Message">What is refused, naming the symbol (never contains model text).</param>
internal sealed record ScriptViolation(string Rule, ScriptRuleGroup Group, int Line, int Column, string Message);

/// <summary>
/// The static checks of a script (ADR 0027 §3): an ALLOW-LIST evaluated on the symbols of Roslyn's semantic model, not on names in the text. Every
/// referenced type, member, invoked method, attribute, cast, <c>typeof</c>, extension method and the type of every expression must belong to the
/// allow-list (the Revit API, the core value types, strings, collections, Linq, regular expressions, JSON, exceptions, the script's own types), or the
/// script is refused with the symbol named. Reflection, delegates' targets, threads, windows (WPF), events, COM, VB, databases, processes, files and
/// the network are therefore refused unless the user lifted a sub-option; "Start programs" lifts everything. A guard rail, not a sandbox.
/// </summary>
internal static class ScriptStaticChecker
{
    private static readonly HashSet<string> SystemTypes = new(StringComparer.Ordinal)
    {
        "Object", "String", "Char", "Boolean", "Byte", "SByte", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64", "Single", "Double", "Decimal",
        "Void", "Enum", "Array", "ValueType", "Nullable", "Tuple", "ValueTuple", "DateTime", "DateTimeOffset", "TimeSpan", "Guid", "Convert", "Math", "MathF",
        "Random", "Range", "Index", "StringComparison", "StringComparer", "StringSplitOptions", "MidpointRounding", "DayOfWeek", "DateTimeKind",
        "IComparable", "IEquatable", "IFormattable", "IConvertible", "IDisposable", "ICloneable", "IFormatProvider", "Action", "Func", "Predicate",
        "Comparison", "Converter", "Version", "Type", "ObsoleteAttribute", "FlagsAttribute",
    };

    private static readonly HashSet<string> LinqTypes = new(StringComparer.Ordinal)
    {
        "Enumerable", "IGrouping", "ILookup", "Lookup", "IOrderedEnumerable",
    };

    private static readonly HashSet<string> UiTypes = new(StringComparer.Ordinal)
    {
        "UIDocument", "UIApplication", "TaskDialog", "TaskDialogResult", "TaskDialogCommonButtons", "TaskDialogIcon", "TaskDialogCommandLinkId",
    };

    private static readonly Regex FileParameterName = new("(path|file|folder|director|uri|url)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // What a type of the script may implement or derive from: the Revit callbacks that only act while a call is running, and plain framework contracts.
    private static readonly HashSet<string> AllowedBaseTypes = new(StringComparer.Ordinal)
    {
        "Autodesk.Revit.UI.Selection.ISelectionFilter", "Autodesk.Revit.DB.IFamilyLoadOptions", "Autodesk.Revit.DB.IFailuresPreprocessor",
        "System.IDisposable", "System.IComparable", "System.IFormattable", "System.Object", "System.ValueType", "System.Enum",
    };

    private static readonly Regex PersistenceMember = new(@"^(Register\w*|Unregister\w*|AddTrigger|AddRule|RemoveRule|AddService)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Revit members that read or write files, talk to the cloud, print, link, write into linked files or change persistent settings. Case-sensitive on purpose.
    private static readonly Regex RevitIoMember = new(
        @"^(Close|Print\w*|SubmitPrint|\w*Cloud\w*|Download\w*|\w*Ini\w*|\w*LibraryPaths|OpenSharedParameterFile|Sync\w*|Reload\w*|Save\w*|Export\w*|Import\w*|Link\w*|PublishCoordinates|AcquireCoordinates|OpenDocumentFile|OpenIFCDocument|OpenAndActivateDocument|New\w*Document|PostCommand|WriteTransmissionData|ReadTransmissionData)$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    // Extensible storage and entity writes: hidden persistent data in the model, so they need the "files" permission (reads stay allowed).
    private static readonly Regex StorageWriteMember = new(@"^(Set\w*|Clear|Erase\w*|Delete\w*)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex ElementEntityWriteMember = new(@"^(SetEntity|DeleteEntity|Erase\w*Schema\w*)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // The System.Text.Json types a script may use: documents, elements and the low-level reader and writer. JsonSerializer, JsonSerializerOptions and everything under
    // System.Text.Json.Serialization are a reflection engine over any object (property getters and setters of the Revit application): refused.
    private static readonly HashSet<string> JsonTypes = new(StringComparer.Ordinal)
    {
        "JsonDocument", "JsonDocumentOptions", "JsonElement", "JsonProperty", "JsonValueKind", "JsonTokenType", "JsonCommentHandling", "JsonReaderOptions",
        "JsonReaderState", "JsonWriterOptions", "Utf8JsonReader", "Utf8JsonWriter", "JsonException", "JsonEncodedText",
    };

    // What a script may do with the UIDocument and its selection: nothing that waits for the user or outlives the script.
    private static readonly HashSet<string> UiDocumentMembers = new(StringComparer.Ordinal)
    {
        "Selection", "ActiveView", "ActiveGraphicalView", "ShowElements", "Document", "RefreshActiveView",
    };

    private static readonly HashSet<string> SelectionMembers = new(StringComparer.Ordinal)
    {
        "GetElementIds", "SetElementIds",
    };

    // Revit types of the file, link and external-resource surface: refused in strict, unlocked by "files and network".
    private static readonly HashSet<string> RevitIoTypes = new(StringComparer.Ordinal)
    {
        "ParameterUtils", "CoordinationModelLinkUtils", "ModelPathUtils", "RevitLinkType", "CADLinkType", "PrintManager", "ModelPath", "ExternalResourceReference",
    };

    private static readonly HashSet<string> InfoApplicationMembers = new(StringComparer.Ordinal)
    {
        "VersionNumber", "VersionName", "Language", "Create",
    };

    private static readonly HashSet<string> UiApplicationMembers = new(StringComparer.Ordinal)
    {
        "ActiveUIDocument", "Application",
    };

    private static readonly HashSet<string> RefusedPathMembers = new(StringComparer.Ordinal)
    {
        "GetTempFileName", "GetFullPath", "GetTempPath", "GetRelativePath",
    };

    private static readonly HashSet<string> RegexSafeStatics = new(StringComparer.Ordinal)
    {
        "Escape", "Unescape",
    };

    private static readonly HashSet<string> TypeMembers = new(StringComparer.Ordinal)
    {
        "Name", "FullName", "ToString", "Equals", "GetHashCode", "IsEnum", "IsValueType", "op_Equality", "op_Inequality",
    };

    private static readonly HashSet<string> TokenMembers = new(StringComparer.Ordinal)
    {
        "IsCancellationRequested", "ThrowIfCancellationRequested", "CanBeCanceled", "ToString", "Equals", "GetHashCode", "op_Equality", "op_Inequality",
    };

    /// <summary>Checks a script and returns everything it uses that is refused.</summary>
    /// <param name="compilation">The compilation of the script (it must have no error: the semantic model is only reliable then).</param>
    /// <param name="source">The trees of the script.</param>
    /// <param name="policy">What the user allowed.</param>
    /// <returns>The violations, ordered by position; empty when the script may run.</returns>
    public static IReadOnlyList<ScriptViolation> Check(Compilation compilation, ScriptSource source, ScriptPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.AllowPrograms)
        {
            return [];
        }

        var context = new Context(compilation, source, policy, compilation.GetSemanticModel(source.User));
        foreach (SyntaxToken token in source.User.GetRoot().DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.UnsafeKeyword) || token.IsKind(SyntaxKind.FixedKeyword) || token.IsKind(SyntaxKind.StackAllocKeyword))
            {
                context.Add("unsafe", ScriptRuleGroup.Programs, token.GetLocation(), "'unsafe' code is not allowed in a script (unsafe code)");
            }
        }

        foreach (SyntaxNode node in source.User.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case DestructorDeclarationSyntax:
                    context.Add("persistence", ScriptRuleGroup.Programs, node.GetLocation(), "'destructors' are not allowed in a script (they run after the script)");
                    break;
                case ConstructorDeclarationSyntax constructor when constructor.Modifiers.Any(SyntaxKind.StaticKeyword):
                    context.Add("persistence", ScriptRuleGroup.Programs, node.GetLocation(), "'static constructors' are not allowed in a script (they run when the type is first used)");
                    break;
                case BaseTypeDeclarationSyntax declaration:
                    context.CheckDeclaration(declaration);
                    break;
                case PointerTypeSyntax:
                    context.Add("unsafe", ScriptRuleGroup.Programs, node.GetLocation(), "'pointer' types are not allowed in a script (unsafe code)");
                    break;
                case SimpleNameSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or AttributeSyntax or ElementAccessExpressionSyntax
                    or InvocationExpressionSyntax or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax:
                    SymbolInfo info = context.Model.GetSymbolInfo(node);
                    context.CheckSymbol(info.Symbol ?? info.CandidateSymbols.FirstOrDefault(), node);
                    break;
            }

            if (node is ExpressionSyntax expression and not (IdentifierNameSyntax or GenericNameSyntax))
            {
                TypeInfo type = context.Model.GetTypeInfo(expression);
                context.CheckType(type.Type, node);
                context.CheckType(type.ConvertedType, node);
            }
            else if (node is IdentifierNameSyntax or GenericNameSyntax)
            {
                TypeInfo type = context.Model.GetTypeInfo(node);
                context.CheckType(type.Type, node);
            }
        }

        // The operation tree sees what the syntax hides: implicit conversions and operators, the Deconstruct and enumerator methods, writes through
        // assignment, compound assignment, increment and deconstruction, and calls that come back to the method they are in.
        context.CheckOperations(source.User.GetRoot());

        return context.Violations
            .GroupBy(v => (v.Rule, v.Line, v.Message))
            .Select(g => g.First())
            .OrderBy(v => v.Line)
            .ThenBy(v => v.Column)
            .ToArray();
    }

    /// <summary>Returns the groups a user must lift to run the code (for the hint of a refusal).</summary>
    /// <param name="violations">The violations.</param>
    /// <returns>The distinct groups, in a stable order.</returns>
    public static IReadOnlyList<ScriptRuleGroup> GroupsOf(IEnumerable<ScriptViolation> violations) =>
        violations.Select(v => v.Group).Distinct().OrderBy(g => g).ToArray();

    private static string NamespaceOf(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;

    private static bool IsNamespace(string ns, string root) =>
        string.Equals(ns, root, StringComparison.Ordinal) || ns.StartsWith(root + ".", StringComparison.Ordinal);

    private static bool IsException(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
        {
            if (string.Equals(t.ToDisplayString(), "System.Exception", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Context
    {
        private readonly Compilation _compilation;
        private readonly ScriptSource _source;
        private readonly ScriptPolicy _policy;

        public Context(Compilation compilation, ScriptSource source, ScriptPolicy policy, SemanticModel model)
        {
            _compilation = compilation;
            _source = source;
            _policy = policy;
            Model = model;
        }

        public SemanticModel Model { get; }

        public List<ScriptViolation> Violations { get; } = [];

        public void Add(string rule, ScriptRuleGroup group, Location location, string message)
        {
            if (group == ScriptRuleGroup.FilesAndNetwork && _policy.AllowFilesAndNetwork)
            {
                return;
            }

            FileLinePositionSpan span = location.GetLineSpan();
            int line = span.StartLinePosition.Line + 1 - _source.LineOffset;
            Violations.Add(new ScriptViolation(rule, group, Math.Max(1, line), span.StartLinePosition.Character + 1, message));
        }

        public void CheckDeclaration(BaseTypeDeclarationSyntax declaration)
        {
            if (Model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type)
            {
                return;
            }

            var bases = new List<INamedTypeSymbol>();
            if (type.BaseType is { } baseType)
            {
                bases.Add(baseType);
            }

            bases.AddRange(type.Interfaces);
            foreach (INamedTypeSymbol parent in bases)
            {
                if (SymbolEqualityComparer.Default.Equals(parent.ContainingAssembly, _compilation.Assembly)
                    || parent.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
                {
                    continue;
                }

                string display = parent.OriginalDefinition.ToDisplayString();
                bool allowed = AllowedBaseTypes.Contains(display)
                    || display.StartsWith("System.IEquatable<", StringComparison.Ordinal)
                    || display.StartsWith("System.IComparable<", StringComparison.Ordinal)
                    || (string.Equals(NamespaceOf(parent.OriginalDefinition), "System", StringComparison.Ordinal) && IsException(parent.OriginalDefinition))
                    || IsNamespace(NamespaceOf(parent.OriginalDefinition), "System.Collections");
                if (!allowed)
                {
                    Add("persistence", ScriptRuleGroup.Programs, declaration.Identifier.GetLocation(), "'" + display + "' cannot be implemented or derived by a type of a script (only ISelectionFilter, IFamilyLoadOptions, IFailuresPreprocessor and plain types)");
                }
            }
        }

        public void CheckSymbol(ISymbol? symbol, SyntaxNode node)
        {
            if (symbol is null or ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol or INamespaceSymbol or IAliasSymbol or ITypeParameterSymbol)
            {
                return;
            }

            if (symbol is IEventSymbol)
            {
                Add("event", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "events keep running after the script"));
                return;
            }

            if (symbol is ITypeSymbol typeSymbol)
            {
                CheckType(typeSymbol, node);
                return;
            }

            INamedTypeSymbol? owner = symbol.ContainingType;
            if (owner is null)
            {
                return;
            }

            // Name, FullName... of a Type are declared on MemberInfo: allowed as members of Type only (checked in CheckMember).
            bool typeMember = string.Equals(owner.ToDisplayString(), "System.Reflection.MemberInfo", StringComparison.Ordinal) && TypeMembers.Contains(symbol.Name);
            if (!typeMember)
            {
                CheckType(owner, node);
            }

            CheckMember(symbol, owner, node);
        }

        public void CheckType(ITypeSymbol? type, SyntaxNode node)
        {
            switch (type)
            {
                case null or IErrorTypeSymbol or ITypeParameterSymbol:
                    return;
                case IDynamicTypeSymbol:
                    Add("dynamic", ScriptRuleGroup.Programs, node.GetLocation(), "'dynamic' is not allowed in a script");
                    return;
                case IPointerTypeSymbol or IFunctionPointerTypeSymbol:
                    Add("unsafe", ScriptRuleGroup.Programs, node.GetLocation(), "'pointer' types are not allowed in a script (unsafe code)");
                    return;
                case IArrayTypeSymbol array:
                    CheckType(array.ElementType, node);
                    return;
                case INamedTypeSymbol named:
                    if (named.IsAnonymousType || SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, _compilation.Assembly))
                    {
                        foreach (ITypeSymbol argument in named.TypeArguments)
                        {
                            CheckType(argument, node);
                        }

                        return;
                    }

                    if (!IsTypeAllowed(named, out ScriptRuleGroup group, out string reason))
                    {
                        Add("allowlist", group, node.GetLocation(), Refused(named, reason));
                    }

                    foreach (ITypeSymbol argument in named.TypeArguments)
                    {
                        CheckType(argument, node);
                    }

                    return;
            }
        }

        // A regular expression call is bounded when its options argument is a constant that includes RegexOptions.NonBacktracking (linear time), or when it
        // passes a TimeSpan match timeout that is not an infinite one. Read from the operation (argument values and constants), never from the text of the call.
        private bool RegexCallIsBounded(IMethodSymbol method, SyntaxNode node)
        {
            SyntaxNode? call = node.AncestorsAndSelf().FirstOrDefault(n => n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax);
            System.Collections.Immutable.ImmutableArray<IArgumentOperation> arguments = (call is null ? null : Model.GetOperation(call)) switch
            {
                IInvocationOperation invocation when SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.OriginalDefinition, method.OriginalDefinition) => invocation.Arguments,
                IObjectCreationOperation { Constructor: { } constructor } creation when SymbolEqualityComparer.Default.Equals(constructor.OriginalDefinition, method.OriginalDefinition) => creation.Arguments,
                _ => default,
            };
            if (arguments.IsDefault)
            {
                return false;
            }

            bool nonBacktracking = false;
            bool boundedTimeout = false;
            foreach (IArgumentOperation argument in arguments)
            {
                ITypeSymbol? type = argument.Parameter?.Type;
                if (type is null)
                {
                    continue;
                }

                if (string.Equals(type.ToDisplayString(), "System.Text.RegularExpressions.RegexOptions", StringComparison.Ordinal))
                {
                    long flag = type.GetMembers("NonBacktracking").OfType<IFieldSymbol>().Select(f => f.ConstantValue).FirstOrDefault() is { } value ? Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                    nonBacktracking = flag != 0 && argument.Value.ConstantValue is { HasValue: true, Value: { } options } && (Convert.ToInt64(options, System.Globalization.CultureInfo.InvariantCulture) & flag) == flag;
                }
                else if (string.Equals(type.ToDisplayString(), "System.TimeSpan", StringComparison.Ordinal))
                {
                    boundedTimeout = !IsInfiniteTimeout(argument.Value, 0);
                }
            }

            return nonBacktracking || boundedTimeout;
        }

        // Regex.InfiniteMatchTimeout, Timeout.InfiniteTimeSpan, a negative TimeSpan built from constants, or a local or script field initialized with one of them.
        private bool IsInfiniteTimeout(IOperation? value, int depth)
        {
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            switch (value)
            {
                case IFieldReferenceOperation field:
                    if (field.Field.Name is "InfiniteMatchTimeout" or "InfiniteTimeSpan")
                    {
                        return true;
                    }

                    return depth < 4 && InitializerOf(field.Field) is { } fieldInitializer && IsInfiniteTimeout(fieldInitializer, depth + 1);
                case ILocalReferenceOperation local:
                    return depth < 4 && InitializerOf(local.Local) is { } localInitializer && IsInfiniteTimeout(localInitializer, depth + 1);
                case IInvocationOperation { TargetMethod: { IsStatic: true, ContainingType.Name: "TimeSpan" } } factory:
                    return factory.Arguments.Length == 1 && factory.Arguments[0].Value.ConstantValue is { HasValue: true, Value: { } amount } && IsNegative(amount);
                case IObjectCreationOperation { Type.Name: "TimeSpan" } creation:
                    return creation.Arguments.Length == 1 && creation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: { } ticks } && IsNegative(ticks);
                default:
                    return false;
            }
        }

        private static bool IsNegative(object constant) =>
            constant switch
            {
                long l => l < 0,
                int i => i < 0,
                double d => d < 0,
                float f => f < 0,
                decimal m => m < 0,
                short sh => sh < 0,
                sbyte sb => sb < 0,
                _ => false,
            };

        // The initializer of a local or of a field declared in the script, when it has exactly one in the script's own syntax tree.
        private IOperation? InitializerOf(ISymbol symbol)
        {
            if (symbol.DeclaringSyntaxReferences.Length != 1 || symbol.DeclaringSyntaxReferences[0].SyntaxTree != Model.SyntaxTree
                || symbol.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax { Initializer: { } initializer })
            {
                return null;
            }

            return Model.GetOperation(initializer.Value);
        }

        public void CheckOperations(SyntaxNode root)
        {
            var seen = new HashSet<IOperation>(ReferenceEqualityComparer.Instance);
            foreach (SyntaxNode node in root.DescendantNodes())
            {
                IOperation? operation = Model.GetOperation(node);
                if (operation is null || !seen.Add(operation))
                {
                    continue;
                }

                foreach (IOperation child in operation.DescendantsAndSelf())
                {
                    if (ReferenceEquals(child, operation) || seen.Add(child))
                    {
                        CheckOperation(child);
                    }
                }
            }
        }

        private void CheckOperation(IOperation operation)
        {
            // The types of expressions are checked from the syntax (an omitted optional argument is an implicit literal of the parameter type: not the script's own use).
            SyntaxNode node = operation.Syntax;
            switch (operation)
            {
                case IInvocationOperation invocation:
                    CheckSymbol(invocation.TargetMethod, node);
                    CheckRecursion(invocation.TargetMethod, operation, invocation.TargetMethod.MethodKind == MethodKind.DelegateInvoke ? ReferencedSymbol(invocation.Instance) : null);
                    break;
                case IObjectCreationOperation { Constructor: { } constructor }:
                    CheckSymbol(constructor, node);
                    break;
                case IConversionOperation { OperatorMethod: { } conversion }:
                    CheckSymbol(conversion, node);
                    CheckRecursion(conversion, operation, null);
                    break;
                case IBinaryOperation { OperatorMethod: { } binary }:
                    CheckSymbol(binary, node);
                    CheckRecursion(binary, operation, null);
                    break;
                case IUnaryOperation { OperatorMethod: { } unary }:
                    CheckSymbol(unary, node);
                    CheckRecursion(unary, operation, null);
                    break;
                case IPropertyReferenceOperation property:
                    CheckSymbol(property.Property, node);
                    CheckRecursion(property.Property, operation, null);
                    break;
                case IFieldReferenceOperation field:
                    CheckSymbol(field.Field, node);
                    break;
                case IEventReferenceOperation @event:
                    CheckSymbol(@event.Event, node);
                    break;
                case IMethodReferenceOperation method:
                    CheckSymbol(method.Method, node);
                    break;
                case IForEachLoopOperation when node is CommonForEachStatementSyntax loop:
                    CheckForEach(loop);
                    break;
            }

            // Writes are read from the operation tree: assignment, compound assignment, ??=, ++ and --, and every target of a deconstruction.
            switch (operation)
            {
                case IDeconstructionAssignmentOperation deconstruction:
                    if (node is AssignmentExpressionSyntax assignmentSyntax)
                    {
                        CheckDeconstruction(Model.GetDeconstructionInfo(assignmentSyntax), node);
                    }

                    CheckWrite(deconstruction.Target);
                    break;
                case IAssignmentOperation assignment:
                    CheckWrite(assignment.Target);
                    break;
                case IIncrementOrDecrementOperation increment:
                    CheckWrite(increment.Target);
                    break;
            }
        }

        private void CheckForEach(CommonForEachStatementSyntax loop)
        {
            ForEachStatementInfo info = Model.GetForEachStatementInfo(loop);
            CheckSymbol(info.GetEnumeratorMethod, loop);
            CheckSymbol(info.MoveNextMethod, loop);
            CheckSymbol(info.CurrentProperty, loop);
            CheckSymbol(info.DisposeMethod, loop);
            if (loop is ForEachVariableStatementSyntax variable)
            {
                CheckDeconstruction(Model.GetDeconstructionInfo(variable), loop);
            }
        }

        private void CheckDeconstruction(DeconstructionInfo info, SyntaxNode node)
        {
            CheckSymbol(info.Method, node);
            foreach (DeconstructionInfo nested in info.Nested)
            {
                CheckDeconstruction(nested, node);
            }
        }

        private void CheckWrite(IOperation? target)
        {
            switch (target)
            {
                case IPropertyReferenceOperation property:
                    CheckWrittenProperty(property);
                    break;
                case ITupleOperation tuple:
                    foreach (IOperation element in tuple.Elements)
                    {
                        CheckWrite(element);
                    }

                    break;
                case IDeclarationExpressionOperation declaration:
                    CheckWrite(declaration.Expression);
                    break;
                case IConversionOperation conversion:
                    CheckWrite(conversion.Operand);
                    break;
            }
        }

        private void CheckWrittenProperty(IPropertyReferenceOperation reference)
        {
            IPropertySymbol property = reference.Property;
            INamedTypeSymbol? owner = property.ContainingType;
            if (owner is null || SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, _compilation.Assembly))
            {
                return;
            }

            string ns = NamespaceOf(owner.OriginalDefinition);
            string ownerName = owner.OriginalDefinition.Name;

            // CultureInfo.CurrentCulture, DefaultThreadCurrentCulture and the number or date format of the current culture are process-wide: a write is refused
            // wherever it hides (assignment, deconstruction, compound). Setting a member of an object the script has just created, in an initializer, is fine.
            bool freshObject = IsInitializerOfNewGlobalizationObject(reference);
            if (IsNamespace(ns, "System.Globalization") && !freshObject)
            {
                Add("persistence", ScriptRuleGroup.Programs, reference.Syntax.GetLocation(), Refused(property, "it changes the culture or the number format of the process"));
                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI", StringComparison.Ordinal) && string.Equals(ownerName, "UIDocument", StringComparison.Ordinal))
            {
                Add("uidocument", ScriptRuleGroup.Programs, reference.Syntax.GetLocation(), Refused(property, "a script may only read the active view, not change it"));
            }
        }

        // True only for `new NumberFormatInfo { Member = ... }`: the receiver is the object creation of a System.Globalization type itself. A nested initializer
        // (`new W { NF = { Member = ... } }`) writes into an object that already exists (a property of a script type may return the current culture's format).
        private static bool IsInitializerOfNewGlobalizationObject(IPropertyReferenceOperation reference)
        {
            if (reference.Instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver })
            {
                return false;
            }

            IOperation? initializer = reference.Parent;
            while (initializer is not null and not IObjectOrCollectionInitializerOperation)
            {
                initializer = initializer.Parent;
            }

            return initializer?.Parent is IObjectCreationOperation { Type: INamedTypeSymbol created } && IsNamespace(NamespaceOf(created.OriginalDefinition), "System.Globalization");
        }

        // The symbol a delegate is held in (a local, a field, a property), to see a lambda that calls itself through it.
        private static ISymbol? ReferencedSymbol(IOperation? operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return operation switch
            {
                ILocalReferenceOperation local => local.Local,
                IFieldReferenceOperation field => field.Field,
                IPropertyReferenceOperation property => property.Property,
                _ => null,
            };
        }

        // Direct self-recursion: a method, local function, lambda (through the variable that holds it), property or operator that uses itself. Unbounded recursion
        // overflows the stack, which kills Revit and cannot be caught (ADR 0027, honest limits). Mutual recursion through several methods is not detected.
        private void CheckRecursion(ISymbol? target, IOperation operation, ISymbol? delegateHolder)
        {
            if (target is null)
            {
                return;
            }

            ISymbol original = target.OriginalDefinition;
            foreach (SyntaxNode ancestor in operation.Syntax.Ancestors())
            {
                bool recursive = false;
                switch (ancestor)
                {
                    case AnonymousFunctionExpressionSyntax lambda when delegateHolder is not null:
                        recursive = HeldBy(lambda) is { } holder && SymbolEqualityComparer.Default.Equals(holder.OriginalDefinition, delegateHolder.OriginalDefinition);
                        break;
                    case BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax:
                        ISymbol? declared = Model.GetDeclaredSymbol(ancestor);
                        recursive = declared is not null
                            && (SymbolEqualityComparer.Default.Equals(declared.OriginalDefinition, original)
                                || (declared is IMethodSymbol { AssociatedSymbol: { } associated } && SymbolEqualityComparer.Default.Equals(associated.OriginalDefinition, original)));
                        break;
                }

                if (recursive)
                {
                    Add("recursion", ScriptRuleGroup.Programs, operation.Syntax.GetLocation(), Refused(target, "it calls itself: unbounded recursion overflows the stack and closes Revit, so use a loop or an explicit stack"));
                    return;
                }
            }
        }

        // The variable, field or property a lambda is assigned to.
        private ISymbol? HeldBy(AnonymousFunctionExpressionSyntax lambda)
        {
            SyntaxNode? parent = lambda.Parent;
            while (parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
            {
                parent = parent.Parent;
            }

            return parent switch
            {
                AssignmentExpressionSyntax assignment => Model.GetSymbolInfo(assignment.Left).Symbol,
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } => Model.GetDeclaredSymbol(declarator),
                _ => null,
            };
        }

        private static bool IsPlainJsonValue(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                return nullable.TypeArguments.Length == 1 && IsPlainJsonValue(nullable.TypeArguments[0]);
            }

            if (type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16
                or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_String or SpecialType.System_DateTime)
            {
                return true;
            }

            return type is INamedTypeSymbol named
                && ((string.Equals(NamespaceOf(named), "System", StringComparison.Ordinal) && named.Name is "Guid" or "DateTimeOffset" or "TimeSpan")
                    || IsNamespace(NamespaceOf(named), "System.Text.Json.Nodes"));
        }

        private static string Refused(ISymbol symbol, string reason) =>
            "'" + symbol.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) + "' is not allowed in a script (" + reason + ")";

        private bool IsTypeAllowed(INamedTypeSymbol type, out ScriptRuleGroup group, out string reason)
        {
            group = ScriptRuleGroup.Programs;
            reason = "it is not on the allow-list";
            string ns = NamespaceOf(type.OriginalDefinition);
            string name = type.OriginalDefinition.Name;

            if (string.Equals(ns, "System.IO", StringComparison.Ordinal) && string.Equals(name, "Path", StringComparison.Ordinal))
            {
                return true;
            }

            if (IsNamespace(ns, "System.IO") || IsNamespace(ns, "System.Net") || IsNamespace(ns, "System.Xml"))
            {
                group = ScriptRuleGroup.FilesAndNetwork;
                reason = "files and network need the user's permission";
                return _policy.AllowFilesAndNetwork;
            }

            if (ns.Length == 0)
            {
                return false;
            }

            if (string.Equals(ns, "System", StringComparison.Ordinal))
            {
                return SystemTypes.Contains(name) || IsException(type.OriginalDefinition);
            }

            if (string.Equals(ns, "System.Linq", StringComparison.Ordinal))
            {
                return LinqTypes.Contains(name);
            }

            if (string.Equals(ns, "System.Threading", StringComparison.Ordinal))
            {
                return string.Equals(name, "CancellationToken", StringComparison.Ordinal);
            }

            if (string.Equals(ns, "System.Runtime.CompilerServices", StringComparison.Ordinal))
            {
                return string.Equals(name, "DefaultInterpolatedStringHandler", StringComparison.Ordinal);
            }

            if (string.Equals(ns, "System.Text.Json", StringComparison.Ordinal))
            {
                INamedTypeSymbol outermost = type.OriginalDefinition;
                while (outermost.ContainingType is { } outer)
                {
                    outermost = outer;
                }

                reason = "JsonSerializer and its options read and write the properties of any object by reflection";
                return JsonTypes.Contains(outermost.Name);
            }

            if (IsNamespace(ns, "System.Text.Json.Serialization"))
            {
                reason = "serialization reads and writes the properties of any object by reflection";
                return false;
            }

            if (string.Equals(ns, "System.Text", StringComparison.Ordinal) || IsNamespace(ns, "System.Text.Json.Nodes") || IsNamespace(ns, "System.Text.RegularExpressions")
                || IsNamespace(ns, "System.Globalization") || IsNamespace(ns, "System.Collections") || string.Equals(ns, "System.Numerics", StringComparison.Ordinal))
            {
                return true;
            }

            if (ns.StartsWith("Autodesk.Revit.", StringComparison.Ordinal))
            {
                if (name.Contains("Registry", StringComparison.Ordinal))
                {
                    reason = "it registers things that outlive the script";
                    return false;
                }

                if (RevitIoTypes.Contains(name) || name.StartsWith("ExternalResource", StringComparison.Ordinal) || name.StartsWith("ExternalData", StringComparison.Ordinal))
                {
                    group = ScriptRuleGroup.FilesAndNetwork;
                    reason = "files, links and external resources need the user's permission";
                    return _policy.AllowFilesAndNetwork;
                }

                if (string.Equals(ns, "Autodesk.Revit.DB.ExtensibleStorage", StringComparison.Ordinal) && name is "SchemaBuilder" or "FieldBuilder")
                {
                    group = ScriptRuleGroup.FilesAndNetwork;
                    reason = "it writes hidden persistent data into the model and needs the user's permission";
                    return _policy.AllowFilesAndNetwork;
                }
            }

            if (IsNamespace(ns, "Autodesk.Revit.DB"))
            {
                return !IsNamespace(ns, "Autodesk.Revit.DB.Events");
            }

            if (IsNamespace(ns, "Autodesk.Revit.Exceptions") || IsNamespace(ns, "Autodesk.Revit.Creation") || IsNamespace(ns, "Autodesk.Revit.ApplicationServices")
                || IsNamespace(ns, "Autodesk.Revit.Utility") || IsNamespace(ns, "Autodesk.Revit.UI.Selection"))
            {
                return true;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI", StringComparison.Ordinal))
            {
                reason = "this Revit UI type can show windows";
                return UiTypes.Contains(name);
            }

            return false;
        }

        private void CheckMember(ISymbol symbol, INamedTypeSymbol owner, SyntaxNode node)
        {
            if (SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, _compilation.Assembly))
            {
                return;
            }

            string ns = NamespaceOf(owner.OriginalDefinition);
            string ownerName = owner.OriginalDefinition.Name;
            string member = symbol.Name;

            if (string.Equals(ns, "System", StringComparison.Ordinal) && string.Equals(ownerName, "Type", StringComparison.Ordinal) && !TypeMembers.Contains(member))
            {
                Add("member", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "reflection on types"));
                return;
            }

            if (string.Equals(ns, "System.Threading", StringComparison.Ordinal) && !TokenMembers.Contains(member))
            {
                Add("member", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "threading"));
                return;
            }

            if (owner.TypeKind == TypeKind.Delegate && member is "BeginInvoke" or "EndInvoke" or "DynamicInvoke")
            {
                Add("member", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "asynchronous or dynamic invocation"));
                return;
            }

            if (PersistenceMember.IsMatch(member) && !symbol.IsOverride)
            {
                Add("persistence", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "it registers things that outlive the script"));
                return;
            }

            // JsonValue.Create<T> and JsonArray.Add<T> serialize any object by reflection: only plain values and JSON nodes may be passed.
            if (IsNamespace(ns, "System.Text.Json.Nodes") && symbol is IMethodSymbol { IsGenericMethod: true } generic && generic.TypeArguments.Any(t => !IsPlainJsonValue(t)))
            {
                Add("allowlist", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "it serializes an object by reflection: pass a string, a number or a JSON node"));
                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI", StringComparison.Ordinal) && string.Equals(ownerName, "UIDocument", StringComparison.Ordinal) && !UiDocumentMembers.Contains(member))
            {
                Add("uidocument", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "it waits for the user or outlives the script: only Selection, ActiveView, ActiveGraphicalView, ShowElements, Document and RefreshActiveView are allowed"));
                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI.Selection", StringComparison.Ordinal) && string.Equals(ownerName, "Selection", StringComparison.Ordinal) && !SelectionMembers.Contains(member))
            {
                Add("uidocument", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "it waits for the user to pick: only GetElementIds and SetElementIds are allowed on the selection"));
                return;
            }

            if ((string.Equals(ns, "Autodesk.Revit.DB.ExtensibleStorage", StringComparison.Ordinal) && StorageWriteMember.IsMatch(member))
                || (string.Equals(ns, "Autodesk.Revit.DB", StringComparison.Ordinal) && ElementEntityWriteMember.IsMatch(member)))
            {
                Add("extensible-storage", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "it writes hidden persistent data into the model"));
                return;
            }

            if (string.Equals(ns, "System.IO", StringComparison.Ordinal) && string.Equals(ownerName, "Path", StringComparison.Ordinal) && RefusedPathMembers.Contains(member))
            {
                Add("path", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "it reads the file system or the machine"));
                return;
            }

            if (string.Equals(ns, "System.Text.RegularExpressions", StringComparison.Ordinal) && string.Equals(ownerName, "Regex", StringComparison.Ordinal)
                && symbol is IMethodSymbol regexMethod && (regexMethod.MethodKind == MethodKind.Constructor || regexMethod.IsStatic) && !RegexSafeStatics.Contains(member)
                && !RegexCallIsBounded(regexMethod, node))
            {
                Add("regex", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "a regular expression needs a TimeSpan match timeout that is not infinite (or a constant RegexOptions.NonBacktracking)"));
                return;
            }

            // A settable string property named like a path or a file is refused wherever it appears, read or written, deconstruction included.
            if (symbol is IPropertySymbol { SetMethod: not null, Type.SpecialType: SpecialType.System_String } fileProperty && FileParameterName.IsMatch(fileProperty.Name))
            {
                Add("file-property", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "it is a file name or path that can be set"));
                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI", StringComparison.Ordinal) && string.Equals(ownerName, "TaskDialog", StringComparison.Ordinal))
            {
                if (!(symbol is IMethodSymbol { IsStatic: true, MethodKind: MethodKind.Ordinary } && string.Equals(member, "Show", StringComparison.Ordinal)))
                {
                    Add("taskdialog", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "only the static TaskDialog.Show is allowed"));
                }

                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.ApplicationServices", StringComparison.Ordinal) && ownerName is "Application" or "ControlledApplication")
            {
                if (string.Equals(member, "Documents", StringComparison.Ordinal))
                {
                    Add("cross-document", ScriptRuleGroup.Programs, node.GetLocation(), Refused(symbol, "it reaches every open document"));
                }
                else if (!InfoApplicationMembers.Contains(member) && !symbol.IsOverride && symbol is not IMethodSymbol { MethodKind: not MethodKind.Ordinary })
                {
                    Add("revit-application", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "only the version, the language and Create are allowed on the Revit application"));
                }

                return;
            }

            if (string.Equals(ns, "Autodesk.Revit.UI", StringComparison.Ordinal) && string.Equals(ownerName, "UIApplication", StringComparison.Ordinal) && !UiApplicationMembers.Contains(member))
            {
                Add("revit-application", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "only ActiveUIDocument and Application are allowed on UIApplication"));
                return;
            }

            if (ns.StartsWith("Autodesk.Revit.", StringComparison.Ordinal) && symbol is IMethodSymbol or IPropertySymbol)
            {
                bool ioName = RevitIoMember.IsMatch(member);
                bool ioParameter = symbol is IMethodSymbol m
                    && m.Parameters.Any(p => (p.Type.SpecialType == SpecialType.System_String && FileParameterName.IsMatch(p.Name))
                        || p.Type.Name is "ModelPath" or "ExternalResourceReference"
                        || string.Equals(p.Type.OriginalDefinition.ToDisplayString(), "System.Collections.Generic.IDictionary<TKey, TValue>", StringComparison.Ordinal) && p.Type is INamedTypeSymbol { TypeArguments.Length: 2 } d
                            && d.TypeArguments.All(t => t.SpecialType == SpecialType.System_String));
                if (ioName || ioParameter)
                {
                    Add("revit-file", ScriptRuleGroup.FilesAndNetwork, node.GetLocation(), Refused(symbol, "it reads or writes a file, links a file, prints, syncs, or uses the cloud"));
                }
            }
        }
    }
}
