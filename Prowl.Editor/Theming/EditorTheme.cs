using System;
using System.Drawing;

using Prowl.OrigamiUI;
using Prowl.Scribe;

namespace Prowl.Editor.Theming;

/// <summary>
/// The editor's visual tokens. The editor uses Origami's default theme as the single
/// source of truth: the colour/semantic tokens below are seeded from <see cref="OrigamiTheme.CreateDefaults"/>
/// and the theme the editor pushes onto Origami each frame is that same default theme (with the editor's
/// fonts + metrics). Custom-drawn editor chrome reads these tokens so it matches the Origami widgets.
/// </summary>
public static class EditorTheme
{
    /// <summary>Default transition (seconds) when applying the editor theme to Origami. 0 = snap.</summary>
    public const float OrigamiTransitionSeconds = 0.25f;

    // -- Editor's Origami theme state ----------------------------------
    //
    // The editor owns its own OrigamiTheme and pushes it onto Origami's stack each frame
    // (see PushOrigami). Origami.Root is left untouched. SyncOrigami starts a transition into a
    // freshly-built target theme; TickOrigami advances the lerp once per frame.

    private static OrigamiTheme? s_origamiTheme;

    /// <summary>Live theme the editor pushes onto Origami's stack. Frame-fresh when transitioning.</summary>
    public static OrigamiTheme OrigamiTheme
    {
        get
        {
            if (s_origamiTheme == null || s_origamiTheme.Font == null)
                s_origamiTheme = BuildOrigamiTheme();
            return s_origamiTheme;
        }
        private set => s_origamiTheme = value;
    }

    private static OrigamiTheme? s_origamiStart;
    private static OrigamiTheme? s_origamiTarget;
    private static float s_origamiDuration;
    private static float s_origamiElapsed;

    /// <summary>True while a <see cref="SyncOrigami"/> transition is in progress.</summary>
    public static bool IsOrigamiTransitioning => s_origamiTarget != null;

    /// <summary>Rebuild the pushed Origami theme and transition toward it.</summary>
    public static void SyncOrigami(float transitionSeconds = OrigamiTransitionSeconds)
    {
        OrigamiTheme target = BuildOrigamiTheme();
        transitionSeconds *= AnimationScale;
        if (transitionSeconds <= 0f)
        {
            OrigamiTheme = target;
            s_origamiStart = null;
            s_origamiTarget = null;
            s_origamiDuration = 0f;
            s_origamiElapsed = 0f;
            return;
        }

        s_origamiStart = OrigamiTheme.Clone();
        s_origamiTarget = target;
        s_origamiDuration = transitionSeconds;
        s_origamiElapsed = 0f;
    }

    /// <summary>Advance the editor's Origami theme transition. Called from the editor's frame loop.</summary>
    public static void TickOrigami(float deltaSeconds)
    {
        if (s_origamiTarget == null || s_origamiStart == null) return;

        s_origamiElapsed += deltaSeconds;
        float t = s_origamiDuration > 0f ? Math.Clamp(s_origamiElapsed / s_origamiDuration, 0f, 1f) : 1f;

        if (t >= 1f)
        {
            OrigamiTheme = s_origamiTarget;
            s_origamiStart = null;
            s_origamiTarget = null;
            s_origamiDuration = 0f;
            s_origamiElapsed = 0f;
            return;
        }

        OrigamiTheme = Prowl.OrigamiUI.OrigamiTheme.Lerp(s_origamiStart, s_origamiTarget, t);
    }

    /// <summary>
    /// Push the editor's Origami theme onto Origami's stack. Wrap the editor's render in
    /// <c>using (EditorTheme.PushOrigami()) { ... }</c>.
    /// </summary>
    public static IDisposable PushOrigami() => Origami.PushTheme(OrigamiTheme);

