// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Prowl.Editor.Packages;

/// <summary>
/// A version as packages write it: SemVer 2.0 (<c>1.2.3-beta.1+build</c>), also accepting NuGet's fourth number and the
/// leading <c>v</c> of a git tag. Ordering follows SemVer, where a pre-release sorts below its release.
/// </summary>
public readonly struct PackageVersion : IComparable<PackageVersion>, IEquatable<PackageVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    private readonly string? _preRelease;

    /// <summary>The part after the '-', or empty for a release. Never null, <c>default</c> included.</summary>
    public string PreRelease => _preRelease ?? "";

    public bool IsPreRelease => PreRelease.Length > 0;

    private PackageVersion(int major, int minor, int patch, int revision, string preRelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        _preRelease = preRelease;
    }

    public static bool TryParse(string? text, out PackageVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim();
        if (s.Length > 1 && (s[0] == 'v' || s[0] == 'V') && char.IsDigit(s[1])) s = s[1..];

        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        string pre = "";
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (pre.Length == 0) return false;
        }

        string[] parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return false;
        // 2024-01-15 is a date, not 2024 with a prerelease of 01-15.
        if (pre.Length > 0 && parts.Length < 2) return false;

        var numbers = new int[4];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;

        version = new PackageVersion(numbers[0], numbers[1], numbers[2], numbers[3], pre);
        return true;
    }

    public static PackageVersion? ParseOrNull(string? text) => TryParse(text, out PackageVersion v) ? v : null;

    public int CompareTo(PackageVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c == 0) c = Revision.CompareTo(other.Revision);
        if (c != 0) return c;

        // A release sorts above any of its pre-releases.
        if (PreRelease.Length == 0 && other.PreRelease.Length == 0) return 0;
        if (PreRelease.Length == 0) return 1;
        if (other.PreRelease.Length == 0) return -1;

        string[] a = PreRelease.Split('.');
        string[] b = other.PreRelease.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool aNum = a[i].Length > 0 && a[i].All(char.IsAsciiDigit);
            bool bNum = b[i].Length > 0 && b[i].All(char.IsAsciiDigit);
            int part = (aNum, bNum) switch
            {
                (true, true) => CompareDigits(a[i], b[i]),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(a[i], b[i], StringComparison.OrdinalIgnoreCase),
            };
            if (part != 0) return part;
        }
        return a.Length.CompareTo(b.Length);
    }

    // Numbers of any length, compared by value: fewer digits is smaller once leading zeros are gone.
    private static int CompareDigits(string a, string b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
    }

    /// <summary>
    /// Orders names newest first: those that parse as versions by version, then the rest by name. For tag lists, where
    /// a repository may mix release tags with others.
    /// </summary>
    public static IEnumerable<string> NewestFirst(IEnumerable<string> names)
        => names
            .Select(n => (Name: n, Version: ParseOrNull(n)))
            .OrderBy(n => n.Version.HasValue ? 0 : 1)
            .ThenByDescending(n => n.Version ?? default)
            .ThenBy(n => n.Name, StringComparer.Ordinal)
            .Select(n => n.Name);

    /// <summary>The newest of <paramref name="candidates"/> that parse, leaving pre-releases out unless asked for.</summary>
    public static string? Latest(IEnumerable<string> candidates, bool includePreRelease = false)
        => candidates
            .Select(c => (Text: c, Version: ParseOrNull(c)))
            .Where(c => c.Version is { } v && (includePreRelease || !v.IsPreRelease))
            .OrderByDescending(c => c.Version!.Value)
            .Select(c => c.Text)
            .FirstOrDefault();

    public bool Equals(PackageVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is PackageVersion v && Equals(v);
    // Pre-release labels that compare equal can be written differently ("01" and "1"), so only the numbers are hashed.
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Revision);

    public static bool operator <(PackageVersion a, PackageVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(PackageVersion a, PackageVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(PackageVersion a, PackageVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(PackageVersion a, PackageVersion b) => a.CompareTo(b) >= 0;
    public static bool operator ==(PackageVersion a, PackageVersion b) => a.Equals(b);
    public static bool operator !=(PackageVersion a, PackageVersion b) => !a.Equals(b);

    public override string ToString()
    {
        string core = Revision != 0 ? $"{Major}.{Minor}.{Patch}.{Revision}" : $"{Major}.{Minor}.{Patch}";
        return PreRelease.Length > 0 ? core + "-" + PreRelease : core;
    }
}
