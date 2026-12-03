// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

public sealed partial class PackageManager
{
    // ================================================================
    //  Where a package's folder is
    // ================================================================

    /// <summary>
    /// Moves a source package's folder into Assets/Packages, or back out to the project's Packages folder. Its asset path
    /// is Packages/&lt;name&gt; either way, so its GUIDs and every reference to its files stay as they are. A GitHub
    /// package's place is written in the manifest, so a restore on another computer puts it there too.
    /// </summary>
    public PackageOperation MoveIntoAssets(string name, bool intoAssets)
    {
        string title = intoAssets ? $"Move {name} into Assets" : $"Move {name} out of Assets";
        if (Find(name) is not { IsSourcePackage: true, IsMissing: false, Unusable: false } found)
            return Failed(title, name, $"'{name}' is not an installed source package.");
        name = found.Name;

        return Enqueue(intoAssets ? $"Move {found.Title} into Assets" : $"Move {found.Title} out of Assets", name, (op, _) =>
        {
            InstalledPackage package = Current(name, p => p is { IsSourcePackage: true, IsMissing: false, Folder: not null },
                $"'{name}' is no longer an installed source package.");
            string from = package.Folder!;
            if (IsInAssets(from) == intoAssets)
            {
                op.Note(intoAssets ? $"{package.Title} is in Assets already." : $"{package.Title} is outside Assets already.");
                return Task.CompletedTask;
            }

            string to = Path.Combine(intoAssets ? AssetsInstallRoot : InstallRoot, name);
            if (Directory.Exists(to) || File.Exists(to)) throw AppearedMeanwhile(name);
            EnsurePackageFolder(from);
            EnsurePackageFolder(to);

            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            try
            {
                using PackageTransaction change = BeginChange(op);
                op.Report($"Moving {package.Title}…");
                string root = Path.GetDirectoryName(to)!;
                change.EnsureFolder(root);
                if (intoAssets) SeedFolderMeta(change, root, PackageFiles.StableGuid("", InstallFolderName));

                // The folder's .meta goes with it, so the folder keeps its GUID too.
                string fromMeta = MetaFile.GetMetaPath(from);
                string toMeta = MetaFile.GetMetaPath(to);
                change.Snapshot(fromMeta);
                change.Snapshot(toMeta);
                change.MoveFolder(from, to);
                if (File.Exists(fromMeta))
                {
                    if (File.Exists(toMeta))
                    {
                        File.SetAttributes(toMeta, FileAttributes.Normal);
                        File.Delete(toMeta);
                    }
                    File.Move(fromMeta, toMeta);
                }
                else SeedFolderMeta(change, to, PackageFiles.StableGuid(name, ""));

                if (package.Source == PackageSource.GitHub)
                {
                    if (intoAssets) manifest.InAssets.Add(name);
                    else manifest.InAssets.Remove(name);
                    WriteState(manifest, lockFile);
                }
                // Before the asset database takes the change in, which it does as the change stands.
                Project.PackageFolders.Refresh();
                Finish(change, op);
            }
            finally
            {
                // Whichever way it went, rolled back or not.
                Project.PackageFolders.Refresh();
            }

            try { _host.PackageFolderMoved(from, to); }
            catch (System.Exception ex) { Runtime.Debug.LogWarning($"[Packages] Telling the editor {package.Title} moved failed: {ex.Message}"); }
            op.Note(intoAssets
                ? $"{package.Title} is in {ProjectRelative(to)} now. Its files' asset paths and GUIDs are as they were."
                : $"{package.Title} is in {ProjectRelative(to)} now, outside Assets. Its files' asset paths and GUIDs are as they were.");
            if (package.Source == PackageSource.Local)
                op.Note($"Commit the move: {ProjectRelative(from)} is gone and {ProjectRelative(to)} has its files.");
            return Task.CompletedTask;
        });
    }
}
