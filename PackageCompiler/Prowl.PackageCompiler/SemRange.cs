// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Prowl.Editor.Packages;

/// <summary>A version range: "^1.2.0", ">=4.0.0 &lt;4.1.0 !=4.0.2", or one exact version.</summary>
public sealed class SemRange
{
    private readonly List<(string Op, PackageVersion Version)> _bounds;

    private SemRange(List<(string, PackageVersion)> bounds) => _bounds = bounds;

    public static bool TryParse(string? text, out SemRange range)
    {
        var bounds = new List<(string, PackageVersion)>();
        range = new SemRange(bounds);
        foreach (string part in (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string op = new([.. part.TakeWhile(c => c is '^' or '>' or '<' or '=' or '!')]);
            if (!PackageVersion.TryParse(part[op.Length..], out PackageVersion v)) return false;
            if (op == "^")
            {
                // As npm reads it: the leftmost non-zero number is the one that may not change.
                string next = v.Major > 0 ? $"{v.Major + 1}.0.0-0" : v.Minor > 0 ? $"0.{v.Minor + 1}.0-0" : $"0.0.{v.Patch + 1}-0";
                bounds.Add((">=", v));
                bounds.Add(("<", PackageVersion.ParseOrNull(next)!.Value));
            }
            else if (op is "" or "=" or ">=" or ">" or "<=" or "<" or "!=") bounds.Add((op, v));
            else return false;
        }
        return bounds.Count > 0;
    }

    public bool Contains(PackageVersion version) => _bounds.All(b => b.Op switch
    {
        ">=" => version.CompareTo(b.Version) >= 0,
        ">" => version.CompareTo(b.Version) > 0,
        "<=" => version.CompareTo(b.Version) <= 0,
        "<" => version.CompareTo(b.Version) < 0,
        "!=" => version.CompareTo(b.Version) != 0,
        _ => version.CompareTo(b.Version) == 0,
    });

    /// <summary>Whether a version is inside a range. A range or version that can't be read is not.</summary>
    public static bool Allows(string range, string version)
        => TryParse(range, out SemRange parsed) && PackageVersion.TryParse(version, out PackageVersion v) && parsed.Contains(v);
}
