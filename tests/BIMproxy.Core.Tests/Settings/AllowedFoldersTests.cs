// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Settings;

public sealed class AllowedFoldersTests
{
    private const string FamiliesRoot = @"C:\BimproxyTest\Families";
    private const string ExportsRoot = @"C:\BimproxyTest\Exports";

    private static AllowedFolders Create()
    {
        bool created = FilesSettings.TryCreate(
            [new AllowedFolder("families", FamiliesRoot, Write: false), new AllowedFolder("exports", ExportsRoot, Write: true)],
            out FilesSettings? settings,
            out string? error);
        created.Should().BeTrue(error);
        return new AllowedFolders(settings!);
    }

    [Fact]
    public void Resolve_returns_a_full_path_below_the_folder()
    {
        AllowedFolders folders = Create();

        folders.Resolve("families", @"Doors\door.rfa", requireWrite: false).Should().Be(@"C:\BimproxyTest\Families\Doors\door.rfa");
        folders.Resolve("FAMILIES", "Doors/door.rfa", requireWrite: false).Should().Be(@"C:\BimproxyTest\Families\Doors\door.rfa");
        folders.Resolve("families", null, requireWrite: false).Should().Be(FamiliesRoot);
        folders.Resolve("families", "Doors/../Windows/w.rfa", requireWrite: false).Should().Be(@"C:\BimproxyTest\Families\Windows\w.rfa");
    }

    [Theory]
    [InlineData(@"..\Exports\x.rfa")]
    [InlineData("../x.rfa")]
    [InlineData(@"Doors\..\..\x.rfa")]
    [InlineData(@"..\FamiliesEvil\x.rfa")]
    [InlineData(@"C:\Windows\x.rfa")]
    [InlineData(@"\Windows\x.rfa")]
    [InlineData("/etc/x.rfa")]
    [InlineData(@"\\server\share\x.rfa")]
    [InlineData("x.rfa:stream")]
    [InlineData("a|b.rfa")]
    [InlineData("a?.rfa")]
    public void Resolve_refuses_escapes_rooted_paths_and_invalid_names(string relative)
    {
        AllowedFolders folders = Create();

        Action act = () => folders.Resolve("families", relative, requireWrite: false);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
    }

