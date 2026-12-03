// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

public sealed partial class PackageManager
{
    // ================================================================
    //  Editing lock
    // ================================================================

    /// <summary>
    /// Locks or unlocks a source package. A locked package's files are read only on disk and the editor refuses to
    /// change them; an unlocked one can be edited in place, which an update of a GitHub package then overwrites.
    /// </summary>
    public PackageOperation SetEditable(string name, bool editable)
    {
        if (Find(name) is not { IsSourcePackage: true, IsMissing: false } found)
            return Failed(editable ? $"Unlock {name}" : $"Lock {name}", name, $"'{name}' is not an installed source package.");
        name = found.Name; // from here on the package found, never one spelled alike in another case

        return Enqueue(editable ? $"Unlock {found.Title}" : $"Lock {found.Title}", name, (op, _) =>
        {
            InstalledPackage package = Current(name, p => p is { IsSourcePackage: true, IsMissing: false, Folder: not null }, $"'{name}' is no longer an installed source package.");
            op.Quiet = true; // the switch shows it
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            using (PackageTransaction change = BeginChange(op))
            {
                bool byDefault = package.Source == PackageSource.Local;
                if (editable == byDefault) manifest.Editable.Remove(name);
                else manifest.Editable[name] = editable;

                WriteState(manifest, lockFile);
                PackageFiles.SetReadOnly(package.Folder!, !editable);
                Finish(change, op);
            }
            if (!editable && PackageFiles.IsGitClone(package.Folder!))
                op.Note($"{ShownFolder(name)} is a git clone, so only the editor keeps to the lock: its files aren't made read only, which would stop git updating them.");
            return Task.CompletedTask;
        }, touchesAssets: false);
    }

    /// <summary>The locked source packages of a project, by name (see <see cref="LockedPackages"/>).</summary>
    /// <param name="FromRepository">Installed from a repository, an orphan of one included: their files are the repository's.</param>
    /// <param name="Own">The project's own packages that were locked: their files are the project's, locked against slips.</param>
    public sealed record PackageLocks(HashSet<string> FromRepository, HashSet<string> Own);

