// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Runs the weaver commands of installed packages over a freshly emitted assembly. A command is a program and its arguments,
/// with {assembly} standing for the file to rewrite in place. A non-zero exit fails the compile.
/// </summary>
internal static class AssemblyWeaver
{
    public sealed record Result(byte[] Image, List<string> Errors);

    // The assembly goes in a folder of its own, beside the package assemblies it references, so a weaver finds them.
    public static Result Run(byte[] image, string assemblyName, IReadOnlyList<string[]> commands, IEnumerable<string> referencePaths)
    {
        var errors = new List<string>();
        string dir = Path.Combine(Path.GetTempPath(), "prowl-weave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (string reference in referencePaths.Where(r => !ScriptCompiler.IsFrameworkAssembly(Path.GetFileNameWithoutExtension(r))))
                File.Copy(reference, Path.Combine(dir, Path.GetFileName(reference)), overwrite: true);
            string target = Path.Combine(dir, assemblyName + ".dll");
            File.WriteAllBytes(target, image);

            foreach (string[] command in commands)
            {
                string[] args = [.. command.Skip(1).Select(a => a.Replace("{assembly}", target))];
                (int code, string stdout, string stderr) = ScriptCompiler.RunCommand(command[0], args, dir);
                if (code == 0) continue;
                string output = (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
                errors.Add($"The weaver '{string.Join(' ', command.Select(a => a.Replace("{assembly}", assemblyName + ".dll")))}' failed (exit {code}): {output}");
                return new Result(image, errors);
            }
            return new Result(File.ReadAllBytes(target), errors);
        }
        finally
        {
            // Copied references keep their read-only flag (as from a read-only package), which stops Windows deleting them.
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
