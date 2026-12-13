// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;

namespace Prowl.Editor.Migration.Releases;

internal sealed partial class Release_1_0
{
    /// <summary>
    /// Scripts and folders are tracked without a .meta now, so the ones earlier editors wrote beside every .cs file and
    /// folder are deleted. Nothing referred to a script or a folder by its GUID, so none of them held anything worth
    /// keeping. Other files without an importer keep theirs, as an importer only a project script registers may handle
    /// them, and that is not known before the scripts compile.
    /// </summary>
    internal static void DeleteScriptAndFolderMetas(MigrationContext ctx)
    {
        foreach (string metaPath in ctx.Project.EnumerateContent("*.meta").ToList())
        {
            string owner = metaPath[..^".meta".Length];
            bool script = owner.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(owner);
            if (!script && !Directory.Exists(owner)) continue;

            ctx.Write(metaPath, () =>
            {
                File.SetAttributes(metaPath, FileAttributes.Normal);
                File.Delete(metaPath);
            });
        }
    }
}
