using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.PropertyEditors;
using Prowl.Editor.Importers;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Editor.Inspector;

[CustomAssetEditor(typeof(Texture2D))]
public class TextureAssetEditor : ImportSettingsEditor
{
    /// <summary>The extension slot under a sprite texture's settings. It has no target.</summary>
    public const string SpriteSlot = "sprite";

    /// <summary>
    /// Folds the live sprite configuration into the import-settings compound. Sprite edits are authored
    /// on a separate object (shared with the Sprite Editor window), so they have to reach the compound
    /// for the inspector's diff to see them - that compound is the single thing compared against disk.
    /// </summary>
    private static void FoldSpriteSettings(Guid texture, EchoObject settings)
    {
        Importers.SpriteEditTarget target = Importers.SpriteEditRegistry.Get(texture);
        if (target.LoadFailed) return; // never write defaults over slicing we failed to read

        Importers.TextureSpriteMeta.WriteInto(settings, target.Settings);
        target.Dirty = false;
    }

    protected override void OnBeforeApply(AssetEntry entry, EchoObject settings) => FoldSpriteSettings(entry.Guid, settings);

    protected override void OnAfterRevert(AssetEntry entry, EchoObject settings)
    {
        // The restored compound is now the truth; the live sprite object has to be rebuilt from it or
        // the Sprite Editor would still be holding the edits that were just discarded.
        Importers.SpriteEditRegistry.SetSettings(entry.Guid, Importers.TextureSpriteMeta.ReadFrom(settings));
    }

    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;
        Texture2D? tex = asset as Texture2D;

