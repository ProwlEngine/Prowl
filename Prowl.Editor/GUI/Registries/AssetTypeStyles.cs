// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Drawing;

using Prowl.Editor.Theming;
using Prowl.OrigamiUI;

namespace Prowl.Editor.GUI.Registries;

/// <summary>
/// Visual style for an asset/file type in the browser: either a vector <see cref="IOrigamiIcon"/> or a
/// short text <see cref="Badge"/> (e.g. "C#"), plus an accent <see cref="Color"/> used for the tinted
/// thumbnail tile. Folders are <see cref="Bare"/> (no tile, just the icon).
/// </summary>
public readonly struct AssetTypeStyle
{
    public IOrigamiIcon? Icon { get; init; }
    public string? Badge { get; init; }
    public Color Color { get; init; }
    public bool Bare { get; init; }
}

/// <summary>
/// Maps file extensions to a <see cref="AssetTypeStyle"/> using Origami's vector icon set (moving the
/// asset browser off the Font Awesome glyph font). Extend via <see cref="Register"/>.
/// </summary>
public static class AssetTypeStyles
{
    private static Color C(int r, int g, int b) => Color.FromArgb(255, r, g, b);
    private static readonly Color s_amber = C(251, 191, 36), s_green = C(74, 222, 128), s_blue = C(96, 165, 250),
        s_purple = C(168, 85, 247), s_pink = C(217, 107, 216), s_cyan = C(52, 211, 238), s_orange = C(251, 146, 60),
        s_gray = C(148, 143, 171), s_red = C(251, 113, 133);

    /// <summary> Style for a folder in the asset browser. </summary>
    public static AssetTypeStyle Folder => new() { Icon = EditorIcons.Folder_I, Color = s_amber, Bare = true };
    /// <summary> Style for an empty folder in the asset browser. </summary>
    public static AssetTypeStyle EmptyFolder => new() { Icon = EditorIcons.FolderOpen_I, Color = s_amber, Bare = true };
    /// <summary> Style for the folder of an unlocked package from a source, whose edits stay on this computer. </summary>
    public static AssetTypeStyle UnlockedGitHubPackage => new() { Icon = EditorIcons.BoxOpen_I, Color = s_orange, Bare = true };
    /// <summary> Style for a sub-asset (a child of a main asset file). </summary>
    public static AssetTypeStyle SubAsset => new() { Icon = EditorIcons.Cube_I, Color = s_purple };