    /// <summary>
    /// <paramref name="project"/>'s locked source packages, from its files alone (manifest, lock file and package
    /// folders, read as the package list reads them): for work done before a manager is attached, as migrating it.
    /// </summary>
    /// <exception cref="IOException">The manifest or the lock file couldn't be read, so which are locked isn't known; the message says which.</exception>
    public static PackageLocks LockedPackages(Projects.Project project)
    {
        ProjectManifest manifest = ReadForLocks(Path.Combine(project.PackagesPath, "manifest.json"), ProjectManifest.Load);
        PackageLock lockFile = ReadForLocks(Path.Combine(project.PackagesPath, "packages-lock.json"), PackageLock.Load);

        var fromRepository = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A package from a repository is locked unless unlocked.
        foreach (string name in manifest.Dependencies.Keys)
            if (!(manifest.Editable.TryGetValue(name, out bool editable) && editable)) fromRepository.Add(name);

        // So is an orphan, still as installed; one of the project's own is editable unless locked. A name in both places
        // is the one in Assets, as the asset database takes it.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in new[] { project.AssetPackagesPath, project.PackagesPath })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string folder in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(folder);
                if (name.StartsWith('.') || manifest.Dependencies.ContainsKey(name) || !seen.Add(name)) continue;
                bool? editable = manifest.Editable.TryGetValue(name, out bool e) ? e : null;
                if (OrphanMarker(folder, lockFile.Packages.GetValueOrDefault(name)) != null)
                {
                    if (editable != true) fromRepository.Add(name);
                }
                else if (editable == false) own.Add(name);
            }
        }
        return new PackageLocks(fromRepository, own);
    }

    // Unreadable or malformed alike: which are locked isn't known. A file that isn't there is an empty one.
    private static T ReadForLocks<T>(string path, Func<string, T> load)
    {
        try { return load(path); }
        catch (Exception ex)
        {
            throw new IOException($"{Projects.PackageFolders.FolderName}/{Path.GetFileName(path)} couldn't be read: {ex.Message}", ex);
        }
    }

    // ================================================================
    //  Local copies
    // ================================================================

    /// <summary>
    /// Turns a GitHub package into a local package the project owns: it stays where it is with the same asset GUIDs,
    /// becomes editable and committed with the project, and no longer follows GitHub. Where it came from is
    /// remembered, so it can be reverted.
    /// </summary>
    public PackageOperation MakeLocalCopy(string name)
    {
        if (Find(name) is not { Source: PackageSource.GitHub, IsMissing: false } found)
            return Failed($"Make a local copy of {name}", name, $"'{name}' is not a package installed from a repository.");
        name = found.Name;

        return Enqueue($"Make a local copy of {found.Title}", name, (op, _) =>
        {
            InstalledPackage package = Current(name, p => p is { Source: PackageSource.GitHub, IsMissing: false, Folder: not null }, $"'{name}' is no longer a package installed from a repository.");
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            string folder = package.Folder!;
            // The copy's origin is what is on disk, which after a pull may be another ref than the manifest asks for now.
            InstalledRecords.Entry? here = InstalledHere(name, folder, InstalledRecords.Load(InstalledPath));
            using (PackageTransaction change = BeginChange(op))
            {
                // A local package is found by its package.json, so one without gets one, named after its folder.
                string descriptorPath = Path.Combine(folder, PackageDescriptor.FileName);
                change.Snapshot(descriptorPath);
                PackageFiles.SetReadOnly(folder, false);
                if (!File.Exists(descriptorPath))
                {
                    File.WriteAllText(descriptorPath, new PackageDescriptor
                    {
                        Name = name,
                        DisplayName = package.Title,
                        Version = package.Version,
                        Description = package.Description,
                        Author = package.Author,
                    }.ToJson());
                }

                // The project owns it now, so it is committed with the project rather than restored.
                string ignore = Path.Combine(folder, ".gitignore");
                change.Snapshot(ignore);
                if (File.Exists(ignore) && File.ReadAllText(ignore) == GitHubIgnoreText) File.Delete(ignore);
                string marker = Path.Combine(folder, InstalledRecords.MarkerName);
                change.Snapshot(marker);
                if (File.Exists(marker)) File.Delete(marker);
                DropPlacingToken(folder);

                lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
                manifest.Dependencies.Remove(name);
                manifest.Editable.Remove(name);
                lockFile.Packages[name] = new PackageLockEntry
                {
                    Origin = here?.Spec ?? package.Spec,
                    OriginCommit = here?.Commit ?? package.Commit,
                    Version = package.Version,
                    // Changes are measured from the copy as made, the generated package.json included.
                    ContentHash = PackageFiles.ContentHash(folder),
                    InstalledAt = DateTime.UtcNow,
                    IntroducedNuGet = entry?.IntroducedNuGet,
                };
                WriteState(manifest, lockFile);
                Finish(change, op);
            }
            ForgetStatus(name);
            op.Note($"Commit {ShownFolder(name)}: the copy is the project's own now, so it's shared through version control.");
            return Task.CompletedTask;
        });
    }

    /// <summary>Whether <paramref name="package"/> is a local copy that <see cref="RevertToOrigin"/> can turn back into what it was copied from.</summary>
    public static bool CanRevert(InstalledPackage package)
        => package.IsLocalCopy && GitHubLocator.TryParse(package.Origin, out _);

    /// <summary>
    /// Makes a local copy the GitHub package it was copied from again, at the commit it was copied at. Every change made
    /// to the copy is dropped from the project; its files are kept under <see cref="BackupRoot"/>.
    /// </summary>
    public PackageOperation RevertToOrigin(string name)
    {
        if (Find(name) is not { } found || !CanRevert(found))
            return Failed($"Revert {name}", name, $"'{name}' is not a local copy of a package from a repository.");
        name = found.Name;

        GitHubLocator.TryParse(found.Origin, out GitHubLocator origin);
        return Enqueue($"Revert {found.Title} to {origin.Slug}", name, async (op, cancel) =>
        {
            InstalledPackage package = Current(name, p => p.IsLocalCopy, $"'{name}' is no longer a local copy.");
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();

            // Listing it in the manifest again makes the install take the copy's folder as this package's own to replace.
            // The copy's files are always kept: they may hold edits made before it was a copy, which its hash cannot tell.
            manifest.Dependencies[name] = origin.ToSpec();
            manifest.Editable.Remove(name);
            await InstallAsync(new StageRequest(origin, package.OriginCommit, null, null, ExpectedName: name, WithDependencies: true), manifest, lockFile, op,
                overwriteChanges: true, cancel, alwaysKeepOld: true).ConfigureAwait(false);

            // A .gitignore only stops new files: whatever the copy had committed stays tracked until it is untracked.
            op.Note($"If the copy was committed, version control still tracks its files. To stop committing them, run: git rm -r --cached \"{ShownFolder(name)}\"");
        });
    }

    // ================================================================
    //  Local packages
    // ================================================================

    /// <summary>Copies the package in <paramref name="sourceFolder"/> (a folder with a package.json) into the project as a local package.</summary>
    public PackageOperation AddFromDisk(string sourceFolder)
    {
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(sourceFolder, out string? readError);
        if (descriptor == null)
            return Failed("Add package from disk", null, readError ?? "The folder has no package.json.");
        if (!PackageDescriptor.IsValidName(descriptor.Name, out string nameError))
            return Failed("Add package from disk", null, $"The package.json name '{descriptor.Name}' cannot be used: {nameError}");

        // A folder inside the project would be copied into itself; one around it would copy the whole project.
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        string project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Project.RootPath));
        if (IsSameOrInside(full, project))
            return Failed("Add package from disk", null, "That folder is inside this project. Add a package from outside the project, or move the folder to the project's Packages folder yourself.");
        if (IsSameOrInside(project, full))
            return Failed("Add package from disk", null, "That folder holds this project. Pick the package's own folder.");

        string name = descriptor.Name;
        return Enqueue($"Add {descriptor.Title} from disk", name, (op, cancel) =>
        {
            string target = EnsureNameFree(name);
            op.Report($"Copying {descriptor.Title}…");
            string staged = Path.Combine(NewWorkFolder("Staging"), "package");
            try
            {
                // Nothing hidden: no asset, and a clone's .git, which can be large, isn't even read.
                PackageFiles.CopyDirectory(full, staged, includeMeta: true, cancel, leaveOut: n => n.StartsWith('.'));

                (ProjectManifest manifest, PackageLock lockFile) = ReadState();
                using (PackageTransaction change = BeginChange(op))
                {
                    string hash = PrepareStaged(change, staged, target, previous: null);
                    PlaceFolder(change, staged, target, isNew: true);

                    List<string> introduced = AddNuGetDependencies(name, descriptor, lockFile, op, editorOnly: false);
                    lockFile.Packages[name] = new PackageLockEntry
                    {
                        Version = descriptor.Version,
                        ContentHash = hash,
                        InstalledAt = DateTime.UtcNow,
                        IntroducedNuGet = introduced.Count > 0 ? introduced : null,
                    };
                    WriteState(manifest, lockFile);
                    Finish(change, op);
                }
            }
            finally
            {
                TryDelete(Path.GetDirectoryName(staged)!);
            }
            op.InstalledName = name;
            return Task.CompletedTask;
        });
    }

    private static bool IsSameOrInside(string path, string folder)
        => path.Equals(folder, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The options of a new local package.</summary>
    public sealed record NewPackageOptions(string Name, string DisplayName, string Description = "", string Author = "", bool WithAssemblies = true);

    /// <summary>
    /// Creates an empty local package: a package.json, a README, and (by default) Runtime and Editor folders with their
    /// own assembly definitions, the layout Unity packages use.
    /// </summary>
    public PackageOperation CreateLocal(NewPackageOptions options)
    {
        if (!PackageDescriptor.IsValidName(options.Name, out string nameError))
            return Failed("Create package", null, nameError);

        string name = options.Name;
        return Enqueue($"Create {(string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName)}", name, (op, _) =>
        {
            string target = EnsureNameFree(name);
            string staged = Path.Combine(NewWorkFolder("Staging"), "package");
            try
            {
                Directory.CreateDirectory(staged);
                var descriptor = new PackageDescriptor
                {
                    Name = name,
                    DisplayName = string.IsNullOrWhiteSpace(options.DisplayName) ? name : options.DisplayName.Trim(),
                    Version = "0.1.0",
                    Description = options.Description.Trim(),
                    Author = options.Author.Trim(),
                };
                File.WriteAllText(Path.Combine(staged, PackageDescriptor.FileName), descriptor.ToJson());
                File.WriteAllText(Path.Combine(staged, "README.md"), $"# {descriptor.Title}\n\n{(descriptor.Description.Length > 0 ? descriptor.Description : "Describe what this package does.")}\n");

                if (options.WithAssemblies)
                {
                    string assembly = AssemblyNameFor(name);
                    Directory.CreateDirectory(Path.Combine(staged, "Runtime"));
                    Directory.CreateDirectory(Path.Combine(staged, "Editor"));
                    new AssemblyDefinition { Name = assembly }.WriteToFile(Path.Combine(staged, "Runtime", assembly + AssemblyDefinitionDatabase.Extension));
                    new AssemblyDefinition
                    {
                        Name = assembly + ".Editor",
                        References = [assembly],
                        IncludePlatforms = [BuildPlatforms.Editor],
                    }.WriteToFile(Path.Combine(staged, "Editor", assembly + ".Editor" + AssemblyDefinitionDatabase.Extension));
                }

                (ProjectManifest manifest, PackageLock lockFile) = ReadState();
                using (PackageTransaction change = BeginChange(op))
                {
                    PrepareStaged(change, staged, target, previous: null);
                    PlaceFolder(change, staged, target, isNew: true);

                    // A lock entry left by a package of this name that was deleted by hand belongs to it, not this one.
                    lockFile.Packages.Remove(name);
                    manifest.Editable.Remove(name);
                    WriteState(manifest, lockFile);
                    Finish(change, op);
                }
            }
            finally
            {
                TryDelete(Path.GetDirectoryName(staged)!);
            }
            op.InstalledName = name;
            return Task.CompletedTask;
        });
    }

    /// <summary>com.studio.cool-tool → Studio.CoolTool: a C# style assembly name for a package name.</summary>
    public static string AssemblyNameFor(string packageName)
    {
        IEnumerable<string> parts = packageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Count() > 1 && parts.First() is "com" or "org" or "net" or "io" or "dev") parts = parts.Skip(1);
        string Pascal(string part) => string.Concat(part.Split('-', '_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        string result = string.Join('.', parts.Select(Pascal));
        return result.Length > 0 && !char.IsDigit(result[0]) ? result : "Package." + result;
    }

    /// <summary>Copies a source package, .meta files included, to <c>&lt;destination&gt;/&lt;name&gt;</c>, for use in another project.</summary>
    public PackageOperation ExportCopy(string name, string destinationFolder)
    {
        if (Find(name) is not { IsSourcePackage: true, IsMissing: false } found)
            return Failed($"Export {name}", name, $"'{name}' is not an installed source package.");
        name = found.Name;

        string target = Path.GetFullPath(Path.Combine(destinationFolder, name));
        return Enqueue($"Export {found.Title}", name, (op, cancel) =>
        {
            InstalledPackage package = Current(name, p => p is { IsSourcePackage: true, IsMissing: false, Folder: not null }, $"'{name}' is no longer an installed source package.");
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new PackageException($"'{target}' already exists and is not empty.");
            // A copy inside this project would be imported a second time, with the same asset GUIDs as the original.
            if (IsSameOrInside(target, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Project.RootPath))))
                throw new PackageException("A package cannot be exported into this project. Pick a folder outside it.");

            // Copied beside its place first, so a failure part way never leaves a half package that looks whole.
            string partial = $"{target}.partial-{Guid.NewGuid().ToString("N")[..8]}";
            try
            {
                op.Report($"Copying {package.Title} to {destinationFolder}…");
                // The export is for committing somewhere else, so the restore-only files stay behind, and so does a
                // clone's .git: its history is of the repository, not of the copy.
                PackageFiles.CopyDirectory(package.Folder!, partial, includeMeta: true, cancel, leaveOut: PackageFiles.IsGit);
                PackageFiles.SetReadOnly(partial, false);

                string ignore = Path.Combine(partial, ".gitignore");
                if (File.Exists(ignore) && File.ReadAllText(ignore) == GitHubIgnoreText) File.Delete(ignore);
                string marker = Path.Combine(partial, InstalledRecords.MarkerName);
                if (File.Exists(marker)) File.Delete(marker);
                DropPlacingToken(partial);

                if (!File.Exists(Path.Combine(partial, PackageDescriptor.FileName)))
                {
                    File.WriteAllText(Path.Combine(partial, PackageDescriptor.FileName), new PackageDescriptor
                    {
                        Name = name,
                        DisplayName = package.Title,
                        Version = package.Version,
                        Description = package.Description,
                        Author = package.Author,
                    }.ToJson());
                }

                if (Directory.Exists(target)) Directory.Delete(target); // empty, as checked above
                Directory.Move(partial, target);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }
            op.Note($"Exported to {target}.");
            return Task.CompletedTask;
        }, touchesAssets: false);
    }

    // ================================================================
    //  Removal
    // ================================================================

    /// <summary>
    /// Removes a package of any kind. A source package's folder is deleted along with the NuGet packages and the
    /// dependency packages that only it brought in; a NuGet package's reference is taken out of Directory.Build.props.
    /// The files of a local package, or of a GitHub package with changes of its own, are kept under
    /// <see cref="BackupRoot"/>.
    /// </summary>
    /// <param name="alsoConfirmed">
    /// The packages the user was shown going with it, when there was a dialog: what else goes is those at most, so one
    /// that became removable since stays.
    /// </param>
    /// <param name="nugetConfirmed">The same, for the NuGet packages that go with it.</param>
    public PackageOperation Remove(string name, IReadOnlyCollection<string>? alsoConfirmed = null, IReadOnlyCollection<string>? nugetConfirmed = null)
    {
        if (Find(name) is not { } found)
            return Failed($"Remove {name}", name, $"'{name}' is not installed.");
        name = found.Name;

        return Enqueue($"Remove {found.Title}", name, (op, cancel) =>
        {
            InstalledPackage package = Current(name, _ => true, $"'{name}' is no longer installed.");
            if (package.Source == PackageSource.NuGet)
            {
                using PackageTransaction nugetChange = BeginChange(op);
                NuGetPropsFile.Remove(PropsPath, name);
                Finish(nugetChange, op);
                return Task.CompletedTask;
            }

            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            List<InstalledPackage> removing = [package, .. PackagesRemovedWith(name, lockFile)
                .Where(n => alsoConfirmed == null || alsoConfirmed.Contains(n, StringComparer.OrdinalIgnoreCase)).Select(Find).OfType<InstalledPackage>()];
            var kept = new List<(string Name, string Folder)>();

            using (PackageTransaction change = BeginChange(op))
            {
                var removedNuGet = new List<string>();
                foreach (InstalledPackage target in removing)
                {
                    op.Report($"Removing {target.Title}…");
                    lockFile.Packages.TryGetValue(target.Name, out PackageLockEntry? entry);
                    if (target.Folder != null && Directory.Exists(target.Folder))
                    {
                        // Files the project would otherwise lose for good are kept: the project's own, edits, or a git
                        // clone, whose history its files don't show. Past BeginChange nothing is cancelled, so the hash
                        // is not either. Judged once put aside, where nothing writes to it any more, so an edit saved
                        // meanwhile is kept too.
                        string? backup = null;
                        TakeFolder(change, target.Folder, keepIf: aside =>
                            target.Source == PackageSource.Local || PackageFiles.IsGitClone(aside)
                                || HasLocalChanges(aside, target.InstalledHash, CancellationToken.None) != false
                                ? backup = NewBackupFolder(target.Name)
                                : null);
                        if (backup != null) kept.Add((target.Name, backup));
                    }

                    manifest.Dependencies.Remove(target.Name);
                    manifest.Editable.Remove(target.Name);
                    lockFile.Packages.Remove(target.Name);
                    removedNuGet.AddRange(RemovableNuGet(target.Name, entry, removing.Select(p => p.Name)));
                    if (!target.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        op.Note($"Removed {target.Title} too, which only {package.Title} needed.");
                }

                foreach (string id in removedNuGet.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(id => nugetConfirmed == null || nugetConfirmed.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    if (NuGetPropsFile.Remove(PropsPath, id))
                        op.Note($"Removed NuGet package {id}, which only {package.Title} needed.");

                WriteState(manifest, lockFile);
                Finish(change, op);
            }

            foreach (InstalledPackage target in removing) ForgetStatus(target.Name);
            foreach ((string removedName, string folder) in kept)
                if (Directory.Exists(folder))
                    op.Note($"The files of {removedName} were kept in {ProjectRelative(folder)}.");
            return Task.CompletedTask;
        });
    }

    /// <summary>The NuGet ids removing <paramref name="name"/> would take with it: those it added that no other package needs.</summary>
    public IReadOnlyList<string> NuGetRemovedWith(string name)
    {
        PackageLock lockFile = TryReadLock();
        List<string> removing = [name, .. PackagesRemovedWith(name, lockFile)];
        return [.. removing.SelectMany(n => RemovableNuGet(n, lockFile.Packages.GetValueOrDefault(n), removing)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The packages removing <paramref name="name"/> would take with it: GitHub packages installed only as its
    /// dependencies, which nothing staying needs, and which are locked and unchanged.
    /// </summary>
    public IReadOnlyList<string> PackagesRemovedWith(string name) => PackagesRemovedWith(name, TryReadLock());

    private List<string> PackagesRemovedWith(string name, PackageLock lockFile)
    {
        var removing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        var result = new List<string>();
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (InstalledPackage candidate in _packages)
            {
                if (candidate.Source != PackageSource.GitHub || candidate.IsMissing || candidate.Editable || removing.Contains(candidate.Name)) continue;
                if (!lockFile.Packages.TryGetValue(candidate.Name, out PackageLockEntry? entry) || entry.AddedFor == null) continue;
                if (StatusOf(candidate.Name).Modified == true || candidate.Folder != null && PackageFiles.IsGitClone(candidate.Folder)) continue;

                bool neededByRemoved = _packages.Any(p => removing.Contains(p.Name) && p.Dependencies.ContainsKey(candidate.Name));
                bool neededByStaying = _packages.Any(p => !removing.Contains(p.Name) && p.Dependencies.ContainsKey(candidate.Name));
                if (!neededByRemoved || neededByStaying) continue;

                removing.Add(candidate.Name);
                result.Add(candidate.Name);
                grew = true;
            }
        }
        return result;
    }

    private PackageLock TryReadLock()
    {
        try { return PackageLock.Load(LockPath); }
        catch (Exception) { return new PackageLock(); }
    }

    private List<string> RemovableNuGet(string name, PackageLockEntry? entry, IEnumerable<string> alsoRemoving)
    {
        if (entry?.IntroducedNuGet is not { Count: > 0 } introduced) return [];
        var leaving = new HashSet<string>(alsoRemoving.Append(name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> stillNeeded = new(_packages
            .Where(p => !leaving.Contains(p.Name))
            .SelectMany(p => p.NuGetDependencies.Keys.Concat(p.IntroducedNuGet)), StringComparer.OrdinalIgnoreCase);
        return [.. introduced.Where(id => !stillNeeded.Contains(id))];
    }

    /// <summary>The folder a new package called <paramref name="name"/> goes in, once it is checked to be free.</summary>
    private string EnsureNameFree(string name)
    {
        string folder = PackageFolder(name);
        if (Directory.Exists(folder) || Find(name) is { IsSourcePackage: true })
            throw new PackageException($"A package named '{name}' is already installed.");
        return folder;
    }
}
