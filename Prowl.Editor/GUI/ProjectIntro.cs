// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Vector;

namespace Prowl.Editor.GUI;

/// <summary>
/// The animation played as a project opens: it covers the launcher, holds while the project loads (saying what
/// is loading), then reveals the editor. Its timeline follows the theme's UI Animations setting.
/// </summary>
internal sealed class ProjectIntro
{
    private const int BarCount = 10;
    private const double FastFadeIn = 0.2;
    private const double FastFadeOut = 0.3;
    private const double BrandStart = 0.4; // logo starts spinning in while the bars close

    private double _time = double.MaxValue;
    // The timeline follows the UI Animations setting, read when the intro starts so changing it midway
    // doesn't jump. Slow always plays the bars and the logo animation, and Normal plays them only for a project
    // that was just created, otherwise playing as Fast. Fast cross-fades through black to the still logo and
    // out again, and Off cuts to the still logo and then to the editor. Either way the logo stays up only while
    // the project is still opening, though Fast always finishes fading in before it fades out. An editor the
    // prowl CLI started always plays as Off.
    private UiAnimationSpeed _speed = UiAnimationSpeed.Normal; // the style playing, after Normal is settled
    private bool _closing; // true = closing phase (bars sliding in)
    private bool _held;    // the hold is over, or was skipped
    private bool _skipped;
    private float _spin;   // degrees the logo has turned while held

    private bool IsFull => _speed >= UiAnimationSpeed.Normal;
    private double CloseDuration => _speed switch // bars close over launcher
    {
        UiAnimationSpeed.Off => 0,
        UiAnimationSpeed.Fast => FastFadeIn,
        _ => 1.6,
    };
    private double OpenStart => IsFull ? 3.95 : CloseDuration; // bars open once the logo animation has played
    private double OpenDuration => _speed switch // bars open revealing editor
    {
        UiAnimationSpeed.Off => 0,
        UiAnimationSpeed.Fast => FastFadeOut,
        _ => 1.55,
    };
    private double Duration => OpenStart + OpenDuration;
    private double HoldAt => CloseDuration; // waits here, the logo spinning, while the project opens

    // With animations off the intro has no length, so it also counts as playing while it waits at its start.
    /// <summary>Whether the intro is over the launcher or the editor.</summary>
    public bool IsPlaying => _time < Duration || (!_held && _time == HoldAt);

    /// <summary>Whether the intro is still closing over the launcher, before the editor is drawn behind it.</summary>
    public bool IsClosing => _closing;

    /// <summary>How visible the launcher's tip strip should be, from 0 to 1: it fades out as the intro reveals the editor.</summary>
    public float TipAlpha
    {
        get
        {
            if (!IsPlaying || !_held || _time < OpenStart) return 1f;
            double fadeOutDuration = Math.Min(0.8, OpenDuration);
            float t = fadeOutDuration > 0 ? (float)((_time - OpenStart) / fadeOutDuration) : 1f;
            return 1f - Math.Clamp(t, 0f, 1f);
        }
    }

    /// <summary>
    /// Starts the intro over the launcher, as a project opened from it starts loading.
    /// </summary>
    /// <param name="newProject">
    /// <c>true</c> if the project was just created, which plays the full intro when UI Animations is Normal.
    /// </param>
    public void Start(bool newProject)
    {
        ReadSpeed(newProject);
        _time = 0;
        _held = _skipped = false;
        _spin = 0f;
        _closing = true;
    }

    /// <summary>
    /// Starts the intro for a project opened at startup, with no launcher to cover.
    /// </summary>
    /// <param name="waitForRestore">
    /// <c>true</c> if the project's packages still have to load, so the intro holds over the editor until
    /// they have; <c>false</c> to play no intro.
    /// </param>
    public void StartWithoutLauncher(bool waitForRestore)
    {
        ReadSpeed(newProject: false);
        _closing = false;
        _time = waitForRestore ? HoldAt : Duration + 1; // past the end no animation
    }

    /// <summary>
    /// While the intro closes over the launcher, blocks input to it, and ends the close phase once the launcher is covered.
    /// </summary>
    /// <param name="paper">The editor's UI.</param>
    /// <param name="w">The screen width.</param>
    /// <param name="h">The screen height.</param>
    /// <returns><c>true</c> while the launcher still shows, so the editor isn't drawn yet; otherwise <c>false</c>.</returns>
    public bool UpdateClose(Paper paper, float w, float h)
    {
        if (!_closing) return false;

        paper.Box("intro_blocker")
            .PositionType(PositionType.SelfDirected).Position(0, 0)
            .Size(w, h)
            .Layer(Layer.Overlay)
            .OnClick(0, (_, _) => { }); // absorb all clicks

        // Switch to editor once screen is fully covered (hold phase)
        if (_time < CloseDuration) return true;
        _closing = false; // next frame draws editor behind open phase
        return false;
    }

