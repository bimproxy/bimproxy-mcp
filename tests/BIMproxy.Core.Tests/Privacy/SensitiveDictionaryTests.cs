// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class SensitiveDictionaryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-dict-" + Guid.NewGuid().ToString("N"));

    public SensitiveDictionaryTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Parses_categories_comments_and_plain_terms()
    {
        const string content = "# my client terms\n\nCLIENT: Canary Client SA\nperson:Jean Canari\nNote: call back\nCanary Tower\nhttp://intranet.example\n";
        SensitiveDictionaryResult result = SensitiveDictionary.Parse(content, DictionarySource.User);

        result.Problems.Should().BeEmpty();
        result.Terms.Select(t => (t.Value, t.Category)).Should().Equal(
            ("Canary Client SA", Aliases.Client),
            ("Jean Canari", Aliases.Person),
            ("Note: call back", Aliases.Text),
            ("Canary Tower", Aliases.Text),
            ("http://intranet.example", Aliases.Text));
    }

    [Fact]
    public void Reports_malformed_lines_without_their_text_and_keeps_going()
    {
        string tooLong = new('x', SensitiveDictionary.MaxTermLength + 1);
        string content = "FOO: secret thing\nCLIENT:\nAB\n" + tooLong + "\nbad\u0007bell\nGood Term\n";
        SensitiveDictionaryResult result = SensitiveDictionary.Parse(content, DictionarySource.User);

        result.Terms.Select(t => t.Value).Should().Equal("Good Term");
        result.Problems.Select(p => (p.Line, p.Kind)).Should().Equal(
            (1, DictionaryProblemKind.UnknownCategory),
            (2, DictionaryProblemKind.EmptyTerm),
            (3, DictionaryProblemKind.TermTooShort),
            (4, DictionaryProblemKind.TermTooLong),
            (5, DictionaryProblemKind.InvalidCharacters));
        result.Problems.Select(p => p.ToString()).Should().NotContain(s => s.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Merges_duplicates_and_enterprise_terms_come_first()
    {
        string enterprise = Write("enterprise.txt", "COMPANY: Société Générale\nCanary Tower\n");
        string user = Write("user.txt", "﻿CLIENT: SOCIETE GENERALE\ncanary tower\nJean Canari\n");

        SensitiveDictionaryResult result = SensitiveDictionary.Load(user, enterprise);

        result.Problems.Should().BeEmpty();
        result.Terms.Select(t => (t.Value, t.Category, t.Source)).Should().Equal(
            ("Société Générale", Aliases.Company, DictionarySource.Enterprise),
            ("Canary Tower", Aliases.Text, DictionarySource.Enterprise),
            ("Jean Canari", Aliases.Text, DictionarySource.User));
    }

    [Fact]
    public void Missing_user_file_is_fine_and_missing_enterprise_file_is_reported()
    {
        string missing = Path.Combine(_folder, "nope.txt");

        SensitiveDictionary.Load(missing).Should().BeEquivalentTo(new SensitiveDictionaryResult([], []));
        SensitiveDictionary.Load(missing, Path.Combine(_folder, "enterprise-missing.txt")).Problems
            .Should().Equal(new DictionaryProblem(DictionarySource.Enterprise, 0, DictionaryProblemKind.FileNotFound));
    }

    [Fact]
    public void Invalid_utf8_is_reported_not_fatal()
    {
        string path = Path.Combine(_folder, "bad.txt");
        File.WriteAllBytes(path, [0x41, 0x42, 0x43, 0xC3, 0x28, 0x0A]);

        SensitiveDictionaryResult result = SensitiveDictionary.Load(path);

        result.Terms.Should().BeEmpty();
        result.Problems.Should().Equal(new DictionaryProblem(DictionarySource.User, 0, DictionaryProblemKind.InvalidEncoding));
    }

    [Fact]
    public void Default_user_path_is_under_local_app_data() =>
        SensitiveDictionary.DefaultUserPath.Should().EndWith(Path.Combine("BIMproxy", "privacy", "dictionary.txt"));

    private string Write(string name, string content)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }
}
