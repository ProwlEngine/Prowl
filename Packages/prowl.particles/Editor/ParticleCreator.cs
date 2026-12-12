// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.ParticleSystem;
using Prowl.Runtime.Resources;

namespace Prowl.Editor;

public static class ParticleCreator
{
    [MenuItem("GameObject/Effects/Particle System", priority: 60, Icon = EditorIcons.SprayCanSparkles)]
    static void CreateParticleSystem()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Particle System", MenuContext.ActiveGameObject);
        ParticleSystemComponent ps = go.AddComponent<ParticleSystemComponent>();
        ps.Renderer.Material = AssetDatabase.Get<Material>(ParticleDefaults.Material);
        ps.Initial.StartLifetime = new MinMaxCurve(2f);
        ps.Initial.StartSpeed = new MinMaxCurve(3f);
        ps.Initial.StartSize = new MinMaxCurve(0.2f);
    }
}
