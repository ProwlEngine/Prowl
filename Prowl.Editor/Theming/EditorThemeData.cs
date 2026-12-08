using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

using Prowl.OrigamiUI;

using Float4 = Prowl.Vector.Float4;

using VColor = Prowl.Vector.Color;

namespace Prowl.Editor.Theming;

/// <summary>Static editor-background style used when the animated background is off.</summary>
public enum EditorBackgroundStyle { Nebula, Gradient, Color, Image }

/// <summary>Atlas quality for UI text. Default keeps each element's own quality.</summary>
public enum TextQualitySetting { Default, Low, Normal, High, Ultra }

/// <summary>How long UI animations take. Off changes things at once.</summary>
public enum UiAnimationSpeed { Off, Fast, Normal, Slow }

/// <summary>How a background image is fitted to the window, like desktop wallpaper settings.</summary>
public enum BackgroundImageFit { Fill, Fit, Stretch, Tile, Center }

/// <summary>
/// A color ramp with a single primary color. Other stops are computed from RGB offsets.
/// Optionally, all stops can be individually overridden.
/// </summary>
public class ColorRamp
{
    /// <summary>Primary color (the ★ stop) as hex.</summary>
    public string Primary { get; set; } = "#FF00FF";

    /// <summary>When true, use Overrides[] instead of computed offsets.</summary>
    public bool OverrideAll { get; set; }

    /// <summary>Per-stop override colors as hex. Only used when OverrideAll=true.</summary>
    public string[]? Overrides { get; set; }

    /// <summary>Number of stops in this ramp.</summary>
    [JsonIgnore] public int StopCount { get; set; }

    /// <summary>Index of the primary stop (0-based).</summary>
    [JsonIgnore] public int PrimaryIndex { get; set; }

    /// <summary>Lightness shift, saturation ratio and hue shift from the primary for each stop. Set by Init().</summary>
    [JsonIgnore] public (float DL, float SRatio, float DH)[] Offsets { get; set; } = [];

    /// <summary>Get the resolved color for a stop index.</summary>
    public Color GetStop(int index)
    {
        if (OverrideAll && Overrides != null && index < Overrides.Length)
            return ParseHex(Overrides[index]);

        if (index == PrimaryIndex)
            return ParseHex(Primary);

        Color p = ParseHex(Primary);
        if (index >= Offsets.Length) return p;
        (float dl, float sRatio, float dh) = Offsets[index];
        Float4 hsl = VColor.RGBToHSL(p);
        float hue = (hsl.X + dh) % 360f;
        if (hue < 0f) hue += 360f;
        VColor rgb = VColor.HSLToRGB(new VColor(hue, Math.Clamp(hsl.Y * sRatio, 0f, 1f), Math.Clamp(hsl.Z + dl, 0f, 1f), 1f));
        return Color.FromArgb(255, (int)MathF.Round(rgb.R * 255f), (int)MathF.Round(rgb.G * 255f), (int)MathF.Round(rgb.B * 255f));
    }

    /// <summary>Initialize offsets from default colors. Call once at startup.</summary>
    public void Init(int stopCount, int primaryIndex, Color[] defaults)
    {
        StopCount = stopCount;
        PrimaryIndex = primaryIndex;
        Color pc = defaults[primaryIndex];
        Float4 ph = VColor.RGBToHSL(pc);
        Offsets = new (float, float, float)[stopCount];
        for (int i = 0; i < stopCount; i++)
        {
            Float4 h = VColor.RGBToHSL(defaults[i]);
            Offsets[i] = (h.Z - ph.Z, ph.Y > 0.01f ? Math.Min(h.Y / ph.Y, 8f) : 1f, h.X - ph.X);
        }

        // Initialize overrides array from defaults if not set
        if (Overrides == null || Overrides.Length != stopCount)
        {
            Overrides = new string[stopCount];
            for (int i = 0; i < stopCount; i++)
                Overrides[i] = ColorToHex(defaults[i]);
        }
    }

