// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

public sealed partial class PackageManager
{
    // ================================================================
    //  NuGet packages
    // ================================================================

    /// <summary>How many results a search returns; the feed ranks them, so the first page is the useful one.</summary>
    public const int SearchPageSize = 40;

    /// <summary>Searches the NuGet feed. Runs outside the operation queue, since it changes nothing.</summary>
    public Task<IReadOnlyList<NuGetSearchResult>> SearchNuGetAsync(string query, bool includePreRelease, CancellationToken cancel)
        => _nuget.SearchAsync(query, includePreRelease, SearchPageSize, cancel);

    /// <summary>Every version the feed has of <paramref name="id"/>, newest first.</summary>
    public async Task<IReadOnlyList<string>> NuGetVersionsAsync(string id, CancellationToken cancel)
        => [.. (await _nuget.GetVersionsAsync(id, cancel).ConfigureAwait(false)).Reverse()];

    /// <summary>
    /// Adds a NuGet package to Directory.Build.props, or changes the version or scope of the one there. A null
    /// <paramref name="version"/> takes the newest stable release the feed lists. The version is checked against the
    /// feed first, so a typo fails here rather than at the next restore.
    /// </summary>
    public PackageOperation AddNuGet(string id, string? version, bool editorOnly)
    {
        id = id.Trim();
        if (!NuGetPropsFile.IsValidId(id))
            return Failed($"Add {id}", id, $"'{id}' is not a valid NuGet package id.");
        // A version taken as the central file sets it, as a range or a property, is the one that needn't be plain:
        // nothing is written for it.
        if (version != null && !PackageVersion.TryParse(version, out _)
            && !string.Equals(NuGetVersions.VersionOf(id), version, StringComparison.OrdinalIgnoreCase))
            return Failed($"Add {id}", id, $"'{version}' is not a valid version.");
        if (_packages.FirstOrDefault(p => p.IsLocalCopy && TryParseNuGetOrigin(p.Origin, out string copied, out _) && copied.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } copy)
            return Failed($"Add {id}", id, CopiedAlready(id, copy.Title));
        // A reference the project has is changed as it is spelled there, never taken for a package spelled alike.
        if (_packages.FirstOrDefault(p => p.Source == PackageSource.NuGet && p.Name.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } present)
            id = present.Name;

        InstalledPackage? existing = Find(id) is { Source: PackageSource.NuGet } found ? found : null;
        string title = existing == null ? $"Add {id}"
            : existing.Version.Length == 0 ? $"Use {version ?? "the latest version"} for {id}"
            : $"Switch {id} to {version ?? "the latest version"}";
        return Enqueue(title, id, async (op, cancel) =>
        {
            op.Report($"Looking up {id} on NuGet…");
            IReadOnlyList<string> versions = await _nuget.GetVersionsAsync(id, cancel).ConfigureAwait(false);
            if (versions.Count == 0)
                throw new PackageException($"NuGet has no package called '{id}'.");

            // Unlisted versions are in the full list but not offered by default, as the author withdrew them.
            // Under central package management, a version the project already sets for it is the one it gets.
            string? centrally = NuGetPropsFile.CentralVersion(PropsPath, id);
            string? wanted = version
                ?? centrally
                ?? await _nuget.GetLatestListedAsync(id, includePreRelease: false, cancel).ConfigureAwait(false)
                ?? await _nuget.GetLatestListedAsync(id, includePreRelease: true, cancel).ConfigureAwait(false)
                ?? PackageVersion.Latest(versions)
                ?? PackageVersion.Latest(versions, includePreRelease: true)
                ?? versions[^1];

            string chosen;
            // Set centrally as a range or a property, it is taken as set there, which the feed's list can't check.
            if (centrally != null && wanted.Equals(centrally, StringComparison.OrdinalIgnoreCase) && !PackageVersion.TryParse(centrally, out _))
            {
                chosen = centrally;
                op.Note($"{id}'s version is set as {centrally} in {CentralFileShown}, so that's what it uses.");
            }
            else
            {
                // "13.0" and "13.0.0" are the same version; the feed's own spelling is the one written down.
                PackageVersion? parsed = PackageVersion.ParseOrNull(wanted);
                chosen = versions.FirstOrDefault(v => v.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    ?? versions.FirstOrDefault(v => parsed != null && PackageVersion.ParseOrNull(v) == parsed)
                    ?? throw new PackageException($"{id} has no version {wanted}. The newest is {PackageVersion.Latest(versions, true) ?? versions[^1]}.");
            }

            // A copy made while this waited counts as well.
            (_, PackageLock lockFile) = ReadState();
            if (LocalCopyOfNuGet(id, lockFile) is { } copied)
                throw new PackageException(CopiedAlready(id, copied.Name));

            using (PackageTransaction change = BeginChange(op))
            {
                NuGetPropsFile.Upsert(PropsPath, id, chosen, editorOnly, Project.DirectoryBuildPropsTemplate, op.Note);

                // Picked by the user now, so it stays when a package that brought it in is removed.
                bool claimed = false;
                foreach (PackageLockEntry entry in lockFile.Packages.Values)
                {
                    if (entry.IntroducedNuGet is not { } ids || ids.RemoveAll(i => i.Equals(id, StringComparison.OrdinalIgnoreCase)) == 0) continue;
                    if (ids.Count == 0) entry.IntroducedNuGet = null;
                    claimed = true;
                }
                if (claimed) lockFile.Save(LockPath);
                Finish(change, op);
            }
            ForgetStatus(id);
            op.InstalledName = id;
        }, touchesAssets: false);
    }

    // The Directory.Packages.props in use, as a path from the project, for messages.
    private string CentralFileShown => NuGetVersions.CentralFile is { } file
        ? Path.GetRelativePath(Project.RootPath, file).Replace('\\', '/') : NuGetPropsFile.CentralFileName;

    /// <summary>Moves a NuGet package between every script assembly and the editor scripts only.</summary>
    public PackageOperation SetNuGetEditorOnly(string id, bool editorOnly)
    {
        if (Find(id) is not { Source: PackageSource.NuGet } package)
            return Failed($"Change {id}", id, $"'{id}' is not a NuGet package of this project.");
        id = package.Name; // from here on the package found, never one spelled alike in another case
        if (package.Version.Length == 0)
            return Failed($"Change {id}", id, package.VersionSetAbove
                ? $"{id} has no version in {CentralFileShown}, above the project. Add one there first."
                : $"{id} has no version yet. Choose one under Version in the Package Manager first.");

        return Enqueue(editorOnly ? $"Make {id} editor only" : $"Make {id} available to game and editor scripts", id, (op, _) =>
        {
            InstalledPackage current = Current(id, p => p is { Source: PackageSource.NuGet, Version.Length: > 0 }, $"'{id}' is no longer a NuGet package of this project with a version.");
            op.Quiet = true; // the switch shows it
            using (PackageTransaction change = BeginChange(op))
            {
                NuGetPropsFile.Upsert(PropsPath, id, current.Version, editorOnly, Project.DirectoryBuildPropsTemplate);
                Finish(change, op);
            }
            return Task.CompletedTask;
        }, touchesAssets: false);
    }

    /// <summary>
    /// Makes a local copy of a NuGet package: its assemblies for the script framework go into a local package as
    /// plugins, its own NuGet dependencies stay referenced, and the reference itself is removed. For patching or
    /// keeping a package that may disappear from the feed.
    /// </summary>
    public PackageOperation MakeLocalCopyOfNuGet(string id)
    {
        if (Find(id) is not { Source: PackageSource.NuGet } package)
            return Failed($"Make a local copy of {id}", id, $"'{id}' is not a NuGet package of this project.");
        id = package.Name;
        if (!PackageVersion.TryParse(package.Version, out _))
            return Failed($"Make a local copy of {id}", id, package.Version.Length > 0
                ? $"{id} is set to {package.Version}, not one exact version, so there's nothing exact to copy."
                : package.VersionSetAbove
                    ? $"{id} has no version in {CentralFileShown}, above the project, so there's nothing exact to copy. Add one there first."
                    : $"{id} has no version yet, so there's nothing exact to copy. Choose one under Version in the Package Manager first.");

        string name = PackageDescriptor.ToValidName(id);
        return Enqueue($"Make a local copy of {id}", name, async (op, cancel) =>
        {
            InstalledPackage current = Current(id, p => p.Source == PackageSource.NuGet && PackageVersion.TryParse(p.Version, out _), $"'{id}' is no longer a NuGet package of this project with an exact version.");
            string target = EnsureNameFree(name);
            string work = NewWorkFolder("Downloads");
            string staged = Path.Combine(NewWorkFolder("Staging"), "package");
            try
            {
                await CopyNuGetAsync(op, current, name, target, work, staged, cancel).ConfigureAwait(false);
            }
            finally
            {
                TryDelete(work);
                TryDelete(Path.GetDirectoryName(staged)!);
            }
            op.InstalledName = name;
        }, covers: [id]);
    }

    private async Task CopyNuGetAsync(PackageOperation op, InstalledPackage package, string name, string target, string work, string staged, CancellationToken cancel)
    {
        string id = package.Name;
        op.Report($"Downloading {id} {package.Version}…");
        string nupkg = Path.Combine(work, "package.nupkg");
        await using (FileStream file = File.Create(nupkg))
        {
            var progress = new Progress<(long Received, long? Total)>(p => op.Report(
                $"Downloading {id} {package.Version}… {p.Received / 1024.0 / 1024.0:0.0} MB",
                p.Total is > 0 ? Math.Clamp(p.Received / (float)p.Total.Value, 0f, 1f) : -1f));
            await _nuget.DownloadPackageAsync(id, package.Version, file, cancel, progress).ConfigureAwait(false);
        }

        op.Report($"Unpacking {id}…");
        string pluginFolder = Path.Combine(staged, "Plugins", package.EditorOnly ? "Editor" : "");
        Directory.CreateDirectory(pluginFolder);

        PackageDescriptor descriptor;
        using (ZipArchive archive = ZipFile.OpenRead(nupkg))
        {
            ZipArchiveEntry nuspecEntry = archive.Entries.FirstOrDefault(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                ?? throw new PackageException($"{id} {package.Version} has no .nuspec; the download may be damaged.");
            XDocument nuspec;
            using (Stream s = nuspecEntry.Open()) nuspec = XDocument.Load(s);

            // lib/<framework>/ holds what a project compiles and runs against.
            List<(ZipArchiveEntry Entry, string[] Parts)> libs = archive.Entries
                .Select(e => (Entry: e, Parts: e.FullName.Replace('\\', '/').Split('/')))
                .Where(x => x.Parts.Length == 3 && x.Parts[0].Equals("lib", StringComparison.OrdinalIgnoreCase) && x.Parts[2].Length > 0)
                .ToList();
            string? framework = NuGetFrameworks.BestMatch(libs.Select(l => l.Parts[1]).Distinct(StringComparer.OrdinalIgnoreCase), NuGetFrameworks.ScriptFramework);
            if (framework == null)
                throw new PackageException($"{id} has no assemblies for {NuGetFrameworks.ScriptFramework}, so there is nothing to copy. It may be a build tool or analyzer package.");

            long total = 0;
            foreach ((ZipArchiveEntry entry, string[] parts) in libs.Where(l => l.Parts[1].Equals(framework, StringComparison.OrdinalIgnoreCase)))
            {
                string ext = Path.GetExtension(parts[2]);
                if (!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xml", StringComparison.OrdinalIgnoreCase)) continue;
                total += PackageFiles.ExtractFile(entry, Path.Combine(pluginFolder, Path.GetFileName(parts[2])), PackageFiles.Limits.Default.MaxFileBytes, cancel);
                if (total > PackageFiles.Limits.Default.MaxTotalBytes)
                    throw new PackageException($"{id}'s assemblies are larger than the size limit.");
            }

            if (archive.Entries.Any(e => e.FullName.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase)))
                op.Warn($"{id} also ships native libraries under runtimes/, which were not copied. Add them to the package's Plugins folder by hand if it needs them.");
            if (archive.Entries.Any(e => e.FullName.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase)))
                op.Warn($"{id} also ships analyzers or source generators, which a local copy does not run.");

            string Meta(string field) => nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == field)?.Value.Trim() ?? "";
            descriptor = new PackageDescriptor
            {
                Name = name,
                DisplayName = id,
                Version = package.Version,
                Description = Meta("description"),
                Author = Meta("authors"),
                License = Meta("license"),
            };
            foreach ((string depId, string depVersion) in NuGetClient.ReadDependencies(nuspec, NuGetFrameworks.ScriptFramework, out _))
                descriptor.NuGetDependencies[depId] = depVersion;
        }
        File.WriteAllText(Path.Combine(staged, PackageDescriptor.FileName), descriptor.ToJson());

        (ProjectManifest manifest, PackageLock lockFile) = ReadState();
        using (PackageTransaction change = BeginChange(op))
        {
            string hash = PrepareStaged(change, staged, target, previous: null);
            PlaceFolder(change, staged, target, isNew: true);

            NuGetPropsFile.Remove(PropsPath, id);

            // The copy's own dependencies are referenced in the scope the package had, so editor tooling stays out of builds.
            List<string> introduced = AddNuGetDependencies(name, descriptor, lockFile, op, package.EditorOnly);
            lockFile.Packages[name] = new PackageLockEntry
            {
                Origin = $"{NuGetOriginPrefix}{id}@{package.Version}",
                Version = package.Version,
                ContentHash = hash,
                InstalledAt = DateTime.UtcNow,
                IntroducedNuGet = introduced.Count > 0 ? introduced : null,
                EditorOnly = package.EditorOnly ? true : null,
            };
            WriteState(manifest, lockFile);
            Finish(change, op);
        }
        ForgetStatus(id);
        op.Note($"Commit {ShownFolder(name)}: the copy is the project's own now, so it's shared through version control.");
    }

