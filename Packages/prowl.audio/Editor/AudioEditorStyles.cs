// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Drawing;
using System.IO;

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Registries;
using Prowl.Editor.Theming;

namespace Prowl.Editor;

internal static class AudioEditorStyles
{
    private static readonly string[] s_clipExtensions = [".mp3", ".wav", ".ogg", ".flac"];

    [FileIconProvider]
    static void Register()
    {
        EditorRegistries.RegisterFileIcons(EditorIcons.FileAudio, s_clipExtensions);

        var style = new AssetTypeStyle { Icon = EditorIcons.Music_I, Color = Color.FromArgb(255, 52, 211, 238) };
        foreach (string extension in s_clipExtensions) AssetTypeStyles.Register(extension, style);
        AssetTypeStyles.Register(".audiomixer", style);
    }

    [ScriptTemplate("Audio One-Shot",
        "Plays an AudioClip on Start or when Play() is called. Component picks up an AudioSource automatically.",
        EditorIcons.VolumeHigh, Order = 100)]
    static string OneShotTemplate(string className)
    {
        using Stream stream = typeof(AudioEditorStyles).Assembly.GetManifestResourceStream("NewAudioOneShot.cstemplate")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("{[className]}", className);
    }
}