    /// <summary> Converts a Color to a hex string in RRGGBB format. </summary>
    public static string ColorToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary> Parses a hex color string (e.g. #FF00FF) to a Color. Returns Color.Magenta on parse failure. </summary>
    public static Color ParseHex(string hex)
    {
        try { return ColorTranslator.FromHtml(hex); }
        catch { return Color.Magenta; }
    }
}

/// <summary>
/// Serializable theme data. Ramps store a single primary color + optional per-stop overrides.
/// </summary>
public class EditorThemeData
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary> Display name of this theme. </summary>
    public string Name { get; set; } = "Indigo";

    // Color ramps (customization overlaid onto Origami's defaults). Primary = the bright ★ C500 stop.
    /// <summary> Neutral color ramp for backgrounds and surfaces. </summary>
    public ColorRamp Neutral { get; set; } = new() { Primary = "#181830" };
    /// <summary> Purple accent color ramp. </summary>
    public ColorRamp Purple { get; set; } = new() { Primary = "#6366F1" };
    /// <summary> Blue accent color ramp. </summary>
    public ColorRamp Blue { get; set; } = new() { Primary = "#8B5CF6" };
    /// <summary> Red accent color ramp. </summary>
    public ColorRamp Red { get; set; } = new() { Primary = "#FB7185" };
    /// <summary> Green accent color ramp. </summary>
    public ColorRamp Green { get; set; } = new() { Primary = "#4ADE80" };
    /// <summary> Amber accent color ramp. </summary>
    public ColorRamp Amber { get; set; } = new() { Primary = "#FBBF24" };
    /// <summary> Ink color ramp for text and high-contrast elements. </summary>
    public ColorRamp Ink { get; set; } = new() { Primary = "#EAEAF7" };

    // Font
    /// <summary> Name of the default UI font. </summary>
    public string DefaultFontName { get; set; } = "Geist";

    /// <summary> Name of the default bold UI font. </summary>
    public string DefaultBoldFontName { get; set; } = "Geist";

    /// <summary> Name of the monospace font, used for code, paths and the console. </summary>
    public string MonoFontName { get; set; } = "JetBrains Mono";

    /// <summary> Extra space between letters in pixels, added to all UI text. </summary>
    public float LetterSpacing { get; set; }

    /// <summary> Line height multiplier for all UI text. </summary>
    public float LineHeightScale { get; set; } = 1f;

    /// <summary> Atlas quality for UI text. </summary>
    public TextQualitySetting TextQuality { get; set; } = TextQualitySetting.Default;

    /// <summary> Whether UI text uses the font's ligatures. </summary>
    public bool Ligatures { get; set; } = true;

    /// <summary> How many points smaller secondary text is than the base font size. </summary>
    public float SmallFontDelta { get; set; } = 2f;

    /// <summary> Scale of icons inside their boxes. </summary>
    public float IconScale { get; set; } = 1f;

    /// <summary> User interface scale factor. </summary>
    public float UserScale { get; set; } = 1f;

    // Sizing
    /// <summary> Height of the menu bar in pixels. </summary>
    public float MenuBarHeight { get; set; } = 40f;
    /// <summary> Height of the status bar in pixels. </summary>
    public float StatusBarHeight { get; set; } = 26f;
    /// <summary> Height of a single row in pixels. </summary>
    public float RowHeight { get; set; } = 24f;
    /// <summary> Default font size in points. </summary>
    public float FontSize { get; set; } = 17f;
    /// <summary> Share of a property row's width given to its label, as a percentage from 0 to 100. </summary>
    public float LabelWidthPercent { get; set; } = 40f;
    /// <summary> Spacing between UI elements in pixels. </summary>
    public float Spacing { get; set; } = 2f;
    /// <summary> Padding inside UI elements in pixels. </summary>
    public float Padding { get; set; } = 6f;
    // Single knob driving both the dock gutter padding and the splitter thickness.
    /// <summary> Dock gutter padding and splitter thickness in pixels. </summary>
    public float DockSpacing { get; set; } = 6f;
    /// <summary> Height of the tab bar in pixels. </summary>
    public float TabBarHeight { get; set; } = 32f;
    /// <summary> Padding inside tabs in pixels. </summary>
    public float TabPadding { get; set; } = 12f;
    /// <summary> Corner roundness radius in pixels. </summary>
    public float Roundness { get; set; } = 6f;

