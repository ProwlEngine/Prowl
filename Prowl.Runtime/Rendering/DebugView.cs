// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Graphite.Rendering;

namespace Prowl.Runtime.Rendering;

/// <summary>
/// What a view shows in place of the lit scene: one part of its GBuffer, which views on the forward path do not have, or
/// the scene SDF traced from the camera.
/// </summary>
public enum DebugViewMode
{
    Lit,
    BaseColor,
    Metalness,
    Normals,
    Roughness,
    Specular,
    Occlusion,
    ShadingModel,
    Custom,
    Baked,
    Emission,
    Motion,
    Depth,
    SdfNormals,
    SdfAlbedo,
    SdfInstances,
    SdfSteps,
    SdfDistance,
    SdfCascades,
}

public static class DebugViews
{
    private static Renderer? s_renderer;
    private static GBufferDebug? s_debug;
    private static SceneSdfDebug? s_sdfDebug;
    private static readonly List<RenderFeature> s_list = [];
    private static IReadOnlyList<RenderFeature>? s_with;

    /// <summary>
    /// The extra features of a render showing a mode, after the ones given: the same list back for the lit scene. One
    /// render at a time shows a mode, as the scene view does.
    /// </summary>
    public static IReadOnlyList<RenderFeature>? Features(DebugViewMode mode, IReadOnlyList<RenderFeature>? with = null)
    {
        if (mode == DebugViewMode.Lit || Graphics.Renderer is not { } renderer) return with;
        if (s_renderer != renderer || s_debug == null || s_sdfDebug == null)
        {
            s_renderer = renderer;
            s_debug = new GBufferDebug(renderer);
            s_sdfDebug = new SceneSdfDebug(renderer);
            s_with = null;
            s_list.Clear();
        }

        RenderFeature shown;
        if (mode >= DebugViewMode.SdfNormals)
        {
            s_sdfDebug.Mode = (SceneSdfDebugMode)(mode - DebugViewMode.SdfNormals);
            shown = s_sdfDebug;
        }
        else
        {
            s_debug.Mode = (GBufferDebugMode)((int)mode - 1);
            shown = s_debug;
        }
        if (s_list.Count == 0 || !ReferenceEquals(s_with, with) || !ReferenceEquals(s_list[^1], shown))
        {
            s_with = with;
            s_list.Clear();
            if (with != null) s_list.AddRange(with);
            s_list.Add(shown);
        }
        return s_list;
    }
}
