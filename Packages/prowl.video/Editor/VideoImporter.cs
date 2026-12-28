// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Video;

namespace Prowl.Editor.Importers;

/// <summary>Imports WebM files as <see cref="VideoClip"/>s, which keep the file as it is.</summary>
[ImporterFor(".webm")]
public sealed class VideoImporter : AssetImporter
{
    /// <inheritdoc/>
    public override int Version => 1;

    /// <inheritdoc/>
    public override bool Import(ImportContext ctx)
    {
        try
        {
            // The bytes rather than the path, which means nothing in a built game.
            ctx.SetMainAsset(new VideoClip(File.ReadAllBytes(ctx.AbsolutePath)) { Name = ctx.FileName });
            return true;
        }
        catch (Exception ex) when (ex is VideoException or IOException or UnauthorizedAccessException)
        {
            Debug.LogError($"Failed to import video: {ctx.AbsolutePath}\n{ex.Message}");
            return false;
        }
    }
}