    // Effects
    /// <summary> Whether glass surfaces use a blur effect. </summary>
    public bool GlassBlur { get; set; } = true;
    /// <summary> Opacity of dock window fills, from 0 to 1. </summary>
    public float WindowOpacity { get; set; } = 0.8f;
    /// <summary> Strength of the glass blur effect. </summary>
    public float BlurAmount { get; set; } = 22f;
    /// <summary> Whether drop shadows are rendered. </summary>
    public bool DropShadows { get; set; } = true;
    /// <summary> Whether accent elements have a glow effect. </summary>
    public bool AccentGlow { get; set; } = true;
    /// <summary> How long UI animations take. </summary>
    public UiAnimationSpeed UiAnimations { get; set; } = UiAnimationSpeed.Normal;

    /// <summary> Multiplier for animation lengths matching <see cref="UiAnimations"/>. </summary>
    [JsonIgnore]
    public float AnimationScale => UiAnimations switch
    {
        UiAnimationSpeed.Off => 0f,
        UiAnimationSpeed.Fast => 0.5f,
        UiAnimationSpeed.Slow => 1.6f,
        _ => 1f,
    };

    /// <summary> Whether anti-aliasing is enabled. </summary>
    public bool AntiAliasing { get; set; } = true;

    // Background: animated nebula, or a static style (frozen nebula / gradient / solid colour).
    /// <summary> Whether the animated nebula background is enabled. </summary>
    public bool AnimatedBackground { get; set; } = true;
    /// <summary> Speed of the animated background. </summary>
    public float BackgroundSpeed { get; set; } = 1f;
    /// <summary> Static background style used when the animated background is off. </summary>
    public EditorBackgroundStyle BackgroundStyle { get; set; } = EditorBackgroundStyle.Nebula;
    /// <summary> First background gradient color as hex. </summary>
    public string BackgroundColorA { get; set; } = "#1B1130";
    /// <summary> Second background gradient color as hex. </summary>
    public string BackgroundColorB { get; set; } = "#08060C";

    // Nebula layer toggles + the raw void colour behind everything.
    /// <summary> Whether nebula gradient layers are shown. </summary>
    public bool BgShowGradients { get; set; } = true;
    /// <summary> Solid color behind all background layers as hex. </summary>
    public string BackgroundVoidColor { get; set; } = "#060409";

    // Image background: a file on this machine, read directly and never imported into a project.
    /// <summary> Absolute path of the background image. </summary>
    public string BackgroundImagePath { get; set; } = "";
    /// <summary> How the background image is fitted to the window. </summary>
    public BackgroundImageFit BackgroundImageFit { get; set; } = BackgroundImageFit.Fill;
    /// <summary> How much the background image is darkened, from 0 to 1. </summary>
    public float BackgroundImageDim { get; set; } = 0.3f;
    /// <summary> Blur radius over the background image in pixels, 0 for none. </summary>
    public float BackgroundImageBlur { get; set; }

