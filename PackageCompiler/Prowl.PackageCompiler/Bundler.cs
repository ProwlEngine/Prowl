// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

/// <summary>Writes the packages an editor carries, and their index.</summary>
public static class Bundler
{
    /// <summary><paramref name="assemblies"/> holds the packages' compiled dlls, which go beside their sources so a new project skips compiling them.</summary>
    public static BundleIndex Bundle(PackageRepo repo, string output, bool requireReleased, PackageLibraries? libraries = null, string? assemblies = null)
    {
        if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(output);

        var index = new BundleIndex { Engine = repo.EngineVersion(), FromSource = !requireReleased };
        var defaults = repo.Defaults();
        libraries ??= PackageLibraries.Load(repo);
        foreach (RepoPackage package in repo.Packages())
        {
            if (!defaults.TryGetValue(package.Info.Name, out DefaultPackage? options)) continue;

            BundleEntry entry = Entry(repo, package, options, requireReleased, libraries, assemblies, out PackedPackage packed);
            entry.Archive = $"{(package.Info.IsEditorOnly ? "Editor" : "Runtime")}/{entry.Name}-{entry.Version}.zip";
            string path = Path.Combine(output, entry.Archive);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, packed.Archive);
            index.Packages.Add(entry);

            foreach (string nupkg in libraries?.Resolve(package).Archives ?? [])
            {
                Directory.CreateDirectory(Path.Combine(output, BundleIndex.NuGetFolder));
                File.Copy(nupkg, Path.Combine(output, BundleIndex.NuGetFolder, Path.GetFileName(nupkg)), overwrite: true);
            }
        }

        File.WriteAllText(Path.Combine(output, BundleIndex.FileName), IndexJson.Write(index));
        return index;
    }

    /// <summary>Writes the index and props Prowl.Runtime.nupkg carries for its runtime defaults.</summary>
    public static BundleIndex RuntimeBundle(PackageRepo repo, string output, bool requireReleased)
    {
        Directory.CreateDirectory(output);

        var index = new BundleIndex { Engine = repo.EngineVersion() };
        var bundled = new XElement("ItemGroup");
        var defaults = repo.Defaults();
        PackageLibraries? libraries = PackageLibraries.Load(repo);
        foreach (RepoPackage package in repo.Packages())
        {
            if (package.Info.IsEditorOnly || !defaults.TryGetValue(package.Info.Name, out DefaultPackage? options)) continue;

            index.Packages.Add(Entry(repo, package, options, requireReleased, libraries, null, out _));
            bundled.Add(new XElement("_ProwlBundled", new XAttribute("Include", package.Info.Name)));
        }

        var enabled = new XElement("ItemGroup",
            new XAttribute("Condition", "'$(ProwlDefaultPackages)' != 'false'"),
            new XElement("ProwlPackage", new XAttribute("Include", "@(_ProwlBundled)")));

        File.WriteAllText(Path.Combine(output, BundleIndex.FileName), IndexJson.Write(index));
        File.WriteAllText(Path.Combine(output, "Prowl.Runtime.props"), new XElement("Project", bundled, enabled) + "\n");
        return index;
    }

    /// <summary>Adds the runtime defaults' NuGet dependencies to a packed Prowl.Runtime.nupkg.</summary>
    public static void AddDependencies(PackageRepo repo, string nupkg)
    {
        var defaults = repo.Defaults();
        var needed = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (RepoPackage package in repo.Packages().Where(p => !p.Info.IsEditorOnly && defaults.ContainsKey(p.Info.Name)))
            foreach (LibraryReference library in PackageLibraries.References(package))
                needed[library.Id] = library.Version ?? repo.EngineVersion();
        if (needed.Count == 0) return;

        using ZipArchive archive = ZipFile.Open(nupkg, ZipArchiveMode.Update);
        ZipArchiveEntry entry = archive.Entries.Single(e => e.FullName == e.Name && e.Name.EndsWith(".nuspec", StringComparison.Ordinal));
        using Stream stream = entry.Open();
        XDocument nuspec = XDocument.Load(stream);
        foreach (XElement group in nuspec.Descendants().Where(e => e.Name.LocalName == "group" && e.Parent!.Name.LocalName == "dependencies"))
            foreach ((string id, string version) in needed)
                if (!group.Elements().Any(d => id.Equals((string?)d.Attribute("id"), StringComparison.OrdinalIgnoreCase)))
                    group.Add(new XElement(group.Name.Namespace + "dependency", new XAttribute("id", id), new XAttribute("version", version)));
        stream.SetLength(0);
        nuspec.Save(stream);
    }

    private static BundleEntry Entry(PackageRepo repo, RepoPackage package, DefaultPackage options, bool requireReleased, PackageLibraries? libraries,
        string? assemblies, out PackedPackage packed)
    {
        string tag = PackageRepo.TagOf(package.Info);
        bool released = repo.MatchesTag(package, tag);
        if (!released && requireReleased)
            throw new InvalidOperationException($"{package.Info.Name} {package.Info.Version} is not what the tag {tag} holds. Release it, or set a new hotfix and release that.");

        string version = package.Info.Version;
        packed = Packer.Pack(package, libraries: libraries, assemblies: assemblies);
        if (!released)
        {
            version = $"{version}+dev.{packed.ContentHash["sha256:".Length..][..8]}";
            packed = Packer.Pack(package, version, libraries, assemblies);
        }

        return new BundleEntry
        {
            Name = package.Info.Name,
            Version = version,
            Kind = package.Info.Kind,
            Engine = package.Info.Engine,
            Core = options.Core,
            NewProjects = options.NewProjects,
            Detect = options.Detect,
            Commit = released ? repo.Commit(tag) : null,
            ArchiveHash = packed.ArchiveHash,
            ContentHash = packed.ContentHash,
            BuildHash = packed.BuildHash,
        };
    }
}
