// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class ApprovalImpactTests
{
    private static string English(int created, int modified, int deleted) => ApprovalImpact.Compose(
        ApprovalImpact.Parts(created, modified, deleted),
        (part, first) => first
            ? part.Count + (part.Count == 1 ? " element" : " elements") + " will be " + Verb(part.Kind)
            : part.Count + " " + Verb(part.Kind),
        ", ",
        " and ");

    private static string French(int created, int modified, int deleted) => ApprovalImpact.Compose(
        ApprovalImpact.Parts(created, modified, deleted),
        (part, first) => first
            ? part.Count + (part.Count == 1 ? " élément sera " : " éléments seront ") + Participle(part.Kind, part.Count)
            : part.Count + " " + Participle(part.Kind, part.Count),
        ", ",
        " et ");

    private static string Verb(ImpactKind kind) => kind switch
    {
        ImpactKind.Created => "created",
        ImpactKind.Modified => "modified",
        _ => "deleted",
    };

    private static string Participle(ImpactKind kind, int count) => (kind switch
    {
        ImpactKind.Created => "créé",
        ImpactKind.Modified => "modifié",
        _ => "supprimé",
    }) + (count == 1 ? string.Empty : "s");

    [Fact]
    public void Zero_parts_are_left_out_in_the_order_created_modified_deleted()
    {
        IReadOnlyList<ImpactPart> parts = ApprovalImpact.Parts(0, 3, 1);

        parts.Should().Equal(new ImpactPart(ImpactKind.Modified, 3), new ImpactPart(ImpactKind.Deleted, 1));
        ApprovalImpact.Parts(0, 0, 0).Should().BeEmpty();
        ApprovalImpact.Parts(-2, 0, 0).Should().BeEmpty("a negative count counts as zero");
    }

    [Theory]
    [InlineData(1, 0, 0, "1 element will be created", "1 élément sera créé")]
    [InlineData(4, 0, 0, "4 elements will be created", "4 éléments seront créés")]
    [InlineData(0, 3, 1, "3 elements will be modified and 1 deleted", "3 éléments seront modifiés et 1 supprimé")]
    [InlineData(2, 1, 1, "2 elements will be created, 1 modified and 1 deleted", "2 éléments seront créés, 1 modifié et 1 supprimé")]
    [InlineData(0, 0, 2, "2 elements will be deleted", "2 éléments seront supprimés")]
    [InlineData(1, 5, 0, "1 element will be created and 5 modified", "1 élément sera créé et 5 modifiés")]
    [InlineData(0, 0, 0, "", "")]
    public void The_sentence_is_natural_with_singular_and_plural(int created, int modified, int deleted, string english, string french)
    {
        English(created, modified, deleted).Should().Be(english);
        French(created, modified, deleted).Should().Be(french);
    }
}