    private static readonly System.Collections.Generic.Dictionary<string, AssetTypeStyle> s_map =
        new(System.StringComparer.OrdinalIgnoreCase)
        {
            // Code / binaries - text badges read better than an icon.
            [".cs"] = new() { Badge = "C#", Color = s_green },
            [".dll"] = new() { Badge = "DLL", Color = s_orange },
            [".so"] = new() { Badge = "DLL", Color = s_orange },
            [".dylib"] = new() { Badge = "DLL", Color = s_orange },
            [".asmdef"] = new() { Badge = "ASM", Color = s_blue },
            // Shaders.
            [".shader"] = new() { Icon = EditorIcons.Bolt_I, Color = s_pink },
            [".glsl"] = new() { Icon = EditorIcons.Bolt_I, Color = s_pink },
            [".hlsl"] = new() { Icon = EditorIcons.Bolt_I, Color = s_pink },
            [".compute"] = new() { Icon = EditorIcons.Bolt_I, Color = s_pink },
            [".shadergraph"] = new() { Icon = EditorIcons.Bolt_I, Color = s_pink },
            // Textures / images.
            [".png"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".apng"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".jpg"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".jpeg"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".jpe"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".jfif"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".bmp"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".dib"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".gif"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".tga"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".icb"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".vda"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".vst"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".tif"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".tiff"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".webp"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".psd"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".psb"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".dds"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".exr"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".hdr"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pic"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".rgbe"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".ico"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".cur"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pnm"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pbm"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pgm"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".ppm"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pam"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".dng"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".cr2"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".cr3"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".nef"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".nrw"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".arw"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".orf"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".rw2"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".raf"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".pef"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".srw"] = new() { Icon = EditorIcons.Image_I, Color = s_blue },
            [".rendertexture"] = new() { Icon = EditorIcons.Image_I, Color = s_cyan },
            // Materials.
            [".mat"] = new() { Icon = EditorIcons.Palette_I, Color = s_pink },
            [".material"] = new() { Icon = EditorIcons.Palette_I, Color = s_pink },
            // Input.
            [".inputactions"] = new() { Icon = EditorIcons.Gamepad_I, Color = s_green },
            // Meshes / models.
            [".fbx"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".obj"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".gltf"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".glb"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".dae"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".blend"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            [".mesh"] = new() { Icon = EditorIcons.Cubes_I, Color = s_purple },
            // Scenes / prefabs.
            [".scene"] = new() { Icon = EditorIcons.Shapes_I, Color = s_amber },
            [".prefab"] = new() { Icon = EditorIcons.Cube_I, Color = s_blue },
            // Audio.
            [".mp3"] = new() { Icon = EditorIcons.Music_I, Color = s_cyan },
            [".wav"] = new() { Icon = EditorIcons.Music_I, Color = s_cyan },
            [".ogg"] = new() { Icon = EditorIcons.Music_I, Color = s_cyan },
            [".flac"] = new() { Icon = EditorIcons.Music_I, Color = s_cyan },
            // Fonts.
            [".ttf"] = new() { Icon = EditorIcons.Font_I, Color = s_amber },
            [".otf"] = new() { Icon = EditorIcons.Font_I, Color = s_amber },
            [".woff"] = new() { Icon = EditorIcons.Font_I, Color = s_amber },
            // Data / text.
            [".json"] = new() { Icon = EditorIcons.Code_I, Color = s_gray },
            [".txt"] = new() { Icon = EditorIcons.FileLines_I, Color = s_gray },
            [".md"] = new() { Icon = EditorIcons.FileLines_I, Color = s_gray },
            [".xml"] = new() { Icon = EditorIcons.Code_I, Color = s_gray },
            [".yaml"] = new() { Icon = EditorIcons.Code_I, Color = s_gray },
            [".yml"] = new() { Icon = EditorIcons.Code_I, Color = s_gray },
            [".csv"] = new() { Icon = EditorIcons.FileLines_I, Color = s_gray },
            // Video.
            [".mp4"] = new() { Icon = EditorIcons.Image_I, Color = s_red },
            [".mov"] = new() { Icon = EditorIcons.Image_I, Color = s_red },
            [".mkv"] = new() { Icon = EditorIcons.Image_I, Color = s_red },
            [".webm"] = new() { Icon = EditorIcons.Image_I, Color = s_red },
            // Archives / packages.
            [".zip"] = new() { Icon = EditorIcons.LayerGroup_I, Color = s_gray },
            [".prowlpackage"] = new() { Icon = EditorIcons.LayerGroup_I, Color = s_purple },
        };

    private static readonly AssetTypeStyle s_default = new() { Icon = EditorIcons.FileLines_I, Color = s_gray };

    /// <summary>Register (or override) the style for an extension (leading dot, e.g. ".prefab").</summary>
    public static void Register(string extension, AssetTypeStyle style)
    {
        if (!string.IsNullOrEmpty(extension)) s_map[extension] = style;
    }

    /// <summary>Style for an extension; falls back to keywords in <paramref name="typeLabel"/> (the asset's
    /// main type name) for engine assets whose extension isn't a well-known one (e.g. a <c>.asset</c> that is
    /// really TerrainData / a Texture / a Material).</summary>
    public static AssetTypeStyle For(string extension, string? typeLabel = null)
    {
        if (!string.IsNullOrEmpty(extension) && s_map.TryGetValue(extension, out AssetTypeStyle s))
            return s;

        if (!string.IsNullOrEmpty(typeLabel))
        {
            string t = typeLabel!;
            bool Has(string k) => t.Contains(k, System.StringComparison.OrdinalIgnoreCase);
            if (Has("Terrain"))                       return new() { Icon = EditorIcons.Mountain_I, Color = s_green };
            if (Has("Texture") || Has("Sprite"))      return new() { Icon = EditorIcons.Image_I, Color = s_blue };
            if (Has("Material"))                      return new() { Icon = EditorIcons.Palette_I, Color = s_pink };
            if (Has("Mesh") || Has("Model"))          return new() { Icon = EditorIcons.Cubes_I, Color = s_purple };
            if (Has("Shader"))                        return new() { Icon = EditorIcons.Bolt_I, Color = s_pink };
            if (Has("Scene"))                         return new() { Icon = EditorIcons.Shapes_I, Color = s_amber };
            if (Has("Prefab") || Has("GameObject"))   return new() { Icon = EditorIcons.Cube_I, Color = s_blue };
            // Animation before Audio: "AnimationClip" must not get swallowed by the generic "Clip" rule.
            if (Has("Animation") || Has("Anim"))      return new() { Icon = EditorIcons.Film_I, Color = s_cyan };
            if (Has("Audio") || Has("Sound") || Has("Clip")) return new() { Icon = EditorIcons.Music_I, Color = s_cyan };
            if (Has("Font"))                          return new() { Icon = EditorIcons.Font_I, Color = s_amber };
            if (Has("Script") || t.Equals("Component", System.StringComparison.OrdinalIgnoreCase)) return new() { Badge = "C#", Color = s_green };
        }
        return s_default;
    }
}