    /// <summary> The editor theme = Origami's default palette + the editor's fonts and metrics. Icons are replaced with Font Awesome glyphs via BuildIconSet. </summary>
    public static OrigamiTheme BuildOrigamiTheme()
    {
        var t = OrigamiTheme.CreateDefaults();

        // Origami's defaults are the base; the user's customization is overlaid on top.
        Customization?.ApplyTo(t);

        t.Metrics = new OrigamiMetrics
        {
            Rounding          = Roundness,
            ContainerRounding = Roundness > 0f ? Roundness + 2f : 0f,
            SmallRounding     = Roundness * 0.5f,
            RowHeight         = RowHeight,
            HeaderHeight      = RowHeight,
            CompactHeight     = RowHeight - 4f,
            FontSize          = FontSize,
            FontSizeSmall     = FontSizeSmall,
            LabelWidthPercent = LabelWidthPercent,
            // Spacing / padding scale derived from the two editor knobs (Spacing=4, Padding=6 reproduce
            // Origami's stock 2/4/6/8 and 4/6/12).
            SpacingSmall      = Spacing * 0.5f,
            Spacing           = Spacing,
            SpacingMedium     = Spacing * 1.5f,
            SpacingLarge      = Spacing * 2f,
            PaddingSmall      = Padding * (2f / 3f),
            Padding           = Padding,
            PaddingLarge      = Padding * 2f,
            TabBarHeight      = TabBarHeight,
            TabPadding        = TabPadding,
            TabGap            = TabGap,
            TabCloseSize      = TabCloseSize,
            SplitterSize      = SplitterSize,
            DockPadding       = DockPadding,
            IndicatorSize     = IndicatorSize,
            IndicatorGap      = IndicatorGap,
            // Glass Blur toggle drives every backdrop-blur surface (dock windows, file dialog, header).
            WindowBackdropBlur = EffectiveBlur,
            BlurDockedWindows = UsesImageBackground,
            WindowOpacity = WindowOpacity,
        };
        Customization?.ApplyTo(t.Metrics);

        t.Font         = Font;
        t.FontMedium   = FontMedium;
        t.FontSemiBold = FontSemiBold;
        t.FontBold     = FontBold;
        t.FontMono     = FontMono;
        t.Icons        = BuildIconSet();
        return t;
    }

    /// <summary>The editor overrides Origami's built-in SVG icon set with Font Awesome glyphs (from the
    /// editor's <see cref="EditorIcons"/>) via the theme's <c>Icons</c> hook. Origami standalone keeps its
    /// own vector set. Falls back to Origami's defaults until the icon font is loaded.</summary>
    private static OrigamiIcons BuildIconSet()
    {
        // EditorGlyphIcon resolves the font at draw time, so chrome icons never flash blank before the
        // editor font finishes loading.
        static Prowl.Editor.GUI.EditorGlyphIcon I(string glyph) => new(glyph, scale: 0.82f);
        return new OrigamiIcons
        {
            ChevronDown = I(EditorIcons.ChevronDown), ChevronRight = I(EditorIcons.ChevronRight),
            ChevronUp = I(EditorIcons.ChevronUp), ChevronLeft = I(EditorIcons.ChevronLeft),
            ArrowLeft = I(EditorIcons.ArrowLeft), ArrowRight = I(EditorIcons.ArrowRight),
            ArrowUp = I(EditorIcons.ArrowUp), ArrowDown = I(EditorIcons.ArrowDown),
            Check = I(EditorIcons.Check), Close = I(EditorIcons.Xmark),
            Info = I(EditorIcons.CircleInfo), Warning = I(EditorIcons.TriangleExclamation),
            Danger = I(EditorIcons.CircleExclamation), Success = I(EditorIcons.CircleCheck),
            CheckboxOff = I(EditorIcons.Square), CheckboxOn = I(EditorIcons.SquareCheck),
            Search = I(EditorIcons.MagnifyingGlass), More = I(EditorIcons.EllipsisVertical),
            Eye = I(EditorIcons.Eye), EyeOff = I(EditorIcons.EyeSlash),
            Plus = I(EditorIcons.Plus), Pencil = I(EditorIcons.Pencil),
            Trash = I(EditorIcons.Trash), Duplicate = I(EditorIcons.Copy),
            Folder = I(EditorIcons.Folder), FolderPlus = I(EditorIcons.FolderPlus),
            File = I(EditorIcons.File), Document = I(EditorIcons.FileLines),
            Drive = I(EditorIcons.HardDrive), Star = I(EditorIcons.Star),
            Clock = I(EditorIcons.Clock), Desktop = I(EditorIcons.Desktop),
            Download = I(EditorIcons.Download), User = I(EditorIcons.User),
        };
    }

