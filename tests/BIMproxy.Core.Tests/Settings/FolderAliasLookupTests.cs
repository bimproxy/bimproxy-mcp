// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Settings;

/// <summary>
/// The single lookup of an allowed folder by the alias of a request: the alias as sent, then the alias in the
/// form the AI received (a known value of the model inside an alias is sent replaced by its own alias).
/// </summary>
public sealed class FolderAliasLookupTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "bimproxy-alias-lookup");

    private static AllowedFolders Folders(params string[] aliases)
    {
        var list = new System.Collections.Generic.List<AllowedFolder>();
        foreach (string alias in aliases)
        {
            list.Add(new AllowedFolder(alias, Path.Combine(Root, alias), Write: true));
        }

        FilesSettings.TryCreate(list, out FilesSettings? settings, out _).Should().BeTrue();
        return new AllowedFolders(settings!);
    }

    private static (EgressFilter Egress, string ClientAlias) Egress(PrivacyLevel level)
    {
        var table = new AliasTable();
        string alias = table.GetOrAdd("Dupont", Aliases.Client);
        return (new EgressFilter(level, table), alias);
    }

    /// <summary>What the AI received for an alias: the technical rendering of the real alias.</summary>
    private static string Received(EgressFilter egress, string realAlias) => egress.FilterTechnicalText(realAlias);

    [Theory]
    [InlineData(PrivacyLevel.Open)]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public void The_alias_as_sent_is_found(PrivacyLevel level)
    {
        AllowedFolders folders = Folders("exports", "Dupont-Tour-A");
        (EgressFilter egress, _) = Egress(level);

        folders.Find("exports", egress).Alias.Should().Be("exports");
        folders.Find("EXPORTS", egress).Alias.Should().Be("exports");
        folders.Find("Dupont-Tour-A", egress).Alias.Should().Be("Dupont-Tour-A");
        folders.Find("exports", null).Alias.Should().Be("exports");
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public void The_rendered_form_of_an_alias_that_contains_a_known_value_is_found(PrivacyLevel level)
    {
        AllowedFolders folders = Folders("exports", "Dupont-Tour-A");
        (EgressFilter egress, string clientAlias) = Egress(level);

        string received = Received(egress, "Dupont-Tour-A");

        received.Should().Be(clientAlias + "-Tour-A").And.NotContain("Dupont");
        folders.Find(received, egress).Alias.Should().Be("Dupont-Tour-A");
        folders.Resolve(received, "a/b.rvt", requireWrite: true, egress).Should().Be(Path.GetFullPath(Path.Combine(Root, "Dupont-Tour-A", "a", "b.rvt")));
    }

    [Fact]
    public void The_rendered_form_is_not_found_without_the_egress_context()
    {
        AllowedFolders folders = Folders("Dupont-Tour-A");
        (EgressFilter egress, _) = Egress(PrivacyLevel.Protected);

        Action act = () => folders.Find(Received(egress, "Dupont-Tour-A"), null);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("CLIENT_9-Tour-A")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unknown_alias_is_refused_with_the_existing_error(string? alias)
    {
        AllowedFolders folders = Folders("exports");
        (EgressFilter egress, _) = Egress(PrivacyLevel.Protected);

        Action act = () => folders.Find(alias, egress);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.FolderNotAllowed);
        error.Message.Should().Be("This folder alias is not allowed.");
    }

    [Fact]
    public void An_alias_that_is_the_rendering_of_another_one_is_told_apart_by_the_real_alias_first()
    {
        (EgressFilter egress, string clientAlias) = Egress(PrivacyLevel.Protected);

        // "<CLIENT_1>-Tour-A" is both the real alias of one folder and what the AI received for the folder named Dupont-Tour-A.
        string collision = clientAlias + "-Tour-A";
        AllowedFolders folders = Folders("Dupont-Tour-A", collision);

        Received(egress, "Dupont-Tour-A").Should().Be(collision);
        folders.Find(collision, egress).Alias.Should().Be(collision);
        folders.Find("Dupont-Tour-A", egress).Alias.Should().Be("Dupont-Tour-A");
    }

    [Fact]
    public void The_echo_is_built_from_the_folder_found_never_from_the_request()
    {
        AllowedFolders folders = Folders("Dupont-Tour-A");
        (EgressFilter egress, string clientAlias) = Egress(PrivacyLevel.Protected);

        AllowedFolder found = folders.Find(clientAlias + "-tour-a", egress);

        found.Alias.Should().Be("Dupont-Tour-A");
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public void The_list_of_allowed_aliases_in_the_refusal_hint_is_rendered_by_the_egress_filter(PrivacyLevel level)
    {
        AllowedFolders folders = Folders("Dupont-Tour-A", "exports");
        (EgressFilter egress, string clientAlias) = Egress(level);

        BimproxyException error = ((Action)(() => folders.Find("nope", egress))).Should().Throw<BimproxyException>().Which;
        string json = egress.Failure(error, "c1").Content[0].Text!;

        json.Should().NotContain("Dupont").And.Contain(clientAlias + "-Tour-A").And.Contain("exports");
        egress.TripwireCatches.Should().Be(0);
    }

    [Fact]
    public void A_file_path_is_found_as_sent_as_received_and_an_unknown_one_keeps_the_existing_error()
    {
        string root = Path.Combine(Path.GetTempPath(), "bimproxy-file-lookup-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(Path.Combine(root, "Dupont-Doors"));
            string real = Path.Combine(root, "Dupont-Doors", "door.rfa");
            File.WriteAllText(real, "x");
            FilesSettings.TryCreate([new AllowedFolder("families", root, Write: false)], out FilesSettings? settings, out _).Should().BeTrue();
            var folders = new AllowedFolders(settings!);
            (EgressFilter egress, string clientAlias) = Egress(PrivacyLevel.Protected);

            // As sent (the real path), and as received (the client name inside the path replaced by its alias).
            folders.ResolveFile("families", "Dupont-Doors/door.rfa", egress).Should().Be(real);
            string received = egress.FilterTechnicalText("Dupont-Doors/door.rfa");
            received.Should().Be(clientAlias + "-Doors/door.rfa");
            folders.ResolveFile("families", received, egress).Should().Be(real);

            // Unknown: the path as sent comes back (the handler reports "does not point to an existing family file"); an alias nobody issued too.
            folders.ResolveFile("families", "CLIENT_9-Doors/door.rfa", egress).Should().NotBe(real);
            folders.ResolveFile("families", "nothing/here.rfa", egress).Should().NotBe(real);

            // An unknown folder alias keeps the existing error.
            Action act = () => folders.ResolveFile("nope", received, egress);
            act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
