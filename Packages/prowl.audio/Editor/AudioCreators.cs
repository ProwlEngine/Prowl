// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor;

internal static class AudioCreators
{
    [MenuItem("GameObject/Audio/Audio Source", priority: 80, Icon = EditorIcons.VolumeHigh)]
    static void CreateAudioSource()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Audio Source", MenuContext.ActiveGameObject);
        go.AddComponent<AudioSource>();
    }

    [MenuItem("GameObject/Audio/Audio Listener", priority: 81, Icon = EditorIcons.Headphones)]
    static void CreateAudioListener()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Audio Listener", MenuContext.ActiveGameObject);
        go.AddComponent<AudioListener>();
    }
}
