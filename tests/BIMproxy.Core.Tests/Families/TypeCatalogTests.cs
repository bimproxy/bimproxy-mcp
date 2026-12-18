// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using BIMproxy.Core.Families;

namespace BIMproxy.Core.Tests.Families;

public sealed class TypeCatalogTests
{
    [Fact]
    public void Type_names_are_the_first_field_of_each_row_after_the_header()
    {
        const string text = ",d##LENGTH##MILLIMETERS,bf##LENGTH##MILLIMETERS\r\nW310x60,302,203\r\n\r\nW310x74,310,205\r\n";

        TypeCatalog.ReadTypeNames(text).Should().Equal("W310x60", "W310x74");
    }

    [Fact]
    public void Quoted_names_keep_their_commas_and_quotes()
    {
        const string text = ",w##LENGTH##METERS\n\"600, \"\"deep\"\"\",0.6\n";

        TypeCatalog.ReadTypeNames(text).Should().Equal("600, \"deep\"");
    }

    [Fact]
    public void Duplicate_names_are_listed_once()
    {
        TypeCatalog.ReadTypeNames("h\nA,1\na,2\nB,3").Should().Equal("A", "B");
    }

    [Fact]
    public void A_catalog_without_rows_has_no_types()
    {
        TypeCatalog.ReadTypeNames(",w##LENGTH##METERS").Should().BeEmpty();
        TypeCatalog.ReadTypeNames(string.Empty).Should().BeEmpty();
    }

    [Fact]
    public void Utf16_utf8_and_ansi_files_are_decoded()
    {
        const string text = "h\nPoutre é,1";
        byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
        byte[] utf8 = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)];
        byte[] latin1 = Encoding.GetEncoding("iso-8859-1").GetBytes(text);

        TypeCatalog.Decode(utf16).Should().Be(text);
        TypeCatalog.Decode(utf8).Should().Be(text);
        TypeCatalog.Decode(Encoding.UTF8.GetBytes(text)).Should().Be(text);
        TypeCatalog.Decode(latin1).Should().Be(text);
    }
}
