// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

namespace Prowl.Editor.Packages;

/// <summary>Writes the packages an editor carries, and their index.</summary>
public static class Bundler
{
    public static BundleIndex Bundle(PackageRepo repo, string output, bool requireReleased)
    {
        if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(output);

        var index = new BundleIndex { Engine = repo.EngineVersion() };
        var defaults = repo.Defaults();
        foreach (RepoPackage package in repo.Packages())
        {
            if (!defaults.TryGetValue(package.Info.Name, out DefaultPackage? options)) continue;

            string tag = PackageRepo.TagOf(package.Info);
            bool released = repo.MatchesTag(package, tag);
            if (!released && requireReleased)
                throw new InvalidOperationException($"{package.Info.Name} {package.Info.Version} is not what the tag {tag} holds. Release it, or bump its version and release that.");

            string version = package.Info.Version;
            PackedPackage packed = Packer.Pack(package.Folder);
            if (!released)
            {
                version = $"{version}-dev+{packed.ContentHash["sha256:".Length..][..8]}";
                packed = Packer.Pack(package.Folder, version);
            }

            string archive = $"{(package.Info.IsEditorOnly ? "Editor" : "Runtime")}/{package.Info.Name}-{version}.zip";
            string path = Path.Combine(output, archive);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, packed.Archive);

            index.Packages.Add(new BundleEntry
            {
                Name = package.Info.Name,
                Version = version,
                Kind = package.Info.Kind,
                Engine = package.Info.Engine,
                Core = options.Core,
                NewProjects = options.NewProjects,
                Commit = released ? repo.Commit(tag) : null,
                Archive = archive,
                ArchiveHash = packed.ArchiveHash,
                ContentHash = packed.ContentHash,
            });
        }

        File.WriteAllText(Path.Combine(output, BundleIndex.FileName), IndexJson.Write(index));
        return index;
    }
}
