// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Updates;

/// <summary>A BIMproxy version <c>MAJOR.MINOR.PATCH</c>, optionally marked as a pre-release.</summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    /// <summary>Largest accepted number in each part: a longer number is not a BIMproxy version.</summary>
    public const int MaxPart = 99_999;

    // Published tag: optional "v", three numbers, nothing else (ADR 0029: network input, untrusted).
    private static readonly Regex TagPattern = new(@"^v?([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Installed version: build metadata after "+" ignored, "-suffix" marks a pre-release.
    private static readonly Regex InstalledPattern = new(@"^v?([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})(-[0-9A-Za-z.-]{1,64})?(\+[0-9A-Za-z.-]{0,128})?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private ReleaseVersion(int major, int minor, int patch, bool isPreRelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        IsPreRelease = isPreRelease;
    }

    /// <summary>Gets the major number.</summary>
    public int Major { get; }

    /// <summary>Gets the minor number.</summary>
    public int Minor { get; }

    /// <summary>Gets the patch number.</summary>
    public int Patch { get; }

    /// <summary>Whether this is a pre-release (development or test build).</summary>
    public bool IsPreRelease { get; }

    /// <summary>Parses a published release tag (<c>v0.2.0</c> or <c>0.2.0</c>); anything else is refused.</summary>
    public static bool TryParseTag(string? text, out ReleaseVersion? version) => TryParse(text, TagPattern, out version);

    /// <summary>Parses the installed version (<c>0.1.0</c>, <c>0.1.0+abc</c>, <c>0.2.0-dev</c>).</summary>
    public static bool TryParseInstalled(string? text, out ReleaseVersion? version) => TryParse(text, InstalledPattern, out version);

    /// <summary>Compares two versions; a pre-release is older than the release with the same numbers.</summary>
    /// <param name="other">The other version</param>
    /// <returns>Negative, zero or positive</returns>
    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int result = Major.CompareTo(other.Major);
        if (result == 0)
        {
            result = Minor.CompareTo(other.Minor);
        }

        if (result == 0)
        {
            result = Patch.CompareTo(other.Patch);
        }

        if (result == 0 && IsPreRelease != other.IsPreRelease)
        {
            result = IsPreRelease ? -1 : 1;
        }

        return result;
    }

    /// <summary>Whether this version is strictly newer than <paramref name="other"/>.</summary>
    public bool IsNewerThan(ReleaseVersion other) => CompareTo(other) > 0;

    /// <inheritdoc />
    public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => ((((Major * 397) ^ Minor) * 397) ^ Patch) ^ (IsPreRelease ? 1 : 0);

    /// <summary>Equality.</summary>
    public static bool operator ==(ReleaseVersion? left, ReleaseVersion? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Inequality.</summary>
    public static bool operator !=(ReleaseVersion? left, ReleaseVersion? right) => !(left == right);

    /// <summary>Older than.</summary>
    public static bool operator <(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) < 0;

    /// <summary>Older than or equal.</summary>
    public static bool operator <=(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) <= 0;

    /// <summary>Newer than.</summary>
    public static bool operator >(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) > 0;

    /// <summary>Newer than or equal.</summary>
    public static bool operator >=(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) >= 0;

    /// <summary>Returns <c>MAJOR.MINOR.PATCH</c> (without the pre-release suffix).</summary>
    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", Major, Minor, Patch);

    private static int Compare(ReleaseVersion? left, ReleaseVersion? right) =>
        left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    private static bool TryParse(string? text, Regex pattern, out ReleaseVersion? version)
    {
        version = null;
        if (text is null || text.Length > 256)
        {
            return false;
        }

        Match match;
        try
        {
            match = pattern.Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        if (!match.Success
            || !TryPart(match.Groups[1].Value, out int major)
            || !TryPart(match.Groups[2].Value, out int minor)
            || !TryPart(match.Groups[3].Value, out int patch))
        {
            return false;
        }

        bool preRelease = match.Groups.Count > 4 && match.Groups[4].Success;
        version = new ReleaseVersion(major, minor, patch, preRelease);
        return true;
    }

    private static bool TryPart(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= MaxPart;
}