        if (tex.IsValid())
        {
            // Preview card: checkerboard behind the image so alpha reads clearly.
            paper.Box($"{id}_preview")
                .Height(200).Margin(m.PaddingLarge, m.PaddingLarge, m.PaddingLarge, m.Spacing)
                .Rounded(m.ContainerRounding).Clip()
                .BackgroundColor(EditorTheme.Neutral300)
                .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                {
                    // Checkerboard so texture alpha reads clearly.
                    const float Cell = 10f;
                    Color ca = Prowl.Vector.Color32.FromArgb(255, 44, 40, 54);
                    Color cb = Prowl.Vector.Color32.FromArgb(255, 34, 30, 44);
                    int cols = (int)MathF.Ceiling((float)r.Size.X / Cell);
                    int crows = (int)MathF.Ceiling((float)r.Size.Y / Cell);
                    for (int cy = 0; cy < crows; cy++)
                        for (int cx = 0; cx < cols; cx++)
                        {
                            float px = (float)r.Min.X + cx * Cell, py = (float)r.Min.Y + cy * Cell;
                            float cw = MathF.Min(Cell, (float)r.Max.X - px), ch = MathF.Min(Cell, (float)r.Max.Y - py);
                            canvas.RectFilled(px, py, cw, ch, ((cx + cy) & 1) == 0 ? ca : cb);
                        }

                    if (tex.IsNotValid()) return;

                    float maxW = (float)r.Size.X - 16, maxH = (float)r.Size.Y - 16;
                    float aspect = tex.Width / MathF.Max(1f, tex.Height);
                    float drawW = maxW, drawH = drawW / aspect;
                    if (drawH > maxH) { drawH = maxH; drawW = drawH * aspect; }
                    float drawX = (float)r.Min.X + ((float)r.Size.X - drawW) / 2f;
                    float drawY = (float)r.Min.Y + ((float)r.Size.Y - drawH) / 2f;

                    // Flip V (textures are stored Y-up), same idiom the scene view uses for its RT.
                    canvas.SetBrushTexture(tex);
                    canvas.SetBrushTextureTransform(
                        Transform2D.CreateTranslation(drawX, drawY + drawH) *
                        Transform2D.CreateScale(drawW, -drawH));
                    canvas.RectFilled(drawX, drawY, drawW, drawH, Prowl.Vector.Color32.FromArgb(255, 255, 255, 255));
                    canvas.ClearBrushTexture();
                }));

            // Quick-facts chip strip.
            using (paper.Row($"{id}_stats").Height(UnitValue.Auto)
                .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge).Gap(m.SpacingMedium).Enter())
            {
                EditorGUI.StatChip(paper, $"{id}_st_size", $"{tex.Width} x {tex.Height}", font);
                EditorGUI.StatChip(paper, $"{id}_st_fmt", tex.Srgb ? $"{tex.Format} sRGB" : tex.Format.ToString(), font);
                EditorGUI.StatChip(paper, $"{id}_st_mip", tex.MipCount > 1 ? $"{tex.MipCount} Mips" : "No Mipmaps", font);

                // Bytes the imported texture takes in its stored (possibly compressed) format, every mip level included and partial edge blocks counted whole.
                static long ImportedSize(Texture2D tex)
                {
                    long bytes = 0;
                    for (int mip = 0; mip < tex.MipCount; mip++)
                        bytes += GraphicsFormats.DataSize(tex.Format, Math.Max(1u, tex.Width >> mip), Math.Max(1u, tex.Height >> mip));
                    return bytes;
                }

                long bytes = ImportedSize(tex);
                string fileSize = EditorUtils.FormatFileSize(bytes);
                EditorGUI.StatChip(paper, $"{id}_st_bytes", fileSize, font);
                paper.Box($"{id}_st_pad").Height(1).IsNotInteractable();
            }
        }

        // No meta means nothing can be applied, so don't offer settings that can't be saved.
        if (MetaPathOf(entry) is not string metaPath || !File.Exists(metaPath)) return;

        // A sprite edit folds into the pending settings before this draw captures them, so the fold never records.
        SpriteEditTarget spriteTarget = Importers.SpriteEditRegistry.Get(entry.Guid);
        if (spriteTarget.Dirty && Pending(entry.Guid) is EchoObject unfolded) FoldSpriteSettings(entry.Guid, unfolded);

        // Read once and kept live per asset by the base; edits stay put while you look at something else.
        EchoObject settings = Settings(entry);

        EditorGUI.SectionHeader(paper, $"{id}_settings_hdr", "Import Settings", first: tex.IsNotValid());

        string texturePath = metaPath[..^".meta".Length];

        TextureImportSettings current = TextureImportSettings.Read(settings, texturePath);
        TextureImportType type = current.Type;

        EditorGUI.EnumRow(paper, $"{id}_type", "Texture Type", type, v => ApplyType(entry, settings, spriteTarget, v));

        switch (type)
        {
            case TextureImportType.NormalMap:
                Toggle(paper, $"{id}_fromgray", "Create From Grayscale", settings, TextureImportSettings.Keys.CreateFromGrayscale, current.CreateFromGrayscale);
                if (current.CreateFromGrayscale)
                {
                    EditorGUI.SliderRow(paper, $"{id}_bump", "Bumpiness", current.Bumpiness, 0f, 1f,
                        v => { settings[TextureImportSettings.Keys.Bumpiness] = new EchoObject(v); });
                    EnumRow(paper, $"{id}_bumpfilter", "Filtering", settings, TextureImportSettings.Keys.BumpFiltering, current.BumpFiltering);
                }
                Toggle(paper, $"{id}_flipg", "Flip Green Channel", settings, TextureImportSettings.Keys.FlipGreen, current.FlipGreen);
                break;

            case TextureImportType.SingleChannel:
                EnumRow(paper, $"{id}_channel", "Channel", settings, TextureImportSettings.Keys.Channel, current.Channel);
                break;

            case TextureImportType.LookupTable:
                break;

            case TextureImportType.Lightmap:
                EditorGUI.Note(paper, $"{id}_lightmap",
                    "Baked lighting written by the lightmapper. It stays at full size and uncompressed, since its RGBM encoding magnifies any error, and it is replaced on the next bake.");
                break;

            case TextureImportType.Heightmap:
                EditorGUI.Note(paper, $"{id}_heightmap",
                    "Linear single-channel height data read from red. Stays at full resolution and uncompressed (R16 for 16-bit sources, R32Float for HDR, R8 for 8-bit).");
                break;

            default:
                if (type == TextureImportType.Sprite)
                    SpriteRows(paper, id, entry, spriteTarget);

                Toggle(paper, $"{id}_srgb", "sRGB (Colour Texture)", settings, TextureImportSettings.Keys.Srgb, current.Srgb);
                EnumRow(paper, $"{id}_alphasrc", "Alpha Source", settings, TextureImportSettings.Keys.AlphaSource, current.AlphaSource);
                if (current.AlphaSource != TextureAlphaSource.None)
                    Toggle(paper, $"{id}_alphatr", "Alpha Is Transparency", settings, TextureImportSettings.Keys.AlphaIsTransparency, current.AlphaIsTransparency);
                break;
        }

        Origami.Header(paper, $"{id}_adv_hdr", "Advanced").Show();
        Toggle(paper, $"{id}_mips", "Generate Mipmaps", settings, TextureImportSettings.Keys.Mipmaps, current.Mipmaps);
        if (current.Mipmaps && type is TextureImportType.Default or TextureImportType.Sprite or TextureImportType.Cookie)
        {
            Toggle(paper, $"{id}_coverage", "Mipmaps Preserve Coverage", settings, TextureImportSettings.Keys.PreserveCoverage, current.PreserveCoverage);
            if (current.PreserveCoverage)
                EditorGUI.SliderRow(paper, $"{id}_cutoff", "Alpha Cutoff Value", current.AlphaCutoff, 0f, 1f,
                    v => { settings[TextureImportSettings.Keys.AlphaCutoff] = new EchoObject(v); });
        }

        EnumRow(paper, $"{id}_wrapu", "Wrap U", settings, TextureImportSettings.Keys.WrapU, current.WrapU);
        EnumRow(paper, $"{id}_wrapv", "Wrap V", settings, TextureImportSettings.Keys.WrapV, current.WrapV);
        if (current.WrapU == WrapMode.Border || current.WrapV == WrapMode.Border)
            EnumRow(paper, $"{id}_border", "Border Colour", settings, TextureImportSettings.Keys.BorderColor, current.BorderColor);

        EnumRow(paper, $"{id}_filter", "Filter Mode", settings, TextureImportSettings.Keys.Filter, current.Filter);
        if (current.Filter != FilterMode.Point)
            EditorGUI.Row(paper, $"{id}_aniso", "Aniso Level", () =>
                Origami.IntSlider(paper, $"{id}_aniso_v", current.Anisotropy,
                    v => { settings[TextureImportSettings.Keys.Anisotropy] = new EchoObject(v); }, 0, 16).Show());

        if (type != TextureImportType.Heightmap)
        {
            Origami.Header(paper, $"{id}_platform_hdr", "Default Platform").Show();
            EditorGUI.Row(paper, $"{id}_maxsize", "Max Size", () =>
                EditorGUI.NumericDropdown(paper, $"{id}_maxsize_v", current.MaxSize,
                    v => { settings[TextureImportSettings.Keys.MaxSize] = new EchoObject(v); }, TextureImportSettings.MaxSizes,
                    static v => v.ToString(CultureInfo.CurrentCulture)).Show());
            EnumRow(paper, $"{id}_compression", "Compression", settings, TextureImportSettings.Keys.Compression, current.Compression);
            if (current.Compression != TextureCompression.None)
                EnumRow(paper, $"{id}_format", "Format", settings, TextureImportSettings.Keys.Format, current.Format);
        }

        if (type == TextureImportType.Sprite && current.Compression != TextureCompression.None
            && spriteTarget.Settings.Mode == SpriteMode.Multiple && MisalignedSlices(spriteTarget.Settings, current, SourceInfo(texturePath)) is int misaligned and > 0)
            EditorGUI.Note(paper, $"{id}_bleed",
                $"{EditorIcons.TriangleExclamation}  {misaligned} sprite(s) do not line up with the compression blocks, so colour can bleed between neighbouring sprites. Use Compression None, or slice on the block grid.");

        // The settings on screen are defaults, not what the meta actually holds, so saving would replace
        // the real slicing with them. Say so and keep the save locked out until the meta is fixed.
        if (spriteTarget.LoadFailed)
            Origami.Label(paper, $"{id}_sperr",
                $"{EditorIcons.TriangleExclamation}  This texture's sprite settings could not be read. Saving is disabled so the existing data isn't overwritten - see the console.")
                .Show();

        DrawApplyRevertBar(paper, id, entry, asset);
    }

    /// <summary>Sprite mode, pixels per unit, mesh type and the Sprite Editor, which all edit the shared sprite settings.</summary>
    private static void SpriteRows(Paper paper, string id, AssetEntry entry, SpriteEditTarget sprite)
    {
        SpriteImportSettings s = sprite.Settings;
        Guid guid = entry.Guid;
        SpriteMode mode = s.Mode == SpriteMode.Multiple ? SpriteMode.Multiple : SpriteMode.Single;

        EditorGUI.Row(paper, $"{id}_spmode", "Sprite Mode", () =>
            Origami.Dropdown(paper, $"{id}_spmode_v", mode, v => EditSprite(guid, sprite, "Sprite Mode", st => st.Mode = v), s_spriteModes).Show());

        EditorGUI.Row(paper, $"{id}_ppu", "Pixels Per Unit", () =>
            Origami.NumericField<float>(paper, $"{id}_ppu_v", s.PixelsPerUnit,
                v => EditSprite(guid, sprite, "Pixels Per Unit", st => st.PixelsPerUnit = MathF.Max(0.01f, v))).Show());

        EditorGUI.Row(paper, $"{id}_mesh", "Mesh Type", () =>
            Origami.Dropdown(paper, $"{id}_mesh_v", s.GenerateTightMesh ? 1 : 0,
                v => EditSprite(guid, sprite, "Mesh Type", st => st.GenerateTightMesh = v == 1), s_meshTypes).Show());

        if (s.GenerateTightMesh)
            EditorGUI.Row(paper, $"{id}_extrude", "Extrude Edges", () =>
                Origami.Slider(paper, $"{id}_extrude_v", s.TightMeshExtrude,
                    v => EditSprite(guid, sprite, "Extrude Edges", st => st.TightMeshExtrude = MathF.Round(v)), 0f, 32f)
                    .Format("F0").Step(1f).Show());

        EditorSlots.Draw(typeof(TextureAssetEditor), SpriteSlot, paper, id, new AssetSlotContext(entry.Guid, null));

        SecondaryTextureRows(paper, id, guid, sprite);
    }

    /// <summary>Extra textures every sprite of the sheet binds by shader property name, such as a normal map.</summary>
    private static void SecondaryTextureRows(Paper paper, string id, Guid guid, SpriteEditTarget sprite)
    {
        Origami.Header(paper, $"{id}_sec_hdr", "Secondary Textures").Show();

        int i = 0;
        foreach ((string name, Texture2D texture) in sprite.Settings.SecondaryTextures.ToArray())
        {
            int row = i++;
            using (paper.Row($"{id}_sec_{row}").Height(24).Gap(4).PaddingLeft(8).PaddingRight(4).Enter())
            {
                using (paper.Box($"{id}_sec_name_{row}").Width(140).Height(22).Enter())
                    Origami.TextField(paper, $"{id}_sec_name_tf_{row}", name, v =>
                        {
                            string trimmed = v.Trim();
                            if (trimmed.Length == 0 || sprite.Settings.SecondaryTextures.ContainsKey(trimmed)) return;
                            EditSprite(guid, sprite, "Rename Secondary Texture", st =>
                            {
                                st.SecondaryTextures.Remove(name);
                                st.SecondaryTextures[trimmed] = texture;
                            });
                        }).CommitOnEnter().Show();

                using (paper.Box($"{id}_sec_tex_{row}").Width(UnitValue.Stretch()).Height(22).Enter())
                {
                    EngineObjectPropertyEditor.SetFieldType(typeof(Texture2D));
                    new EngineObjectPropertyEditor().OnGUI(paper, $"{id}_sec_tex_f_{row}", "", texture,
                        picked => EditSprite(guid, sprite, "Set Secondary Texture", st => st.SecondaryTextures[name] = (picked as Texture2D)!), 0);
                }

                Origami.IconButton(paper, $"{id}_sec_del_{row}", EditorIcons.Xmark_I,
                        () => EditSprite(guid, sprite, "Remove Secondary Texture", st => st.SecondaryTextures.Remove(name)))
                    .Small().Width(20).Height(22).Ghost().Show();
            }
        }

        Origami.Button(paper, $"{id}_sec_add", $"{EditorIcons.Plus}  Add Secondary Texture", () =>
        {
            string name = "_NormalMap";
            for (int n = 1; sprite.Settings.SecondaryTextures.ContainsKey(name); n++)
                name = $"_Texture{n}";
            EditSprite(guid, sprite, "Add Secondary Texture", st => st.SecondaryTextures[name] = null!);
        }).Show();
    }

    private static (string Path, DateTime Written, Aperture.ImageInfo? Info) s_source;

    /// <summary>What a source image says about itself, or null when it cannot be read. Kept until another file is asked for or it changes, as the inspector asks every frame.</summary>
    private static Aperture.ImageInfo? SourceInfo(string path)
    {
        DateTime written = File.GetLastWriteTimeUtc(path);
        if (s_source.Path != path || s_source.Written != written)
        {
            Aperture.ImageInfo? info = null;
            try { info = Aperture.Image.Identify(path); }
            catch (Exception ex) { Runtime.Debug.LogWarning($"[Sprite] Could not read the source image '{path}': {ex.Message}"); }
            s_source = (path, written, info);
        }
        return s_source.Info;
    }

    /// <summary>Slices whose edges fall inside a compression block of the format the sheet will be stored in.</summary>
    internal static int MisalignedSlices(SpriteImportSettings sprite, TextureImportSettings settings, Aperture.ImageInfo? source)
    {
        TextureFormat format = TextureImporter.FormatFor(settings.Format, settings.Compression, settings.Type, source,
            source != null && TextureImporter.IsOpaqueColour(settings, source));
        if (!GraphicsFormats.IsCompressed(format)) return 0;

        (uint blockWidth, uint blockHeight) = Graphite.FormatSizeHelpers.GetBlockDimensions(GraphicsFormats.ToPixelFormat(format));
        int count = 0;
        foreach (SpriteSliceData slice in sprite.Slices)
        {
            SpriteRect r = slice.Rect;
            if (r.X % blockWidth != 0 || r.Y % blockHeight != 0 || r.Width % blockWidth != 0 || r.Height % blockHeight != 0)
                count++;
        }
        return count;
    }

    private static readonly SpriteMode[] s_spriteModes = [SpriteMode.Single, SpriteMode.Multiple];
    private static readonly string[] s_meshTypes = ["Full Rect", "Tight"];

    // Settings that follow the type are cleared, so the new type's defaults apply until set by hand.
    private static void ApplyType(AssetEntry entry, EchoObject settings, SpriteEditTarget sprite, TextureImportType type)
    {
        Undo.RegisterImporterUndo(entry.Guid, "Change Import Settings");
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)type);
        foreach (string key in s_typeDefaults)
            settings.Remove(key);

        SpriteMode mode = type != TextureImportType.Sprite ? SpriteMode.None
            : sprite.Settings.Mode == SpriteMode.None ? SpriteMode.Single : sprite.Settings.Mode;
        if (sprite.Settings.Mode != mode)
            EditSprite(entry.Guid, sprite, "Texture Type", st => st.Mode = mode);
    }

    /// <summary>Edits the shared sprite settings, folds them into the pending import settings and records both.</summary>
    internal static void EditSprite(Guid texture, SpriteEditTarget sprite, string name, Action<SpriteImportSettings> edit)
    {
        Undo.RegisterImporterUndo(texture, "Change Import Settings");
        EchoObject before = SpriteSnapshot(sprite.Settings);
        edit(sprite.Settings);
        EchoObject after = SpriteSnapshot(sprite.Settings);
        if (after.Equals(before)) return;

        sprite.Dirty = true;
        if (Pending(texture) is EchoObject settings) FoldSpriteSettings(texture, settings);
        Undo.RegisterOperation(new SpriteSettingsUndo(texture, before, after, name));
    }

    private static EchoObject SpriteSnapshot(SpriteImportSettings settings)
    {
        EchoObject snapshot = EchoObject.NewCompound();
        TextureSpriteMeta.WriteInto(snapshot, settings);
        return snapshot;
    }

    // Restores the shared sprite settings and leaves them dirty, so the inspector folds them into the import settings again.
    private sealed class SpriteSettingsUndo(Guid texture, EchoObject before, EchoObject after, string name) : IUndoOperation
    {
        public string Name => name;
        public IReadOnlyList<UndoOwner> Owners => [UndoOwner.OfAssetFile(texture)];
        public void Undo() => Restore(before);
        public void Redo() => Restore(after);

        private void Restore(EchoObject snapshot)
        {
            SpriteEditTarget target = SpriteEditRegistry.Get(texture);
            target.Settings = TextureSpriteMeta.ReadFrom(snapshot);
            target.Dirty = true;
        }
    }

    private static readonly string[] s_typeDefaults =
    [
        TextureImportSettings.Keys.Srgb, TextureImportSettings.Keys.Mipmaps, TextureImportSettings.Keys.Filter,
        TextureImportSettings.Keys.WrapU, TextureImportSettings.Keys.WrapV, TextureImportSettings.Keys.AlphaIsTransparency,
        TextureImportSettings.Keys.MaxSize, TextureImportSettings.Keys.Compression, TextureImportSettings.Keys.Format,
    ];

    private static void Toggle(Paper paper, string id, string label, EchoObject settings, string key, bool value)
        => EditorGUI.SettingsToggle(paper, id, label, value, v => { settings[key] = new EchoObject(v); });

    // An enum row that stores the pick under the given key as its integer value.
    private static void EnumRow<T>(Paper paper, string id, string label, EchoObject settings, string key, T value) where T : struct, Enum
        => EditorGUI.EnumRow(paper, id, label, value, v => { settings[key] = new EchoObject(Convert.ToInt32(v, CultureInfo.InvariantCulture)); });

}