    [Fact]
    public void Resolve_refuses_an_unknown_alias_and_lists_the_known_ones()
    {
        AllowedFolders folders = Create();

        Action act = () => folders.Resolve("secret", "x.rfa", requireWrite: false);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.FolderNotAllowed);
        error.Hint.Should().Contain("families").And.Contain("exports");
    }

    [Fact]
    public void Resolve_refuses_an_unknown_alias_when_nothing_is_allowed()
    {
        var folders = new AllowedFolders(FilesSettings.Empty);

        Action act = () => folders.Resolve("families", null, requireWrite: false);

        act.Should().Throw<BimproxyException>().Which.Hint.Should().Contain("settings");
    }

    [Fact]
    public void Resolve_enforces_the_write_flag()
    {
        AllowedFolders folders = Create();

        Action readOnly = () => folders.Resolve("families", "x.rfa", requireWrite: true);
        readOnly.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);

        folders.Resolve("exports", "x.csv", requireWrite: true).Should().Be(@"C:\BimproxyTest\Exports\x.csv");
        folders.Resolve("exports", "x.csv", requireWrite: false).Should().Be(@"C:\BimproxyTest\Exports\x.csv");
    }

    [Fact]
    public void ToRelative_gives_alias_and_relative_path_never_the_full_path()
    {
        AllowedFolders folders = Create();

        AllowedPath? path = folders.ToRelative(@"C:\BimproxyTest\Families\Doors\door.rfa");

        path.Should().Be(new AllowedPath("families", "Doors/door.rfa"));
        folders.ToRelative(FamiliesRoot).Should().Be(new AllowedPath("families", string.Empty));
        folders.ToRelative(@"C:\BimproxyTest\FamiliesEvil\x.rfa").Should().BeNull();
        folders.ToRelative(@"C:\Elsewhere\x.rfa").Should().BeNull();
    }

    [Fact]
    public void ToRelative_prefers_the_most_specific_folder()
    {
        FilesSettings.TryCreate(
            [new AllowedFolder("all", @"C:\Lib", Write: false), new AllowedFolder("doors", @"C:\Lib\Doors", Write: false)],
            out FilesSettings? settings,
            out _).Should().BeTrue();

        new AllowedFolders(settings!).ToRelative(@"C:\Lib\Doors\d.rfa").Should().Be(new AllowedPath("doors", "d.rfa"));
    }

    [Theory]
    [InlineData("", @"C:\x")]
    [InlineData("has space", @"C:\x")]
    [InlineData("ok", @"relative\dir")]
    [InlineData("ok", @"\rooted")]
    [InlineData("ok", @"C:drive-relative")]
    [InlineData("ok", @"\\?\C:\x")]
    [InlineData("ok", @"\\server")]
    public void Settings_refuse_invalid_aliases_and_paths(string alias, string path)
    {
        FilesSettings.TryCreate([new AllowedFolder(alias, path, Write: false)], out FilesSettings? settings, out string? error).Should().BeFalse();
        settings.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Settings_accept_local_and_unc_paths_and_refuse_duplicate_aliases()
    {
        FilesSettings.TryCreate(
            [new AllowedFolder("local", @"D:\Libs", Write: true), new AllowedFolder("unc", @"\\server\share\Libs", Write: false)],
            out FilesSettings? settings,
            out _).Should().BeTrue();
        settings!.Folders.Should().HaveCount(2);

        FilesSettings.TryCreate(
            [new AllowedFolder("a", @"D:\One", Write: true), new AllowedFolder("A", @"D:\Two", Write: true)],
            out _,
            out string? error).Should().BeFalse();
        error.Should().Contain("same alias");
    }

    [Fact]
    public void Files_settings_round_trip_through_settings_json_and_invalid_entries_are_ignored()
    {
        string directory = Path.Combine(Path.GetTempPath(), "bimproxy-files-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        try
        {
            FilesSettings.TryCreate(
                [new AllowedFolder("families", FamiliesRoot, Write: false), new AllowedFolder("exports", ExportsRoot, Write: true)],
                out FilesSettings? files,
                out _).Should().BeTrue();
            var store = new BimproxySettingsStore(BimproxySettings.Default, path);

            store.UpdateFiles(files!).Should().BeTrue();

            BimproxySettings loaded = BimproxySettings.Load(path, out string? warning);
            warning.Should().BeNull();
            loaded.EffectiveFiles.Folders.Should().Equal(files!.Folders);
            File.ReadAllText(path).Should().Contain("allowedFolders");

            BimproxySettings partial = BimproxySettings.Parse(
                """{ "files": { "allowedFolders": [ { "alias": "good", "path": "C:\\Good", "write": true }, { "alias": "bad", "path": "relative" }, { "alias": "good", "path": "C:\\Dup" } ] } }""",
                out string? partialWarning);
            partial.EffectiveFiles.Folders.Should().ContainSingle().Which.Should().Be(new AllowedFolder("good", @"C:\Good", Write: true));
            partialWarning.Should().Contain("files.allowedFolders");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:/")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)\Vendor")]
    [InlineData(@"C:\ProgramData")]
    public void Settings_refuse_protected_folders_with_write_but_allow_them_read_only(string path)
    {
        FilesSettings.TryCreate([new AllowedFolder("p", path, Write: true)], out FilesSettings? settings, out string? error).Should().BeFalse();
        settings.Should().BeNull();
        error.Should().Contain("Write");

        FilesSettings.TryCreate([new AllowedFolder("p", path, Write: false)], out _, out _).Should().BeTrue();
    }

    [Fact]
    public void Settings_refuse_the_bimproxy_data_folder_with_write()
    {
        string own = BimproxyPaths.DataRoot;

        FilesSettings.TryCreate([new AllowedFolder("own", own, Write: true)], out _, out _).Should().BeFalse();
        FilesSettings.TryCreate([new AllowedFolder("own", Path.Combine(own, "audit"), Write: true)], out _, out _).Should().BeFalse();
        FilesSettings.TryCreate([new AllowedFolder("ok", @"C:\BimproxyTest\Exports", Write: true)], out _, out _).Should().BeTrue();
    }

    [Fact]
    public void Settings_refuse_with_write_a_folder_that_contains_the_bimproxy_data_folder()
    {
        string own = BimproxyPaths.DataRoot;
        string parent = Path.GetDirectoryName(own.TrimEnd(Path.DirectorySeparatorChar))!;

        FilesSettings.TryCreate([new AllowedFolder("parent", parent, Write: true)], out _, out _).Should().BeFalse();
        FilesSettings.TryCreate([new AllowedFolder("parent", parent, Write: false)], out _, out _).Should().BeTrue();
    }

    [Fact]
    public void Resolve_refuses_a_path_below_the_bimproxy_data_folder_even_when_the_allowed_folder_contains_it()
    {
        string own = BimproxyPaths.DataRoot.TrimEnd(Path.DirectorySeparatorChar);
        string parent = Path.GetDirectoryName(own)!;
        FilesSettings.TryCreate([new AllowedFolder("parent", parent, Write: false)], out FilesSettings? settings, out _).Should().BeTrue();
        var folders = new AllowedFolders(settings!);
        string below = Path.GetFileName(own) + "/modules/x.cs";

        Action resolve = () => folders.Resolve("parent", below, requireWrite: false);
        Action resolveRoot = () => folders.Resolve("parent", Path.GetFileName(own), requireWrite: false);

        resolve.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
        resolveRoot.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
        folders.Resolve("parent", "Other/x.txt", requireWrite: false).Should().Be(Path.Combine(parent, "Other", "x.txt"));
    }

    [Fact]
    public void Resolve_refuses_a_path_through_a_junction_below_the_folder()
    {
        string root = Path.Combine(Path.GetTempPath(), "bimproxy-junction-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(root, "outside");
        string allowed = Path.Combine(root, "allowed");
        string junction = Path.Combine(allowed, "link");
        _ = Directory.CreateDirectory(outside);
        _ = Directory.CreateDirectory(allowed);
        File.WriteAllText(Path.Combine(outside, "x.rfa"), "x");
        try
        {
            // "mklink /J" needs no administrator right.
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + junction + "\" \"" + outside + "\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!)
            {
                process.WaitForExit();
            }

            Directory.Exists(junction).Should().BeTrue("the junction must have been created");
            FilesSettings.TryCreate([new AllowedFolder("a", allowed, Write: true)], out FilesSettings? settings, out _).Should().BeTrue();
            var folders = new AllowedFolders(settings!);

            Action throughFolder = () => folders.Resolve("a", "link/x.rfa", requireWrite: false);
            Action onJunction = () => folders.Resolve("a", "link", requireWrite: false);
            Action newBelow = () => folders.Resolve("a", "link/new/y.rfa", requireWrite: true);

            throughFolder.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
            onJunction.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
            newBelow.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
            folders.Resolve("a", "plain/new.rfa", requireWrite: true).Should().EndWith(@"plain\new.rfa");
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Resolve_refuses_a_dangling_junction_below_the_folder()
    {
        string root = Path.Combine(Path.GetTempPath(), "bimproxy-dangling-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(root, "outside");
        string allowed = Path.Combine(root, "allowed");
        string junction = Path.Combine(allowed, "link");
        _ = Directory.CreateDirectory(outside);
        _ = Directory.CreateDirectory(allowed);
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + junction + "\" \"" + outside + "\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!)
            {
                process.WaitForExit();
            }

            Directory.Exists(junction).Should().BeTrue("the junction must have been created");

            // The target goes away: the link points nowhere.
            Directory.Delete(outside);
            FilesSettings.TryCreate([new AllowedFolder("a", allowed, Write: true)], out FilesSettings? settings, out _).Should().BeTrue();
            var folders = new AllowedFolders(settings!);

            Action dangling = () => folders.Resolve("a", "link/new.rfa", requireWrite: true);

            dangling.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
            folders.Resolve("a", "missing/new.rfa", requireWrite: true).Should().EndWith(@"missing\new.rfa");
        }
        finally
        {
            // A dangling junction cannot be removed by a recursive delete: give it its target back first.
            _ = Directory.CreateDirectory(outside);
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Default_settings_allow_no_folder()
    {
        BimproxySettings.Default.EffectiveFiles.Folders.Should().BeEmpty();
        BimproxySettings.Parse("{}", out _).EffectiveFiles.Folders.Should().BeEmpty();
    }
}