    // Interface colours that replace the ones derived from the ramps. Empty keeps the derived colour.
    /// <summary> Hover highlight color as hex, empty to follow the accent. </summary>
    public string HoverColor { get; set; } = "";
    /// <summary> Selection color as hex, empty to follow the accent. </summary>
    public string SelectionColor { get; set; } = "";
    /// <summary> Focus ring color as hex, empty to follow the accent. </summary>
    public string FocusColor { get; set; } = "";
    /// <summary> Scrollbar color as hex, empty to follow the text color. </summary>
    public string ScrollbarColor { get; set; } = "";
    /// <summary> Panel splitter color as hex, empty to follow the borders. </summary>
    public string SplitterColor { get; set; } = "";
    /// <summary> Tooltip background color as hex, empty to follow the popovers. </summary>
    public string TooltipColor { get; set; } = "";

    // Tabs and scrollbars
    /// <summary> Scrollbar thickness in pixels. </summary>
    public float ScrollbarSize { get; set; } = 6f;
    /// <summary> Whether scrollbars only show while the pointer is over their view. </summary>
    public bool AutoHideScrollbars { get; set; } = true;
    /// <summary> How docked panel tabs are drawn. </summary>
    public TabStyle TabStyle { get; set; } = TabStyle.Underline;
    /// <summary> Which docked panel tabs show a close button. </summary>
    public TabCloseButtons TabCloseButtons { get; set; } = TabCloseButtons.ActiveTab;
    /// <summary> Whether only the last clicked panel keeps the accent on its tab. </summary>
    public bool HighlightFocusedPanel { get; set; } = true;

    // Default ramp stops (RGB) = Origami's ramps. Customization is applied on top of Origami's
    // live theme, preserving each stop's alpha, so translucent glass surfaces stay glass.
    private static readonly Color[] s_defaultNeutral = [H("#06060E"), H("#96A0FF"), H("#161628"), H("#0E0E1C"), H("#181830"), H("#22223E"), H("#30304E")];
    private static readonly Color[] s_defaultPurple  = [H("#14153A"), H("#1E1F4D"), H("#2E3072"), H("#464B9E"), H("#6366F1"), H("#818CF8"), H("#A5B4FC")];
    private static readonly Color[] s_defaultBlue    = [H("#1A0F33"), H("#241547"), H("#372066"), H("#4E2E8C"), H("#8B5CF6"), H("#A78BFA"), H("#C4B5FD")];
    private static readonly Color[] s_defaultRed     = [H("#1F0E10"), H("#3A181E"), H("#5A242C"), H("#8C3442"), H("#FB7185"), H("#FC8C9C"), H("#FAAFBA")];
    private static readonly Color[] s_defaultGreen   = [H("#0F1F15"), H("#162C20"), H("#1F4530"), H("#2D6446"), H("#4ADE80"), H("#78E6A0"), H("#AAF0C3")];
    private static readonly Color[] s_defaultAmber   = [H("#1F1808"), H("#3A2A10"), H("#5C4017"), H("#825C28"), H("#FBBF24"), H("#FCD060"), H("#FAE0A0")];
    private static readonly Color[] s_defaultInk     = [H("#494960"), H("#6A6A86"), H("#9090AB"), H("#BBBBD4"), H("#EAEAF7"), H("#FFFFFF"), H("#FFFFFF")];

    private static Color H(string hex) => ColorTranslator.FromHtml(hex);

    /// <summary>Initialize ramp offsets from the Origami defaults. Must be called after deserialization.</summary>
    public void InitRamps()
    {
        Neutral.Init(7, 4, s_defaultNeutral);   // ★ = C500 (index 4)
        Purple.Init(7, 4, s_defaultPurple);
        Blue.Init(7, 4, s_defaultBlue);
        Red.Init(7, 4, s_defaultRed);
        Green.Init(7, 4, s_defaultGreen);
        Amber.Init(7, 4, s_defaultAmber);
        Ink.Init(7, 4, s_defaultInk);
    }

