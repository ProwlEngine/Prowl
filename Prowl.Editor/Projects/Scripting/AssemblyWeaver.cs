// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Packages;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Rewrites a freshly emitted assembly as its packages ask: Fody weavers first, through the Fody package's own task, then the
/// MSBuild targets of packages that have some, through the user's .NET SDK. Any error fails the compile.
/// </summary>
internal static class AssemblyWeaver
{
    public sealed record Result(byte[] Image, List<string> Errors);

    public static Result Run(byte[] image, string assemblyName, WeavePlan plan, IEnumerable<string> referencePaths)
    {
        var errors = new List<string>();
        string dir = Path.Combine(Path.GetTempPath(), "prowl-weave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string target = Path.Combine(dir, assemblyName + ".dll");
            File.WriteAllBytes(target, image);
            string[] references = [.. referencePaths.Distinct(StringComparer.OrdinalIgnoreCase)];

            if (plan.FodyWeavers.Count > 0) FodyHost.Weave(plan, target, references, dir, errors);
            if (errors.Count == 0 && plan.MsBuildPackages.Count > 0) MsBuildBridge.Run(plan, target, references, dir, errors);
            return new Result(errors.Count > 0 ? image : File.ReadAllBytes(target), errors);
        }
        finally
        {
            // Files copied from a read-only package keep that flag, which stops Windows deleting them.
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