    // -- Fonts ---------------------------------------------------------

    /// <summary>Regular (400) weight the editor's primary UI face.</summary>
    public static FontFile? DefaultFont { get; set; }
    /// <summary>Bold (700) weight.</summary>
    public static FontFile? DefaultBoldFont { get; set; }
    /// <summary> Medium (500) weight font. </summary>
    public static FontFile? FontMedium { get; set; }
    /// <summary> Semi-bold (600) weight font. </summary>
    public static FontFile? FontSemiBold { get; set; }
    /// <summary> Monospace font for code and terminal displays. </summary>
    public static FontFile? FontMono { get; set; }
    /// <summary>Display face for wordmarks / big headings (Space Grotesk).</summary>
    public static FontFile? FontDisplay { get; set; }
    /// <summary>Logo face for the PROWL wordmark (Audiowide).</summary>
    public static FontFile? FontLogo { get; set; }
    /// <summary>Font Awesome solid (filled) glyphs, for drawing an icon directly in the filled style.</summary>
    public static FontFile? FontIconSolid { get; set; }
    /// <summary>Font Awesome regular (outline) glyphs, for drawing an icon directly in the outline style.</summary>
    public static FontFile? FontIconOutline { get; set; }

    /// <summary> Primary UI font, delegates to DefaultFont. </summary>
    public static FontFile? Font => DefaultFont;
    /// <summary> Bold UI font, falls back through DefaultBoldFont, FontSemiBold, then DefaultFont. </summary>
    public static FontFile? FontBold => DefaultBoldFont ?? FontSemiBold ?? DefaultFont;

    /// <summary> Font family name for the primary UI face. </summary>
    public static string DefaultFontName { get; set; } = "Geist";

    /// <summary> Multiplier for UI animation lengths, 0 for none. </summary>
    public static float AnimationScale { get; set; } = 1f;

    /// <summary> Font family name for the bold UI face. </summary>
    public static string DefaultBoldFontName { get; set; } = "Geist";
    /// <summary> Font family name or font file path for the monospace face. </summary>
    public static string MonoFontName { get; set; } = "JetBrains Mono";
    /// <summary> Bold, italic and bold italic faces of the monospace font, null when it has none. </summary>
    public static FontFile? FontMonoBold { get; set; }
    public static FontFile? FontMonoItalic { get; set; }
    public static FontFile? FontMonoBoldItalic { get; set; }

    // DPI Scaling value
    /// <summary> DPI scaling factor applied to all UI measurements. </summary>
    public static float UserScale { get; set; } = 1f;