    /// <summary>
    /// Advances the intro and draws it over everything else, along with what is loading while it holds.
    /// </summary>
    /// <param name="paper">The editor's UI.</param>
    /// <param name="deltaTime">The seconds since the last frame.</param>
    public void Draw(Paper paper, double deltaTime)
    {
        if (!IsPlaying) return;

        // Clamp delta to avoid jumping the animation after heavy loading frames.
        // A normal frame is ~16ms; anything above 100ms is a loading stall.
        double delta = Math.Min(deltaTime, 0.05);
        _time += delta;
        if (!_held && _time >= HoldAt) Hold((float)delta);
        DrawOverlay(paper);
        if (!_held && _spin >= StatusAfter) DrawStatus(paper);
    }

    /// <summary>
    /// Picks the intro's style from the UI Animations setting: Normal plays in full only for a new project, and an
    /// editor the prowl CLI started plays none, whatever the setting.
    /// </summary>
    private void ReadSpeed(bool newProject)
    {
        _speed = Program.StartedFromCli ? UiAnimationSpeed.Off
            : EditorTheme.Customization?.UiAnimations ?? UiAnimationSpeed.Normal;
        if (_speed == UiAnimationSpeed.Normal && !newProject)
            _speed = UiAnimationSpeed.Fast;
    }

    // Keeps the splash up until the project's scene opens, then lets the logo finish its turn so it doesn't jump.
    // With the still logo (Fast or Off) it lets go as soon as the scene opens; the spin then only delays the status.
    // The hold starts once Fast's fade-in has finished, so that fade always plays out before the fade out begins.
    private void Hold(float delta)
    {
        bool waiting = EditorApplication.IsOpeningProject && !_skipped;
        float spun = _spin + HoldSpeed * delta;
        bool turned = !IsFull || _spin == 0f || MathF.Floor(spun / 360f) > MathF.Floor(_spin / 360f);
        if (!waiting && turned)
        {
            _held = true;
            _spin = 0f;
            return;
        }
        _time = HoldAt;
        _spin = spun;
    }

    private void DrawStatus(Paper paper)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        const float Width = 360f;
        float w = paper.ScreenRect.Size.X;
        float h = paper.ScreenRect.Size.Y;
        Packages.PackageOperation? restore = Packages.EditorPackageHost.OpenRestore;

