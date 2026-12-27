// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.Registries;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor;

internal static class VideoCreators
{
    [FileIconProvider]
    static void Register()
    {
        EditorRegistries.RegisterFileIcon(".webm", EditorIcons.FileVideo);
        AssetTypeStyles.Register(".webm", new AssetTypeStyle { Icon = EditorIcons.Film_I, Color = System.Drawing.Color.FromArgb(255, 251, 113, 133) });
    }

    [MenuItem("GameObject/Video/Video Player", priority: 82, Icon = EditorIcons.Video)]
    static void CreateVideoPlayer()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Video Player", MenuContext.ActiveGameObject);
        // A thin 16:9 screen, the right way round from both sides. With no material of its own the player gives it an unlit
        // one, which shows the video as it is whatever the lighting.
        MeshRenderer renderer = go.AddComponent<MeshRenderer>();
        renderer.Mesh = AssetDatabase.Get<Mesh>(BuiltInAssets.GuidForMesh(DefaultModel.Cube));
        go.Transform.LocalScale = new Float3(1.6f, 0.9f, 0.01f);
        renderer.ShadowCasting = ShadowCasting.Off;
        go.AddComponent<VideoPlayer>();
    }
}