    // -- Sizing (mutable so the Preferences panel can tweak) -----------
    /// <summary> Height of the main menu bar. </summary>
    public static float MenuBarHeight { get; set; } = 40f;
    /// <summary> Height of the status bar. </summary>
    public static float StatusBarHeight { get; set; } = 26f;
    /// <summary> Standard row height for lists, trees and property grids. </summary>
    public static float RowHeight { get; set; } = 24f;
    // Base spacing/padding the full Origami metric scale (SpacingSmall..PaddingLarge) is derived from
    // these in BuildOrigamiTheme, so tweaking them retunes gaps/padding everywhere (property grid, etc.).
    /// <summary> Base spacing unit from which the full Origami spacing scale is derived. </summary>
    public static float Spacing { get; set; } = 2f;
    /// <summary> Base padding unit from which the full Origami padding scale is derived. </summary>
    public static float Padding { get; set; } = 6f;
    /// <summary> Base font size for UI text. </summary>
    public static float FontSize { get; set; } = 17f;
    /// <summary> How many points smaller secondary text is than <see cref="FontSize"/>. </summary>
    public static float SmallFontDelta { get; set; } = 2f;
    /// <summary> Smaller font size for secondary labels and captions. </summary>
    public static float FontSizeSmall => FontSize - SmallFontDelta;
    /// <summary> Larger font size for headings and emphasis. </summary>
    public static float FontSizeLarge => FontSize + 2f;
    /// <summary> Font size for the PROWL logo wordmark. </summary>
    public static float FontSizeLogo { get; set; } = 72f;
    /// <summary> Share of a property row's width given to its label in the inspector, as a percentage from 0 to 100. </summary>
    public static float LabelWidthPercent { get; set; } = 40f;
    /// <summary> Corner rounding radius for panels, buttons and containers. </summary>
    public static float Roundness { get; set; } = 6f;

    // -- Effects (mirrored from EditorThemeData; applied globally) -----
    /// <summary> Enables glass-morphism blur on backdrop surfaces. </summary>
    public static bool GlassBlur { get; set; } = true;
    /// <summary> Opacity of dock window fills, from 0 to 1. </summary>
    public static float WindowOpacity { get; set; } = 0.8f;
    /// <summary> Blur radius in pixels when GlassBlur is enabled. </summary>
    public static float BlurAmount { get; set; } = 22f;
    /// <summary> Enables drop shadows on popovers, dropdowns and modals. </summary>
    public static bool DropShadows { get; set; } = true;
    /// <summary> Enables glow effect on accent-colored elements. </summary>
    public static bool AccentGlow { get; set; } = true;
    /// <summary> Enables anti-aliasing for UI rendering. </summary>
    public static bool AntiAliasing { get; set; } = true;
    /// <summary> Enables animated background effects (nebula, comets, stars). </summary>
    public static bool AnimatedBackground { get; set; } = true;
    /// <summary> Speed multiplier for background animations. </summary>
    public static float BackgroundSpeed { get; set; } = 1f;
    /// <summary> Style of the editor background (Nebula, Gradient, Solid). </summary>
    public static EditorBackgroundStyle BackgroundStyle { get; set; } = EditorBackgroundStyle.Nebula;
    /// <summary> First gradient color for the background. </summary>
    public static Color BackgroundColorA { get; set; } = Color.FromArgb(27, 17, 48);
    /// <summary> Second gradient color for the background. </summary>
    public static Color BackgroundColorB { get; set; } = Color.FromArgb(8, 6, 12);
    /// <summary> Shows gradient layers in the nebula background. </summary>
    public static bool BgShowGradients { get; set; } = true;
    /// <summary> Deepest void color behind all background layers. </summary>
    public static Color BackgroundVoidColor { get; set; } = Color.FromArgb(6, 4, 9);
    /// <summary> Absolute path of the background image, used by the Image style. </summary>
    public static string BackgroundImagePath { get; set; } = "";
    /// <summary> How the background image is fitted to the window. </summary>
    public static BackgroundImageFit BackgroundImageFit { get; set; } = BackgroundImageFit.Fill;
    /// <summary> How much the background image is darkened, from 0 to 1. </summary>
    public static float BackgroundImageDim { get; set; } = 0.3f;
    /// <summary> Blur radius over the background image in pixels. </summary>
    public static float BackgroundImageBlur { get; set; }

    /// <summary>True when the (animated or static) nebula should be drawn rather than a gradient/solid.</summary>
    public static bool UsesNebulaBackground => AnimatedBackground || BackgroundStyle == EditorBackgroundStyle.Nebula;