        // Takes the clicks that would reach the editor behind.
        using (paper.Box("intro_hold").PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, h)
            .Layer(Layer.Overlay + 1).StopEventPropagation().Enter())
        using (paper.Column("intro_status").PositionType(PositionType.SelfDirected)
            .Position((w - Width) / 2f, h / 2f + 130f).Width(Width).Height(UnitValue.Auto).Gap(12).Enter())
        {
            paper.Box("intro_state").Height(18).IsNotInteractable()
                .Text(restore?.Status is { Length: > 0 } status ? status
                    : Loc.Get(Packages.EditorPackageHost.AwaitingOpenRestore ? "pkg.open_title" : "pkg.open_compiling"), font)
                .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter).TextTruncate();

            float progress = restore?.Progress ?? 0f;
            Origami.ProgressBar(paper, "intro_bar", Math.Max(progress, 0f)).Thickness(4).Indeterminate(progress <= 0f).Show();

            using (paper.Row("intro_actions").Height(UnitValue.Auto).JustifyContent(LayoutJustification.Center).Enter())
                Origami.Button(paper, "intro_skip", Loc.Get("pkg.open_skip"), () =>
                    {
                        _skipped = true;
                        Packages.EditorPackageHost.OpenRestore?.Cancel();
                    }).Small().Outline().Disabled(_skipped).Show();
        }
    }

    private void DrawOverlay(Paper paper)
    {
        float w = paper.ScreenRect.Size.X;
        float h = paper.ScreenRect.Size.Y;

        if (!IsFull)
        {
            DrawFade(paper, w, h);
            return;
        }

        paper.Box("intro_overlay")
            .PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, h)
            .IsNotInteractable()
            .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
            {
                Scribe.FontFile? font = EditorTheme.FontLogo ?? EditorTheme.DefaultBoldFont;
                Vector.Color black = Prowl.Vector.Color32.FromArgb(255, 8, 8, 10);
                float barH = (float)h / BarCount;
                double time = _time;
                float brandFade = 1f;

                // -- CLOSE PHASE: Bars slide IN --
                if (time < CloseDuration)
                {
                    float t = (float)(time / CloseDuration);
                    for (int i = 0; i < BarCount; i++)
                    {
                        float barPhase = Math.Clamp((t - i * 0.04f) / 0.5f, 0f, 1f);
                        float eased = EaseInOutQuart(barPhase);
                        float slideX = (i % 2 == 0) ? -(1f - eased) * w : (1f - eased) * w;
                        canvas.RectFilled(slideX, i * barH, w, barH + 1, black);
                    }
                }
                // -- HOLD PHASE: the logo animation plays out --
                else if (time < OpenStart)
                {
                    canvas.RectFilled(0, 0, w, h, black);
                }
                // -- OPEN PHASE: Bars slide OUT, brand fades out --
                else
                {
                    float t = Math.Clamp((float)((time - OpenStart) / OpenDuration), 0f, 1f);
                    for (int i = 0; i < BarCount; i++)
                    {
                        float barPhase = Math.Clamp((t - i * 0.05f) / 0.5f, 0f, 1f);
                        float eased = EaseInOutQuart(barPhase);
                        float slideX = (i % 2 == 0) ? -eased * w : eased * w;
                        canvas.RectFilled(slideX, i * barH, w, barH + 1, black);
                    }
                    brandFade = EaseOutQuart(1f - Math.Clamp(t / 0.3f, 0f, 1f));
                }

                if (time >= BrandStart && brandFade > 0f)
                    DrawBrand(canvas, w / 2f, h / 2f, (float)(time - BrandStart), _spin, brandFade, font);
            }));
    }

    /// <summary>Draws the intro without the bars or logo animation: the still logo on black, faded in and out (Fast) or cut to (Off).</summary>
    private void DrawFade(Paper paper, float w, float h)
    {
        float cover;
        if (!_held)
            cover = CloseDuration > 0 ? EaseInOutCubic(Math.Clamp((float)(_time / CloseDuration), 0f, 1f)) : 1f;
        else if (OpenDuration > 0)
            cover = 1f - EaseInOutCubic(Math.Clamp((float)((_time - OpenStart) / OpenDuration), 0f, 1f));
        else
            cover = 0f;
        if (cover <= 0f) return;

        Vector.Color black = Prowl.Vector.Color32.FromArgb((byte)(cover * 255), 8, 8, 10);
        Scribe.FontFile? font = EditorTheme.FontLogo ?? EditorTheme.DefaultBoldFont;
        paper.Box("intro_overlay")
            .PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, h)
            .IsNotInteractable()
            .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
            {
                canvas.RectFilled(0, 0, w, h, black);
                // The lockup as the full animation ends: logo facing, wordmark in place.
                DrawBrand(canvas, w / 2f, h / 2f, TextEnd, 0f, cover, font);
            }));
    }

    // Brand animation timeline, in seconds from BrandStart.
    private const float SpinInEnd = 1.0f;      // edge on to facing, slowing but never stopping
    private const float SpinOutEnd = 2.25f;    // one more full turn while shrinking, settling facing
    private const float MoveStart = 1.95f;     // logo slides aside into the lockup
    private const float MoveEnd = 2.75f;
    private const float TextStart = 2.2f;      // wordmark fades in and unblurs
    private const float TextEnd = 3.2f;
    private const float SpinStartScale = 1.8f; // logo size while spinning, relative to its lockup size
    private const float TextStartBlur = 18f;
    private const float HoldSpeed = 252f;  // degrees a second, SpinAngle's own speed at the hold
    private const float StatusAfter = 90f; // degrees turned before saying what is loading

    // The intro brand lockup: the Prowl logo to the LEFT of the PROWL wordmark, the pair centered on (cx, cy).
    // The logo spins in about its vertical axis at the screen center, shrinks, then slides aside while the
    // wordmark fades in under a clearing blur that sits between the text and the logo.
    private static void DrawBrand(Prowl.Quill.Canvas canvas, float cx, float cy, float time, float spin, float fade, Scribe.FontFile? font)
    {
        const string Word = "PROWL";
        const float LetterSpacing = 10f, Gap = 8f;

        // Size the logo to the wordmark's height and measure the text (with its spacing) so the
        // [logo | gap | text] lockup can be centered horizontally as a whole.
        float textW = 0f, lockupH = 88f;
        if (font != null)
        {
            Float2 m = canvas.MeasureText(Word, EditorTheme.FontSizeLogo, font, LetterSpacing);
            textW = (float)m.X;
            lockupH = (float)m.Y;
        }
        float logoH = lockupH * 1.375f;        // logo drawn ~38% larger than the wordmark height
        float logoW = logoH * (282f / 264f);   // logo viewBox aspect
        float totalW = logoW + (textW > 0f ? Gap + textW : 0f);
        float left = cx - totalW / 2f;
        float textX = left + logoW + Gap;

        if (font != null && time > TextStart)
        {
            float t = EaseOutCubic(Math.Clamp((time - TextStart) / (TextEnd - TextStart), 0f, 1f));
            float drift = (1f - t) * 16f;
            Vector.Color textColor = Prowl.Vector.Color32.FromArgb((byte)(t * fade * 255), 230, 230, 230);
            canvas.DrawText(Word, textX + drift, cy, textColor, EditorTheme.FontSizeLogo, font,
                LetterSpacing, new Float2(0f, 0.5f), quality: Scribe.FontQuality.Ultra);

            float blur = TextStartBlur * MathF.Pow(1f - t, 1.5f);
            if (blur > 0.5f)
            {
                float pad = blur * 2f + 4f;
                canvas.SetBackdropBlur(blur);
                canvas.RectFilled(textX - pad, cy - lockupH / 2f - pad, textW + drift + pad * 2f, lockupH + pad * 2f,
                    Prowl.Vector.Color32.FromArgb(0, 0, 0, 0));
                canvas.ClearBackdropBlur();
            }
        }

        float angle = SpinAngle(time) + spin;
        float facing = MathF.Cos(angle * MathF.PI / 180f);
        float width = MathF.Abs(facing);
        if (width < 0.01f) return;

        float shrink = SmoothStep(Math.Clamp((time - SpinInEnd) / (SpinOutEnd - SpinInEnd), 0f, 1f));
        float scale = SpinStartScale + (1f - SpinStartScale) * shrink;
        float move = EaseInOutCubic(Math.Clamp((time - MoveStart) / (MoveEnd - MoveStart), 0f, 1f));
        float logoX = cx + (left + logoW / 2f - cx) * move;

        // The back face reads darker, and both faces dim as they turn edge on.
        float shade = (facing >= 0f ? 230f : 120f) * (0.55f + 0.45f * width);
        float appear = Math.Clamp(time / 0.2f, 0f, 1f);
        var tint = System.Drawing.Color.FromArgb((byte)(appear * fade * 255), (byte)shade, (byte)shade, (byte)shade);

        canvas.SaveState();
        canvas.TransformBy(Prowl.Vector.Spatial.Transform2D.CreateTranslation(logoX, cy));
        canvas.TransformBy(Prowl.Vector.Spatial.Transform2D.CreateScale(scale * width, scale));
        EditorIcons.ProwlLogo.Draw(canvas, new Rect(-logoW / 2f, -logoH / 2f, logoW / 2f, logoH / 2f), tint, 1f);
        canvas.RestoreState();
    }

    // Degrees about the vertical axis, 90 is edge on and multiples of 360 face the viewer. Two hermite
    // segments: fast in from edge on and slow through facing, then a faster full turn that settles facing.
    private static float SpinAngle(float time)
    {
        if (time < SpinInEnd)
            return Hermite(90f, 600f, 360f, 45f, SpinInEnd, time / SpinInEnd);
        if (time < SpinOutEnd)
            return Hermite(360f, 45f, 720f, 0f, SpinOutEnd - SpinInEnd, (time - SpinInEnd) / (SpinOutEnd - SpinInEnd));
        return 720f;
    }

    // Cubic hermite from p0 to p1 over duration seconds, with start and end speeds m0 and m1 per second.
    private static float Hermite(float p0, float m0, float p1, float m1, float duration, float s)
    {
        float s2 = s * s, s3 = s2 * s;
        return (2f * s3 - 3f * s2 + 1f) * p0 + (s3 - 2f * s2 + s) * duration * m0
            + (-2f * s3 + 3f * s2) * p1 + (s3 - s2) * duration * m1;
    }

    private static float SmoothStep(float x) => x * x * (3f - 2f * x);
    private static float EaseOutCubic(float x) => 1f - MathF.Pow(1f - x, 3f);
    private static float EaseInOutCubic(float x) => x < 0.5f ? 4f * x * x * x : 1f - MathF.Pow(-2f * x + 2f, 3f) / 2f;
    private static float EaseOutQuart(float x) => 1f - MathF.Pow(1f - x, 4f);
    private static float EaseInOutQuart(float x) => x < 0.5f ? 8f * x * x * x * x : 1f - MathF.Pow(-2f * x + 2f, 4f) / 2f;
}
