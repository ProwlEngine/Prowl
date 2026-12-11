// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Prowl.Editor.Packages;
using Prowl.Editor.Projects;
using Prowl.Runtime;

namespace Prowl.Editor.Migration;

/// <summary>
/// Marks a static method taking a <see cref="MigrationContext"/> as the step that brings a project up to a version of
/// its package. It also runs in projects new to the package, so it must leave files already in that format alone.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PackageMigrationAttribute(string package, string version) : Attribute
{
    public string Package { get; } = package;
    public string Version { get; } = version;
}

/// <summary>Runs the migration steps packages declare with <see cref="PackageMigrationAttribute"/>, oldest first.</summary>
internal static class PackageMigrations
{
    private static readonly List<(string Package, PackageVersion Version, MethodInfo Method)> s_steps = [];
    private static bool s_checked;

    public static void Clear()
    {
        s_steps.Clear();
        s_checked = false;
    }

    public static void Scan(MethodInfo method)
    {
        if (method.GetCustomAttribute<PackageMigrationAttribute>() is not { } attr) return;
        if (PackageVersion.TryParse(attr.Version, out PackageVersion version)) s_steps.Add((attr.Package, version, method));
        else Debug.LogError($"[Editor] {method.DeclaringType?.Name}.{method.Name} migrates to '{attr.Version}', which is not a version.");
    }

    /// <summary>Runs what the open project still needs, once after each scan. A step that fails is tried again after the next.</summary>
    public static void RunPending()
    {
        if (s_checked || Project.Current is not { } project) return;
        s_checked = true;

        var context = new MigrationContext(project);
        bool backedUp = false;
        context.BeforeWrite = () =>
        {
            if (backedUp) return;
            backedUp = true;
            Debug.Log($"Backed up '{project.Name}' to {ProjectMigration.Backup(project)}");
        };

        foreach (var package in s_steps.GroupBy(s => s.Package).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            try { Run(project, package.Key, context, package); }
            catch (Exception ex) { Debug.LogException($"Migrating '{project.Name}' for {package.Key} failed", ex); }
        }

        if (context.ChangedFiles.Count > 0) EditorAssetBackend.Instance?.Refresh();
        context.WarnHeldPackages();
    }

    private static void Run(Project project, string package, MigrationContext context,
        IEnumerable<(string Package, PackageVersion Version, MethodInfo Method)> steps)
    {
        PackageVersion? done = PackageVersion.ParseOrNull(project.MigratedPackageVersion(package));
        foreach (var version in steps.Where(s => done is not { } d || s.Version > d).GroupBy(s => s.Version).OrderBy(v => v.Key))
        {
            foreach ((_, _, MethodInfo method) in version)
            {
                int before = context.ChangedFiles.Count;
                context.BeginStep($"{package}-{version.Key}-{method.Name}");
                method.CreateDelegate<Action<MigrationContext>>()(context);
                context.EndStep();
                Debug.Log($"Migration {package} {version.Key} '{method.Name}': {context.ChangedFiles.Count - before} files changed.");
            }
            project.MarkPackageMigrated(package, version.Key.ToString());
        }
    }
}