    /// <summary>True when a wallpaper image is behind the editor, the only background with enough detail for docked windows to need blur.</summary>
    public static bool UsesImageBackground => !UsesNebulaBackground && BackgroundStyle == EditorBackgroundStyle.Image;

    /// <summary>Blur radius for glass that sits over the background but never over other windows, such as docked windows and header chips.</summary>
    public static float DockedBlur => UsesImageBackground ? EffectiveBlur : 0f;

    /// <summary>The blur radius actually pushed into Origami's metrics (0 when Glass Blur is off).</summary>
    public static float EffectiveBlur => GlassBlur ? BlurAmount : 0f;

    /// <summary> Size of dock zone indicators. </summary>
    public static float IndicatorSize { get; set; } = 28f;
    /// <summary> Gap between dock zone indicators. </summary>
    public static float IndicatorGap { get; set; } = 4f;
    /// <summary> Width of dock splitters. </summary>
    public static float SplitterSize { get; set; } = 6f;
    /// <summary> Padding inside dock panels. </summary>
    public static float DockPadding { get; set; } = 6f;

    /// <summary> Horizontal padding at the edges of panels and windows. </summary>
    public static float SidePixelPadding { get; set; } = 10f;
    /// <summary> Spacing between items in the vertical navbar. </summary>
    public static float VerticalNavbarSpacing { get; set; } = 4f;

    /// <summary> Height of the tab bar. </summary>
    public static float TabBarHeight { get; set; } = 32f;
    /// <summary> Horizontal padding inside each tab. </summary>
    public static float TabPadding { get; set; } = 12f;
    /// <summary> Size of the tab close button. </summary>
    public static float TabCloseSize { get; set; } = 14f;
    /// <summary> Gap between adjacent tabs. </summary>
    public static float TabGap { get; set; }

    // ==================================================================
    //  Colour tokens
    //
    //  Origami's default theme is the source of truth. The live palette is
    //  EditorTheme.OrigamiTheme = Origami defaults + the user's Customization
    //  (applied in BuildOrigamiTheme). The tokens below are computed VIEWS over
    //  that live theme, so editing a ramp in Preferences retints the whole editor
    //  and every Origami widget at once. A few depth tokens are editor-specific
    //  (Origami has no ramp for the void / app-shell / separator).
    // ==================================================================

    /// <summary>User customization overlaid onto Origami's defaults when building the live theme.
    /// Null = pure Origami defaults. Set by <see cref="EditorSettings.ApplyTheme"/>.</summary>
    public static EditorThemeData? Customization { get; set; }

    private static OrigamiTheme T => OrigamiTheme;

    // -- Neutral: editor depth stack. 100/200/500 are editor-specific; 300/400/600/700 map to the ramp. --
    public static Color Neutral100 => WithAlpha(T.Neutral.C100, 255);      // void deepest base
    public static Color Neutral200 => WithAlpha(T.Neutral.C400, 240);      // app shell
    public static Color Neutral300 => T.Neutral.C300;                      // panels / sidebar glass
    public static Color Neutral400 => T.Neutral.C500;                      // cards / raised surface
    public static Color Neutral500 => WithAlpha(T.BorderStrong, 46);   // border / separator
    public static Color Neutral600 => T.Neutral.C600;
    public static Color Neutral700 => T.Neutral.C700;

    // -- Brand ramps (the editor's ★400 slot maps to the ramp's bright C500 stop). --
    public static Color Purple100 => T.Primary.C100;
    public static Color Purple200 => T.Primary.C200;
    public static Color Purple300 => T.Primary.C300;
    public static Color Purple400 => T.Primary.C500;
    public static Color Purple500 => T.Primary.C600;
    public static Color Purple600 => T.Primary.C700;
    public static Color Purple700 => T.Primary.C700;

