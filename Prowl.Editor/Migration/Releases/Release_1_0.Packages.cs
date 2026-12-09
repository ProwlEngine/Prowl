// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO;

using Prowl.Editor.Packages;

namespace Prowl.Editor.Migration.Releases;

internal sealed partial class Release_1_0
{
    // Every default, not only those new projects get: the project had all of these features built in.
    internal static void AddDefaultPackages(MigrationContext ctx)
    {
        if (BundledPackages.Current is not { } bundle) return;
        string path = Path.Combine(ctx.Project.PackagesPath, "manifest.json");
        ProjectManifest manifest = ProjectManifest.Load(path);

        bool changed = false;
        foreach (BundleEntry entry in bundle.Index.Packages)
        {
            if (!BundledPackages.SupportsEngine(entry.Engine) || manifest.RemovedDefaults.Contains(entry.Name)) continue;
            // A folder of that name is the project's own package, which stays.
            if (manifest.Dependencies.ContainsKey(entry.Name) || Directory.Exists(Path.Combine(ctx.Project.PackagesPath, entry.Name))) continue;
            manifest.Dependencies[entry.Name] = new PackageDependency(ProwlSource.Prefix + entry.Name, null, "^" + entry.Version);
            changed = true;
        }

        if (!changed) return;
        manifest.Save(path);
        ctx.ChangedFiles.Add(path);
    }
}