    /// <summary>Overlay this customization onto Origami's live theme: overwrite each ramp's RGB from the
    /// edited stops while keeping Origami's per-stop alpha (so translucent surfaces stay glass).</summary>
    public void ApplyTo(OrigamiTheme t)
    {
        ApplyRamp(t.Neutral, Neutral);
        ApplyRamp(t.Primary, Purple);
        ApplyRamp(t.Blue, Blue);
        ApplyRamp(t.Red, Red);
        ApplyRamp(t.Green, Green);
        ApplyRamp(t.Amber, Amber);
        ApplyRamp(t.Ink, Ink);

        // Surface tokens follow the neutral ramp so menus, dropdowns, popovers and toasts pick up a retint.
        t.Glass = KeepAlpha(t.Glass, Neutral.GetStop(0));
        t.BorderSoft = KeepAlpha(t.BorderSoft, Neutral.GetStop(1));
        t.BorderStrong = KeepAlpha(t.BorderStrong, Neutral.GetStop(1));
        t.Popover = KeepAlpha(t.Popover, Neutral.GetStop(2));

        // Overrides keep the derived colour's alpha, so translucent overlays stay translucent.
        t.HoverOverride = Override(HoverColor, t.Hover);
        t.SelectedOverride = Override(SelectionColor, t.Selected);
        t.FocusOverride = Override(FocusColor, t.FocusBorder);
        t.ScrollbarOverride = Override(ScrollbarColor, t.Scrollbar);
        t.SplitterOverride = Override(SplitterColor, t.Splitter);
        t.TooltipOverride = Override(TooltipColor, t.TooltipBackground);
    }

    /// <summary>Copies the tab and scrollbar settings onto Origami's metrics.</summary>
    public void ApplyTo(OrigamiMetrics m)
    {
        m.ScrollbarSize = ScrollbarSize;
        m.AutoHideScrollbars = AutoHideScrollbars;
        m.TabStyle = TabStyle;
        m.TabCloseButtons = TabCloseButtons;
        m.HighlightFocusedPanel = HighlightFocusedPanel;
    }

    private static Color? Override(string hex, Color derived)
        => string.IsNullOrEmpty(hex) ? null : KeepAlpha(derived, ColorRamp.ParseHex(hex));

    private static void ApplyRamp(OrigamiRamp dst, ColorRamp src)
    {
        dst.C100 = KeepAlpha(dst.C100, src.GetStop(0));
        dst.C200 = KeepAlpha(dst.C200, src.GetStop(1));
        dst.C300 = KeepAlpha(dst.C300, src.GetStop(2));
        dst.C400 = KeepAlpha(dst.C400, src.GetStop(3));
        dst.C500 = KeepAlpha(dst.C500, src.GetStop(4));
        dst.C600 = KeepAlpha(dst.C600, src.GetStop(5));
        dst.C700 = KeepAlpha(dst.C700, src.GetStop(6));
    }

    private static Color KeepAlpha(Color dst, Color rgb) => Color.FromArgb(dst.A, rgb.R, rgb.G, rgb.B);

    /// <summary> Creates a deep clone of this theme data. </summary>
    public EditorThemeData Clone()
    {
        string json = JsonSerializer.Serialize(this);
        EditorThemeData clone = JsonSerializer.Deserialize<EditorThemeData>(json)!;
        clone.InitRamps();
        return clone;
    }

    /// <summary> Serializes this theme to a JSON file at the given path. </summary>
    public void ExportToFile(string path)
    {
        string json = JsonSerializer.Serialize(this, s_indented);
        File.WriteAllText(path, json);
    }

    /// <summary> Deserializes a theme from a JSON file. Returns null if the file cannot be read or parsed. </summary>
    public static EditorThemeData? ImportFromFile(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            EditorThemeData? data = JsonSerializer.Deserialize<EditorThemeData>(json);
            data?.InitRamps();
            return data;
        }
        catch { return null; }
    }

    /// <summary> Creates the default theme, <see cref="ThemePresets.Default"/> with initialized ramps. </summary>
    public static EditorThemeData CreateDefault()
    {
        var d = new EditorThemeData();
        d.InitRamps();
        ThemePresets.Default.ApplyTo(d);
        return d;
    }
}