    public static Color Blue100 => T.Blue.C100;
    public static Color Blue200 => T.Blue.C200;
    public static Color Blue300 => T.Blue.C300;
    public static Color Blue400 => T.Blue.C500;
    public static Color Blue500 => T.Blue.C600;
    public static Color Blue600 => T.Blue.C700;
    public static Color Blue700 => T.Blue.C700;

    public static Color Red100 => T.Red.C100;
    public static Color Red200 => T.Red.C200;
    public static Color Red300 => T.Red.C300;
    public static Color Red400 => T.Red.C500;
    public static Color Red500 => T.Red.C600;
    public static Color Red600 => T.Red.C700;
    public static Color Red700 => T.Red.C700;

    public static Color Green100 => T.Green.C100;
    public static Color Green200 => T.Green.C200;
    public static Color Green300 => T.Green.C300;
    public static Color Green400 => T.Green.C500;
    public static Color Green500 => T.Green.C600;
    public static Color Green600 => T.Green.C700;
    public static Color Green700 => T.Green.C700;

    public static Color Amber100 => T.Amber.C100;
    public static Color Amber200 => T.Amber.C200;
    public static Color Amber300 => T.Amber.C300;
    public static Color Amber400 => T.Amber.C500;
    public static Color Amber500 => T.Amber.C600;
    public static Color Amber600 => T.Amber.C700;
    public static Color Amber700 => T.Amber.C700;

    // -- Ink: borders (100/200 editor-specific) + text hierarchy (300 hint -> 500 primary). --
    public static Color Ink100 => WithAlpha(T.BorderStrong, 40);
    public static Color Ink200 => WithAlpha(T.BorderStrong, 72);
    public static Color Ink300 => T.Ink.C300;
    public static Color Ink400 => T.Ink.C400;
    public static Color Ink500 => T.Ink.C500;
    public static Color Ink600 => T.Ink.C600;
    public static Color Ink700 => T.Ink.C700;
    /// <summary>Dim text tier (below <see cref="Ink300"/>), for de-emphasised metadata.</summary>
    public static Color InkDim => T.Ink.C200;
    /// <summary>Faintest text tier, for the most-muted captions / placeholders.</summary>
    public static Color InkFaint => T.Ink.C100;

    // -- Semantic surfaces / states. --
    /// <summary>Inset glass fill for toolbars, headers, tag pills and search fields within a panel.</summary>
    public static Color Glass => T.Glass;
    /// <summary>Menu / dropdown / popover surface (more opaque so it reads over anything).</summary>
    public static Color Popover => T.Popover;
    /// <summary>Soft hairline border / divider.</summary>
    public static Color BorderSoft => T.BorderSoft;
    /// <summary>Stronger border for focused / emphasised edges.</summary>
    public static Color BorderStrong => T.BorderStrong;
    /// <summary>Drop-shadow colour for popovers, dropdowns and modals.</summary>
    public static Color Shadow => T.Shadow;
    /// <summary>The bright accent (buttons, focus, active). Same as <see cref="Purple400"/>.</summary>
    public static Color Accent => T.Primary.C500;
    /// <summary>Brighter accent for hover.</summary>
    public static Color AccentBright => T.Primary.C600;
    /// <summary>Light accent for text / small highlights.</summary>
    public static Color AccentText => T.Primary.C700;

    /// <summary> Hover highlight overlay color. </summary>
    public static Color Hover => WithAlpha(Accent, 31);
    /// <summary> Selected / active highlight overlay color. </summary>
    public static Color Selected => WithAlpha(Accent, 41);

    /// <summary> Returns a copy of the color with the specified alpha channel value. </summary>
    public static Color WithAlpha(Color c, int a) => Color.FromArgb(a, c.R, c.G, c.B);

    /// <summary>A theme colour as a canvas colour, its alpha scaled.</summary>
    public static Prowl.Vector.Color32 ToColor32(Color c, float alpha = 1f)
        => new(c.R, c.G, c.B, (byte)Math.Clamp((int)(c.A * alpha), 0, 255));
}
