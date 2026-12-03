// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Prowl.Editor.Projects;

/// <summary>
/// Where each source package's folder is. A package's files are <c>Packages/&lt;name&gt;/…</c> to the asset database
/// wherever its folder is: in the project's own Packages folder, beside manifest.json, where packages go, or in
/// Assets/Packages when it's kept in Assets. Asset paths and GUIDs are the same either way, so moving a package from
/// one to the other changes nothing that refers to it.
/// </summary>
/// <remarks>
/// A snapshot, swapped whole, so any thread may ask. Read again with <see cref="Refresh"/> whenever a package folder
/// comes, goes or moves. A name with a folder in both places is the one in Assets.
/// </remarks>
public sealed class PackageFolders
{
    /// <summary>The name of both folders: the project's Packages and Assets/Packages, and the first part of every package's asset path.</summary>
    public const string FolderName = "Packages";

    private volatile FrozenSet<string> _outside = FrozenSet<string>.Empty;
    private volatile IReadOnlyList<string> _sorted = [];

    internal PackageFolders(string outsideRoot, string insideRoot)
    {
        OutsideRoot = outsideRoot;
        InsideRoot = insideRoot;
    }

    /// <summary>The project's Packages folder, beside manifest.json: where packages go.</summary>
    public string OutsideRoot { get; }

    /// <summary>Assets/Packages: where a package kept in Assets is.</summary>
    public string InsideRoot { get; }

    /// <summary>The packages whose folders are outside Assets, by name, sorted.</summary>
    public IReadOnlyList<string> Outside => _sorted;

    /// <summary>Whether the package called <paramref name="name"/> has its folder outside Assets.</summary>
    public bool IsOutside(string name) => _outside.Contains(name);

    /// <summary>The folder of the package called <paramref name="name"/>: outside Assets when it is there, else in Assets/Packages.</summary>
    public string FolderOf(string name) => Path.Combine(IsOutside(name) ? OutsideRoot : InsideRoot, name);

    /// <summary>Reads again which packages are outside Assets. True when that changed.</summary>
    public bool Refresh()
    {
        var found = new List<string>();
        try
        {
            if (Directory.Exists(OutsideRoot))
            {
                foreach (string folder in Directory.EnumerateDirectories(OutsideRoot))
                {
                    string name = Path.GetFileName(folder);
                    if (IsPackageName(name) && IsPackage(folder) && !Directory.Exists(Path.Combine(InsideRoot, name))) found.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // listed again by the next refresh; what was read last stays
        }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        if (found.SequenceEqual(_sorted, StringComparer.OrdinalIgnoreCase)) return false;
        _outside = found.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _sorted = found;
        return true;
    }

    // A folder whose name could be a package's: not hidden, as .git or .vs.
    internal static bool IsPackageName(string name) => name.Length > 0 && !name.StartsWith('.');

    /// <summary>
    /// Whether a folder beside manifest.json is a package: it has a package.json, or the marker of one installed from
    /// a repository without one. Any other folder there, exported .prowlpackage files kept in one say, is no package,
    /// and none of its files are assets.
    /// </summary>
    public static bool IsPackage(string folder)
        => File.Exists(Path.Combine(folder, Packages.PackageDescriptor.FileName))
            || File.Exists(Path.Combine(folder, Packages.InstalledRecords.MarkerName));

    /// <summary>Whether a file is what makes the folder it's in a package (see <see cref="IsPackage"/>).</summary>
    public static bool IsPackageMarker(string fileName)
        => fileName.Equals(Packages.PackageDescriptor.FileName, StringComparison.OrdinalIgnoreCase)
            || fileName.Equals(Packages.InstalledRecords.MarkerName, StringComparison.OrdinalIgnoreCase);
}
