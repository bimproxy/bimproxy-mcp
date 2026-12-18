// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Tests;

/// <summary>
/// Architecture rules of the project (see docs/contributing/architecture.md), enforced on the source tree so that a change can
/// never break them silently.
/// </summary>
public sealed class RepositoryRulesTests
{
    private static readonly string Root = FindRoot();

    [Theory]
    [InlineData("BIMproxy.Contracts")]
    [InlineData("BIMproxy.Core")]
    [InlineData("BIMproxy.Transport")]
    [InlineData("BIMproxy.Server")]
    public void Revit_independent_projects_never_reference_the_revit_api(string project)
    {
        string csproj = File.ReadAllText(Path.Combine(Root, "src", project, project + ".csproj"));

        csproj.Should().NotContain("Revit.props").And.NotContain("Nice3point").And.NotContain("BIMproxy.Revit");
    }

    [Fact]
    public void Revit_version_symbols_appear_only_in_compatibility_folders()
    {
        string[] offenders = SourceFiles()
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"#\s*(if|elif)\b[^\r\n]*\bREVIT20\d\d"))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "Compatibility" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();

        offenders.Should().BeEmpty();
    }

    [Fact]
    public void Network_code_lives_only_in_the_opt_in_update_check()
    {
        // ADR 0029: BIMproxy has no network at run time, except the update notice the user turns on (one fixed GET).
        string allowed = Path.Combine("src", "BIMproxy.Revit", "Updates", "UpdateCheckService.cs");
        var pattern = new Regex(
            @"using\s+System\.Net(\.(Http|Sockets|WebSockets|Mail|NetworkInformation)[\w.]*)?\s*;"
            + @"|\bSystem\.Net\.(Http|Sockets|WebSockets|Mail|NetworkInformation)\."
            + @"|\bnew\s+(HttpClient|HttpClientHandler|SocketsHttpHandler|WebClient|TcpClient|UdpClient|TcpListener|Socket|ClientWebSocket|SmtpClient|Ping)\s*\("
            + @"|\b(WebRequest|HttpWebRequest|Dns)\.");

        string[] offenders = SourceFiles()
            .Where(f => !f.EndsWith(allowed, StringComparison.OrdinalIgnoreCase))
            .Where(f => pattern.IsMatch(File.ReadAllText(f)))
            .ToArray();

        offenders.Should().BeEmpty("only the opt-in update check may use the network (docs/adr/0029-update-notice.md)");
        File.ReadAllText(Path.Combine(Root, allowed)).Should().Contain("UpdateEndpoint.LatestReleaseApi").And.Contain("AllowAutoRedirect = false");
    }

    [Fact]
    public void No_empty_catch_blocks()
    {
        string[] offenders = SourceFiles()
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"catch(\s*\([^)]*\))?\s*\{\s*\}"))
            .ToArray();

        offenders.Should().BeEmpty("every catch block must handle, log or explain why the exception is ignored");
    }

    [Fact]
    public void Content_sent_to_the_ai_is_built_only_by_the_egress_filter()
    {
        // MCP content is created in exactly one place (the egress filter); the server only maps it to SDK types.
        string[] allowed =
        [
            Path.Combine("src", "BIMproxy.Core", "Privacy", "EgressFilter.cs"),
            Path.Combine("src", "BIMproxy.Contracts", "Ipc", "IpcMessages.cs"),
            Path.Combine("src", "BIMproxy.Server", "Tools", "ToolCallBridge.cs"),

            // Prompt texts are fixed texts of BIMproxy plus argument values typed by the user: never model data (ADR 0023).
            Path.Combine("src", "BIMproxy.Server", "Prompts", "BimproxyPrompts.cs"),
        ];
        var pattern = new Regex(@"new\s+(ToolCallResult|ContentBlock|TextContentBlock|ImageContentBlock|CallToolResult|AudioContentBlock|EmbeddedResourceBlock)\s*\(|ContentBlock\.(FromText|FromImage)\s*\(|ImageContentBlock\.FromBytes\s*\(|new\s+(CallToolResult|TextContentBlock)\s*\{");

        string[] offenders = SourceFiles()
            .Where(f => pattern.IsMatch(File.ReadAllText(f)))
            .Where(f => !allowed.Any(a => f.EndsWith(a, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        offenders.Should().BeEmpty("everything sent to the AI must go through BIMproxy.Core.Privacy.EgressFilter (docs/adr/0016-anonymization.md)");
    }

    [Fact]
    public void Model_text_is_always_created_with_an_explicit_data_class()
    {
        string[] offenders = SourceFiles()
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"new\s+ModelText\(\s*[^,()]+,\s*[^,()]+\)"))
            .ToArray();

        offenders.Should().BeEmpty("a model text without data class would be treated as FreeText silently; state the class");
    }

    [Fact]
    public void Pre_filtered_model_text_is_created_only_by_the_script_handler()
    {
        // isFiltered:true makes the egress filter write the text as it is: only the producer that filtered it leaf by leaf may say so.
        string allowed = Path.Combine("src", "BIMproxy.Revit", "Expert", "ExecuteCsharpHandler.cs");
        string modelTextFile = Path.Combine("src", "BIMproxy.Contracts", "Model", "ModelText.cs");

        string[] offenders = SourceFiles()
            .Where(f => !f.EndsWith(allowed, StringComparison.OrdinalIgnoreCase) && !f.EndsWith(modelTextFile, StringComparison.OrdinalIgnoreCase))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"isFiltered\s*:\s*(?!false\b)"))
            .ToArray();

        offenders.Should().BeEmpty("a pre-filtered ModelText bypasses the egress filter; only ExecuteCsharpHandler filters its output itself");
    }

    [Fact]
    public void The_addin_log_never_receives_exception_messages_or_direct_appends()
    {
        // Exception messages may embed model text or user paths: the add-in log gets the exception type only.
        string[] revitFiles = SourceFiles()
            .Where(f => f.Contains(Path.DirectorySeparatorChar + "BIMproxy.Revit" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();

        string[] messages = revitFiles
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bLog[A-Z]\w*\([^;]*\.Message\b"))
            .ToArray();
        messages.Should().BeEmpty("log calls pass the exception type, never its message");

        string[] appends = revitFiles
            .Where(f => !f.EndsWith("FileLoggerProvider.cs", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"AppendAllText|\""addin-"))
            .ToArray();
        appends.Should().BeEmpty("the add-in log is written through FileLoggerProvider (rolling, retention, ACL)");
    }

    [Fact]
    public void The_server_does_not_run_with_invariant_globalization()
    {
        // Accent folding of the privacy filter needs the platform's Unicode data (PrivacySelfCheck).
        File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Server", "BIMproxy.Server.csproj"))
            .Should().NotContain("<InvariantGlobalization>true");
    }

    [Fact]
    public void Pane_id_of_the_loader_matches_the_ui()
    {
        string loader = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit.Loader", "ShowPaneCommand.cs"));
        string ui = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit.UI", "PaneIds.cs"));

        string loaderGuid = Regex.Match(loader, "PaneGuid = \"([0-9a-f-]+)\"").Groups[1].Value;
        string uiGuid = Regex.Match(ui, "MainGuid = \"([0-9a-f-]+)\"").Groups[1].Value;

        loaderGuid.Should().NotBeEmpty().And.Be(uiGuid);
    }

    [Fact]
    public void Generated_tool_reference_is_up_to_date_marker_present()
    {
        File.ReadAllText(Path.Combine(Root, "docs", "reference", "tools", "README.md")).Should().Contain("Generated by `BIMproxy.Server --print-tools-markdown`");
    }

    [Fact]
    public void Views_outside_themes_never_use_literal_hex_colours_or_numeric_font_sizes()
    {
        string uiRoot = Path.Combine(Root, "src", "BIMproxy.Revit.UI");
        string[] xamlFiles = Directory.GetFiles(uiRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "Themes" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();

        xamlFiles.Should().NotBeEmpty();

        string[] hexOffenders = xamlFiles
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?\b"))
            .ToArray();
        hexOffenders.Should().BeEmpty("all colours must come from Themes/Tokens.{{Light,Dark}}.xaml (docs/contributing/ui-design.md §2)");

        string[] fontSizeOffenders = xamlFiles
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"FontSize\s*=\s*""\s*\d"))
            .ToArray();
        fontSizeOffenders.Should().BeEmpty("all font sizes must come from Themes/Tokens.*.xaml (docs/contributing/ui-design.md §2)");
    }

    [Fact]
    public void Every_owned_source_file_carries_the_licence_header()
    {
        // ADR 0026: C#, PowerShell, XAML, Inno Setup, MSBuild and YAML files start with the copyright and SPDX lines
        // (only the comment syntax differs). Generated files are excluded.
        string[] extensions = [".cs", ".ps1", ".psm1", ".xaml", ".iss", ".props", ".csproj", ".yml", ".yaml"];
        string[] generatedSuffixes = [".g.cs", ".designer.cs"];
        const string Copyright = "Copyright 2026 The BIMproxy Authors";
        const string Spdx = "SPDX-License-Identifier: Apache-2.0";

        var offenders = new System.Collections.Generic.List<string>();
        foreach (string tracked in TrackedFiles())
        {
            if (!extensions.Contains(Path.GetExtension(tracked), StringComparer.OrdinalIgnoreCase)
                || generatedSuffixes.Any(s => tracked.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            string path = Path.Combine(Root, tracked.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                continue;
            }
            string[] firstLines = File.ReadLines(path).Take(4).ToArray();
            if (!firstLines.Any(l => l.Contains(Copyright, StringComparison.Ordinal))
                || !firstLines.Any(l => l.Contains(Spdx, StringComparison.Ordinal)))
            {
                offenders.Add(tracked);
            }
        }

        offenders.Should().BeEmpty("every source file we own starts with '{0}' and '{1}' (docs/adr/0026-licence-and-ownership.md)", Copyright, Spdx);
    }

    [Fact]
    public void Licence_and_governance_files_are_present_and_shipped_with_the_package()
    {
        File.ReadAllText(Path.Combine(Root, "LICENSE")).Should().Contain("Apache License").And.Contain("Version 2.0, January 2004");
        string notice = File.ReadAllText(Path.Combine(Root, "NOTICE")).ReplaceLineEndings("\n");
        notice.Should().StartWith("BIMproxy\nCopyright 2026 The BIMproxy Authors\nhttps://bimproxy.com\nhttps://github.com/bimproxy/bimproxy-mcp\n");
        notice.Should().Contain("ModelContextProtocol").And.Contain("Permission is hereby granted").And.Contain("Apache License");
        File.ReadAllText(Path.Combine(Root, "CITATION.cff")).Should().Contain("cff-version: 1.2.0").And.Contain("license: Apache-2.0");
        File.ReadAllText(Path.Combine(Root, ".github", "CONTRIBUTING.md")).Should().Contain("Developer Certificate of Origin");
        File.Exists(Path.Combine(Root, "docs", "trademarks.md")).Should().BeTrue();
        File.ReadAllText(Path.Combine(Root, "packaging", "BIMproxy.iss")).Should().Contain("NOTICE.txt");
        File.ReadAllText(Path.Combine(Root, "scripts", "package.ps1")).Should().Contain("@('LICENSE', 'NOTICE')");
        File.Exists(Path.Combine(Root, "docs", "CLA.md")).Should().BeFalse("contributions use the DCO (ADR 0028)");
        File.Exists(Path.Combine(Root, "packaging", "LICENSE-BETA.txt")).Should().BeFalse("the package ships LICENSE and NOTICE (ADR 0026)");

        string package = File.ReadAllText(Path.Combine(Root, "scripts", "package.ps1"));
        package.Should().Contain("'LICENSE', 'NOTICE'").And.NotContain("LICENSE-BETA");
        // No licence acceptance page (Apache-2.0 needs none): the files are installed next to the uninstaller instead.
        File.ReadAllText(Path.Combine(Root, "packaging", "BIMproxy.iss")).Should().Contain("DestName: \"LICENSE.txt\"").And.NotContain("LicenseFile=");
    }

    // ----- Public hygiene: the public repository is the tracked tree minus the exclusion list kept in the scripts folder -----
    //
    // The exclusion list is the single source of truth (the export script reads the same file). The rules below
    // describe the exported tree, so every forbidden word is assembled from pieces: this file must pass its own rules.

    [Fact]
    public void The_public_exclusion_list_names_the_internal_paths()
    {
        Assert.SkipUnless(File.Exists(ExclusionFile), "the public tree has no exclusion list");

        string[] patterns = ExclusionPatterns();
        string docs = "docs/";
        string[] expected = [docs + "tasks/x", docs + "status/x", docs + "spec/x", docs + "acceptance/x", docs + "review-" + "checklist.md", "AGENTS" + ".md", ".clau" + "de/settings.json"];

        foreach (string path in expected)
        {
            IsExcluded(path, patterns).Should().BeTrue(path + " is internal and must be matched by the exclusion list");
        }

        IsExcluded("docs/adr/0001-x.md", patterns).Should().BeFalse("the ADRs are public");
        IsExcluded("README.md", patterns).Should().BeFalse();
    }

    [Fact]
    public void Public_files_never_point_to_the_internal_files_that_are_not_published()
    {
        Assert.SkipUnless(File.Exists(ExclusionFile), "the public tree has no exclusion list");

        // A public file that names an excluded path would be a dead pointer for every reader (paths are lower case, so the match is exact). The ignore files legitimately
        // name ignored paths; the exclusion list and the export script are themselves excluded. A pattern with a wildcard
        // filters content out of a folder that stays public: naming the folder is fine, naming a bench report in it is not.
        string[] skipped = [".gitignore", ".gitattributes"];
        string[] tokens = ExclusionPatterns().Where(p => p.IndexOfAny(['*', '?']) < 0).Select(p => p.TrimEnd('/')).Distinct(StringComparer.Ordinal).ToArray();
        var benchReport = new Regex(@"evals/reports/(?:\d{4}-\d{2}-\d{2}-|README\.md)");

        var offenders = new List<string>();
        foreach ((string tracked, string text) in PublicTextFiles())
        {
            if (skipped.Contains(tracked, StringComparer.Ordinal))
            {
                continue;
            }

            string content = text.Replace('\\', '/');
            string? hit = tokens.FirstOrDefault(t => content.Contains(t, StringComparison.Ordinal)) ?? (benchReport.IsMatch(content) ? "a bench report" : null);
            if (hit is not null)
            {
                offenders.Add(tracked + " -> " + hit);
            }
        }

        string.Join(Environment.NewLine, offenders).Should().BeEmpty("public files must not point to internal files that are not part of the public repository");
    }

    // Files that register or document the supported MCP clients.
    private static readonly string[] ClientFiles =
    [
        "packaging/install", "packaging/uninstall.ps1", "packaging/restart-apps.ps1", "packaging/BIMproxy.iss", "docs/clients", "docs/install", "docs/fr/", "README",
        "CHANGELOG.md", "tests/BIMproxy.Core.Tests/ClientRegistrationTests.cs",
        "tests/BIMproxy.Server.Tests/ClientHandshakeTests.cs", "tests/BIMproxy.Core.Tests/PackagingTests.cs",
        "tests/BIMproxy.Core.Tests/SetupDesignTests.cs", "tests/BIMproxy.Core.Tests/SetupRestartAppsTests.cs",
    ];

    [Fact]
    public void Public_files_hold_no_planning_reference_user_path_or_personal_name()
    {
        Assert.SkipUnless(File.Exists(ExclusionFile), "the public tree has no exclusion list");

        // Fictional profile folders used as data by the path-masking tests. Any other profile folder is a real user path.
        string fictionalProfiles = "Jean|jean\\.canari|a|user|username|you|name|Public";
        (string Name, Regex Pattern)[] rules =
        [
            ("planning reference", new Regex(@"\b(?:LOT[-_ ]?|Lot)\d+")),
            ("lot reference", new Regex(@"\b(?:[Ll]ots? P-?\d+|LOT-P\d+|P-\d{2}[a-z]?)\b")),
            // Work-package vocabulary: lettered work packages, work-package reports, internal task numbers (evaluations are named by file stem) and run-name prefixes.
            ("work package reference", new Regex(@"\b[Ll]ot [A-Z]\b|(?i:\blot\s+report|(?<![-\w])tasks?\s+\d+|\bwave[-])")),
            ("management role", new Regex(@"\bC" + "EO\\b")),
            ("agent name", new Regex("Anti" + "gravity", RegexOptions.IgnoreCase)),
            // Atomic groups: a path written in JSON doubles its backslashes and stays a placeholder before "<".
            ("user path", new Regex(@"[A-Za-z]:(?>\\+)Users(?>\\+)(?!(" + fictionalProfiles + @")\\)(?!<)", RegexOptions.IgnoreCase)),
            ("personal name", new Regex(@"\b(" + "Ax" + "el|ake" + "usel)\\b", RegexOptions.IgnoreCase)),
        ];

        var offenders = new List<string>();
        foreach ((string tracked, string text) in PublicTextFiles())
        {
            // The first-name dictionary of the anonymizer is data, not an author.
            if (tracked.StartsWith("src/BIMproxy.Core/Privacy/Data/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach ((string name, Regex pattern) in rules)
            {
                // That assistant is a supported MCP client: it may be named where clients are installed and documented.
                if (name == "agent name" && ClientFiles.Any(prefix => tracked.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (pattern.IsMatch(text))
                {
                    offenders.Add(tracked + " -> " + name);
                }
            }
        }

        string.Join(Environment.NewLine, offenders).Should().BeEmpty("the public tree holds no planning vocabulary, user path or personal name");
    }

    [Fact]
    public void Public_files_do_not_use_the_former_product_name_outside_the_legacy_list()
    {
        Assert.SkipUnless(File.Exists(ExclusionFile), "the public tree has no exclusion list");

        // Identifiers the product must still recognize: the migration of the former data folder and its tests.
        string[] allowedFiles =
        [
            "src/BIMproxy.Core/Settings/LegacyDataMigration.cs",
            "tests/BIMproxy.Core.Tests/Settings/LegacyDataMigrationTests.cs",
        ];
        string former = "bim" + "node";
        string[] patterns = ExclusionPatterns();

        var offenders = new List<string>();
        foreach (string tracked in TrackedFiles().Where(f => !IsExcluded(f, patterns)))
        {
            if (tracked.Contains(former, StringComparison.OrdinalIgnoreCase))
            {
                offenders.Add(tracked + " (file name)");
            }
        }

        foreach ((string tracked, string text) in PublicTextFiles())
        {
            if (!allowedFiles.Contains(tracked, StringComparer.Ordinal) && text.Contains(former, StringComparison.OrdinalIgnoreCase))
            {
                offenders.Add(tracked);
            }
        }

        string.Join(Environment.NewLine, offenders).Should().BeEmpty("the product is named BIMproxy; only the legacy list may keep the former name");
    }

    [Fact]
    public void Tracked_revit_models_embed_no_user_path_and_no_personal_name()
    {
        // Revit stores paths and the Windows user name inside the binary, as ASCII and as UTF-16. A Git LFS pointer
        // (object not downloaded) cannot be scanned and is ignored. The models come from the generate-test-models script.
        (string Label, byte[] Bytes, bool IgnoreCase)[] needles =
        [
            ("user path", Encoding.ASCII.GetBytes(@"c:\" + @"users\"), true),
            ("user path (UTF-16)", Encoding.Unicode.GetBytes(@"c:\" + @"users\"), true),
            ("personal name", Encoding.ASCII.GetBytes("Ax" + "el"), false),
            ("personal name (UTF-16)", Encoding.Unicode.GetBytes("Ax" + "el"), false),
            ("personal name", Encoding.ASCII.GetBytes("ake" + "usel"), true),
            ("personal name (UTF-16)", Encoding.Unicode.GetBytes("ake" + "usel"), true),
        ];

        var offenders = new List<string>();
        foreach (string tracked in TrackedFiles().Where(f => f.StartsWith("tests/models/", StringComparison.Ordinal)
            && (f.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase))))
        {
            string path = Path.Combine(Root, tracked.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                continue;
            }

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 1024 && Encoding.ASCII.GetString(bytes).StartsWith("version https://", StringComparison.Ordinal))
            {
                continue;
            }

            foreach ((string label, byte[] needle, bool ignoreCase) in needles)
            {
                if (IndexOf(bytes, needle, ignoreCase) >= 0)
                {
                    offenders.Add(tracked + " -> " + label);
                }
            }
        }

        string.Join(Environment.NewLine, offenders).Should().BeEmpty("the test models are regenerated neutrally (relative link paths, no user path)");
    }

    [Fact]
    public void Every_file_that_states_the_version_carries_the_version_of_the_build()
    {
        // Directory.Build.props is the only place that defines the version; every public file that repeats it must agree.
        // The release of 0.2.0 missed CITATION.cff and packaging/README.txt, so this test replaces the checklist.
        string props = File.ReadAllText(Path.Combine(Root, "Directory.Build.props"));
        Match prefix = Regex.Match(props, @"<VersionPrefix>\s*(\d+\.\d+\.\d+)\s*</VersionPrefix>");
        prefix.Success.Should().BeTrue("Directory.Build.props defines VersionPrefix");
        string v = prefix.Groups[1].Value;
        string name = Regex.Escape(v);
        var problems = new List<string>();

        void Require(string file, string pattern, string what)
        {
            string path = Path.Combine(Root, file.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                problems.Add(file + ": file not found");
                return;
            }

            string text = File.ReadAllText(path);
            if (!Regex.IsMatch(text, pattern, RegexOptions.Multiline))
            {
                problems.Add(file + ": " + what + " does not say " + v);
            }
        }

        void NoOtherDownloadName(string file)
        {
            string text = File.ReadAllText(Path.Combine(Root, file.Replace('/', Path.DirectorySeparatorChar)));
            foreach (Match m in Regex.Matches(text, @"bimproxy-(\d+\.\d+\.\d+)-(setup\.exe|win-x64\.zip)"))
            {
                if (m.Groups[1].Value != v)
                {
                    problems.Add(file + ": download name " + m.Value + " is not " + v);
                }
            }
        }

        foreach (string readme in new[] { "README.md", "docs/fr/README.md" })
        {
            Require(readme, @"^Version " + name + @"\.", "the \"Version x.y.z\" line");
            Require(readme, "bimproxy-" + name + "-setup.exe", "the installer name");
            Require(readme, "bimproxy-" + name + "-win-x64.zip", "the zip name");
            NoOtherDownloadName(readme);
        }

        foreach (string install in new[] { "docs/install.md", "docs/fr/install.md" })
        {
            Require(install, @"\A[^
]*
\s*
BIMproxy " + name + " ", "the first lines");
            Require(install, "bimproxy-" + name + "-setup.exe", "the installer name");
            Require(install, "bimproxy-" + name + "-win-x64.zip", "the zip name");
            NoOtherDownloadName(install);
        }

        Require(".github/SECURITY.md", @"\(currently " + name + @"\)", "\"currently x.y.z\"");
        Require("CITATION.cff", @"^version: " + name + @"\s*$", "version:");
        Require("packaging/README.txt", @"\A﻿?BIMproxy " + name + " - ", "the English title line");
        Require("packaging/README.txt", @"^BIMproxy " + name + " - gratuit", "the French title line");
        Require("packaging/README.txt", "bimproxy-" + name + "-setup.exe", "the installer name");
        Require("packaging/README.txt", "bimproxy-" + name + "-win-x64.zip", "the zip name");
        NoOtherDownloadName("packaging/README.txt");
        Require("CHANGELOG.md", @"\A(?:(?!^## \[\d).*
)*^## \[" + name + @"\] - \d{4}-\d{2}-\d{2}\s*$", "the latest dated heading");

        string.Join(Environment.NewLine, problems).Should().BeEmpty("a release must carry its version in every file that states it (Directory.Build.props is the source)");
    }

    private static string ExclusionFile => Path.Combine(Root, "scripts", "public-" + "exclude.txt");

    /// <summary>Patterns of the exclusion list: one path or glob per line, # starts a comment, a trailing slash means a folder.</summary>
    private static string[] ExclusionPatterns() =>
        File.ReadAllLines(ExclusionFile)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToArray();

    private static bool IsExcluded(string tracked, string[] patterns) => patterns.Any(p => GlobToRegex(p).IsMatch(tracked));

    /// <summary>"*" stays inside a folder, "**" crosses folders, a trailing slash or a plain name also covers everything below it.</summary>
    private static Regex GlobToRegex(string pattern)
    {
        bool folder = pattern.EndsWith('/');
        string core = pattern.TrimEnd('/');
        var regex = new StringBuilder("^");
        for (int i = 0; i < core.Length; i++)
        {
            char c = core[i];
            if (c == '*' && i + 1 < core.Length && core[i + 1] == '*')
            {
                regex.Append(".*");
                i++;
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        regex.Append(folder ? "/.*$" : "(/.*)?$");
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase);
    }

    /// <summary>Tracked text files that survive the exclusion list: what the public repository holds.</summary>
    private static IEnumerable<(string Tracked, string Text)> PublicTextFiles()
    {
        string[] patterns = ExclusionPatterns();
        foreach (string tracked in TrackedFiles())
        {
            if (IsExcluded(tracked, patterns))
            {
                continue;
            }

            string path = Path.Combine(Root, tracked.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                continue;
            }

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > 8 * 1024 * 1024 || Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0)
            {
                continue;
            }

            yield return (tracked, Encoding.UTF8.GetString(bytes));
        }
    }

    private static int IndexOf(byte[] haystack, byte[] needle, bool ignoreCase)
    {
        byte first = Fold(needle[0], ignoreCase);
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (Fold(haystack[i], ignoreCase) != first)
            {
                continue;
            }

            int j = 1;
            while (j < needle.Length && Fold(haystack[i + j], ignoreCase) == Fold(needle[j], ignoreCase))
            {
                j++;
            }

            if (j == needle.Length)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte Fold(byte value, bool ignoreCase) => ignoreCase && value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static string[] TrackedFiles()
    {
        var start = new System.Diagnostics.ProcessStartInfo("git", "ls-files -z")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var git = System.Diagnostics.Process.Start(start)!;
        string output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        git.ExitCode.Should().Be(0, "the rule reads the tracked files with git");
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string[] SourceFiles() =>
        Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (BIMproxy.slnx) not found.");
    }
}
