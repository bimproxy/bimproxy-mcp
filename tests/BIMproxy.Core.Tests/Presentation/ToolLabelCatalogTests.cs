// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class ToolLabelCatalogTests
{
    [Fact]
    public void Every_tool_has_a_plain_language_label_in_english_and_french()
    {
        string resources = Path.Combine(FindRoot(), "src", "BIMproxy.Revit.UI", "Resources");
        string[] english = Keys(Path.Combine(resources, "Strings.resx"));
        string[] french = Keys(Path.Combine(resources, "Strings.fr.resx"));

        foreach (ToolDescriptor tool in ToolCatalog.All)
        {
            string? past = ToolLabelCatalog.GetPastLabelKey(tool.Name);
            string? active = ToolLabelCatalog.GetActiveLabelKey(tool.Name);
            past.Should().NotBeNull("the panel shows a plain-language label for {0}", tool.Name);
            active.Should().NotBeNull("the panel shows a plain-language label for {0}", tool.Name);
            english.Should().Contain([past!, active!]);
            french.Should().Contain([past!, active!]);
        }
    }

    private static string[] Keys(string path) =>
        XDocument.Load(path).Root!.Elements("data").Select(e => (string)e.Attribute("name")!).ToArray();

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