    /// <summary>
    /// Makes sure Directory.Build.props references every NuGet package a source package needs, at least at the version
    /// it asks for. Returns the ids this added, so removing the package can take them back out.
    /// </summary>
    /// <param name="editorOnly">Whether a reference this adds is for editor scripts only. One already there keeps its scope.</param>
    private List<string> AddNuGetDependencies(string packageName, PackageDescriptor descriptor, PackageLock lockFile, PackageOperation op, bool editorOnly)
    {
        var introduced = new List<string>();
        if (descriptor.NuGetDependencies.Count == 0) return introduced;

        IReadOnlyList<NuGetReference> current = NuGetPropsFile.Read(PropsPath);
        // Read once for them all; a version this raises is written, and read again by nothing below.
        NuGetVersionInfo versions = NuGetPropsFile.ReadVersioning(PropsPath);
        bool setAbove = versions.Versioning == NuGetVersioning.CentralElsewhere;
        string setIn = versions.CentralFile is { } file ? Path.GetRelativePath(Project.RootPath, file).Replace('\\', '/') : "a file the Package Manager can't find";
        foreach ((string id, string version) in descriptor.NuGetDependencies)
        {
            if (!NuGetPropsFile.IsValidId(id) || !PackageVersion.TryParse(version, out PackageVersion wanted))
            {
                op.Warn($"{packageName} asks for NuGet package '{id}' {version}, which is not a valid id and version; skipped.");
                continue;
            }

            // A local copy of it puts its assemblies in the project already; a reference as well would clash.
            if (LocalCopyOfNuGet(id, lockFile) is { } copy)
            {
                if (PackageVersion.TryParse(copy.Version, out PackageVersion copied) && copied < wanted)
                    op.Warn($"{packageName} needs NuGet package {id} {version}, but the project uses its local copy {copy.Name}, which is {copy.Version}. For the newer one, revert the copy to NuGet and switch it to {version}.");
                else
                    op.Note($"{packageName} needs NuGet package {id}, which the project's local copy {copy.Name} provides.");
                continue;
            }

            // Under central package management the version that counts is the central one, for a reference already
            // there and for one being added (a version the project set already, newer than needed, stays).
            string? central = versions.VersionOf(id);
            // A version set as a range or a property can't be told against the one needed, so it is left as it is, for
            // whoever set it to check.
            string Unclear(string at, bool own) => $"{packageName} needs NuGet package {id} {version} or newer, and "
                + (own ? "its reference in Directory.Build.props" : setAbove ? $"{setIn}, above the project," : setIn)
                + $" sets it as {at}, which the Package Manager can't compare. Check that allows {version} or newer.";
            NuGetReference? have = current.Cast<NuGetReference?>().FirstOrDefault(r => r!.Value.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (have is not { } reference)
            {
                // Set above the project, a version that file doesn't list is its owner's to add; the rest of the
                // package goes in without it.
                if (setAbove && central == null)
                {
                    op.Warn($"{packageName} needs NuGet package {id} {version}, but the project's NuGet versions are set above it, in {setIn}, which doesn't list {id}, so it was not added. Add a PackageVersion for it there, then add {id} to the project.");
                    continue;
                }
                bool plain = PackageVersion.TryParse(central ?? "", out PackageVersion set);
                bool enough = plain && set >= wanted;
                // A version set above the project is the one it gets; it is raised there, by whoever owns that file.
                // One set as a range or a property, anywhere, is the project's choice and stays.
                bool keep = central != null && (setAbove || !plain);
                string adding = enough || keep ? central! : version;
                NuGetPropsFile.Upsert(PropsPath, id, adding, editorOnly, Project.DirectoryBuildPropsTemplate, op.Note);
                if (central != null && !plain)
                    op.Warn(Unclear(central, own: false));
                else if (!enough && setAbove)
                    op.Warn($"{packageName} needs NuGet package {id} {version} or newer, but {setIn}, above the project, sets {central}. Raise it there.");
                introduced.Add(id);
                continue;
            }

            string at = reference.Version.Length > 0 ? reference.Version : central ?? "";
            if (PackageVersion.TryParse(at, out PackageVersion installed) && installed < wanted)
            {
                if (setAbove && reference.Version.Length == 0)
                    op.Warn($"{packageName} needs NuGet package {id} {version} or newer, but {setIn}, above the project, sets {at}. Raise it there.");
                else
                {
                    NuGetPropsFile.Upsert(PropsPath, id, version, reference.EditorOnly, Project.DirectoryBuildPropsTemplate, op.Note);
                    op.Note($"Raised NuGet package {id} from {at} to {version}, which {packageName} needs.");
                }
            }
            else if (at.Length == 0)
            {
                // No version anywhere: one the project owns is set to what's needed; one set above is that file's to add.
                if (setAbove)
                    op.Warn($"{packageName} needs NuGet package {id} {version} or newer, but {setIn}, above the project, sets no version for it. Add one there, at least {version}.");
                else
                {
                    NuGetPropsFile.Upsert(PropsPath, id, version, reference.EditorOnly, Project.DirectoryBuildPropsTemplate, op.Note);
                    op.Note($"Set NuGet package {id} to {version}, which {packageName} needs: it had no version.");
                }
            }
            else if (!PackageVersion.TryParse(at, out _))
                op.Warn(Unclear(at, own: reference.Version.Length > 0));

            // An id another package introduced is still that package's to take away.
            foreach (PackageLockEntry other in lockFile.Packages.Values)
                if (other.IntroducedNuGet?.Contains(id, StringComparer.OrdinalIgnoreCase) == true && !introduced.Contains(id))
                    introduced.Add(id);
        }
        return introduced;
    }
}
