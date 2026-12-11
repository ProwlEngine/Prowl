// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>A short message the scene tools' status line shows for a moment, such as why an edit was refused.</summary>
public static class SceneStatus
{
    private static string? s_message;
    private static long s_until;

    public static void Flash(string message)
    {
        s_message = message;
        s_until = Environment.TickCount64 + 1500;
    }

    public static string? Current => Environment.TickCount64 < s_until ? s_message : null;
}
