// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.GUI.Registries;
using Prowl.Editor.Importers;
using Prowl.Editor.Inspector;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;

namespace Prowl.Editor;

/// <summary>
/// Registers animation asset icons, browser styles, and imported <see cref="AnimationClip"/> sub-asset saving hooks.
/// </summary>
public static class AnimationAssetBackendExtensions
{
    private static readonly Color s_cyan = Color.FromArgb(255, 52, 211, 238);

    [FileIconProvider]
    private static void RegisterStyles()
    {
        EditorRegistries.RegisterFileIcons(EditorIcons.Film, ".animclip");
        EditorRegistries.RegisterFileIcons(EditorIcons.DiagramProject, ".animgraph");

        AssetTypeStyles.Register(".animclip", new AssetTypeStyle { Icon = EditorIcons.Film_I, Color = s_cyan });
        AssetTypeStyles.Register(".animgraph", new AssetTypeStyle { Icon = EditorIcons.DiagramProject_I, Color = s_cyan });
    }

    [InitializeOnLoad]
    private static void RegisterHooks()
    {
        EditorAssetBackend.RegisterImportedSubAssetSaver(typeof(AnimationClip), SaveImportedAnimationSubAsset);
    }

    /// <summary>
    /// True when <paramref name="assetId"/> is an <see cref="AnimationClip"/> sub-asset produced by an importer
    /// whose source file is non-Echo (e.g. <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>).
    /// </summary>
    public static bool IsImportedAnimationSubAsset(this EditorAssetBackend backend, Guid assetId, out AssetEntry? parentEntry)
        => backend.TryGetImportedSubAssetParent(assetId, typeof(AnimationClip), out parentEntry);

    private static bool SaveImportedAnimationSubAsset(EditorAssetBackend backend, Asset subAsset, AssetEntry modelEntry)
    {
        if (subAsset is not AnimationClip clip || Project.Current is not { } project)
            return false;

        string absoluteModelPath = project.GetAbsolutePath(modelEntry.Path);
        string metaPath = MetaFile.GetMetaPath(absoluteModelPath);

        string sourceName = !string.IsNullOrEmpty(clip.SourceName) ? clip.SourceName : clip.Name;
        var takeEvents = new List<AnimationClipEvent>(clip.PropertyEvents.Count);
        for (int i = 0; i < clip.PropertyEvents.Count; i++)
        {
            AnimationClipEvent copy = clip.PropertyEvents[i].Clone();
            copy.Time = MathF.Max(0f, copy.Time + clip.TakeStart);
            copy.EndTime = copy.IsRange ? MathF.Max(copy.Time + 1e-4f, copy.EndTime + clip.TakeStart) : copy.Time;
            takeEvents.Add(copy);
        }

        bool loop = clip.Loop;
        void ApplyClipPatch(EchoObject settings)
        {
            new EditorModelImporter().UpgradeSettings(settings);
            AnimationImportOverrides.WritePropertyEvents(settings, sourceName, takeEvents);
            AnimationImportOverrides.ClipBlock(settings, sourceName)[AnimationImportSettings.ClipLoop] = new EchoObject(loop);
        }

        if (File.Exists(metaPath))
        {
            try
            {
                MetaFileData meta = MetaFile.Read(metaPath);
                meta.Settings ??= EchoObject.NewCompound();
                ApplyClipPatch(meta.Settings);
                MetaFile.Write(metaPath, meta);
                ImportSettingsEditor.Edit(modelEntry.Guid, ApplyClipPatch);
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogError($"Failed to save animation events to '{metaPath}': {ex.Message}");
                return false;
            }
        }

        return backend.UpdateSubAssetCache(clip, modelEntry);
    }
}
