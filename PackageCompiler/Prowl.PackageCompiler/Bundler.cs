// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

/// <summary>Writes the packages an editor carries, and their index.</summary>
public static class Bundler
{
    public static BundleIndex Bundle(PackageRepo repo, string output, bool requireReleased)
    {
        if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(output);

        var index = new BundleIndex { Engine = repo.EngineVersion(), FromSource = !requireReleased };
        var defaults = repo.Defaults();
        foreach (RepoPackage package in repo.Packages())
        {
            if (!defaults.TryGetValue(package.Info.Name, out DefaultPackage? options)) continue;

            BundleEntry entry = Entry(repo, package, options, requireReleased, out PackedPackage packed);
            entry.Archive = $"{(package.Info.IsEditorOnly ? "Editor" : "Runtime")}/{entry.Name}-{entry.Version}.zip";
            string path = Path.Combine(output, entry.Archive);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, packed.Archive);
            index.Packages.Add(entry);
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
        foreach (RepoPackage package in repo.Packages())
        {
            if (package.Info.IsEditorOnly || !defaults.TryGetValue(package.Info.Name, out DefaultPackage? options)) continue;

            index.Packages.Add(Entry(repo, package, options, requireReleased, out _));
            bundled.Add(new XElement("_ProwlBundled",
                new XAttribute("Include", package.Info.Name),
                new XAttribute("Package", package.Info.Name),
                new XAttribute("NuGetId", package.Info.NuGetId
                    ?? throw new InvalidOperationException($"{package.Info.Name} has no prowl.nuget id."))));
        }

        var enabled = new XElement("ItemGroup",
            new XAttribute("Condition", "'$(ProwlDefaultPackages)' != 'false'"),
            new XElement("ProwlPackage", new XAttribute("Include", "@(_ProwlBundled)")));

        File.WriteAllText(Path.Combine(output, BundleIndex.FileName), IndexJson.Write(index));
        File.WriteAllText(Path.Combine(output, "Prowl.Runtime.props"), new XElement("Project", bundled, enabled) + "\n");
        return index;
    }

    private static BundleEntry Entry(PackageRepo repo, RepoPackage package, DefaultPackage options, bool requireReleased, out PackedPackage packed)
    {
        string tag = PackageRepo.TagOf(package.Info);
        bool released = repo.MatchesTag(package, tag);
        if (!released && requireReleased)
            throw new InvalidOperationException($"{package.Info.Name} {package.Info.Version} is not what the tag {tag} holds. Release it, or set a new hotfix and release that.");

        string version = package.Info.Version;
        packed = Packer.Pack(package);
        if (!released)
        {
            version = $"{version}+dev.{packed.ContentHash["sha256:".Length..][..8]}";
            packed = Packer.Pack(package, version);
        }

        return new BundleEntry
        {
            Name = package.Info.Name,
            Version = version,
            Kind = package.Info.Kind,
            Engine = package.Info.Engine,
            Core = options.Core,
            NewProjects = options.NewProjects,
            Commit = released ? repo.Commit(tag) : null,
            ArchiveHash = packed.ArchiveHash,
            ContentHash = packed.ContentHash,
        };
    }
}
