// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Vector;

using Color = System.Drawing.Color;

namespace Prowl.OrigamiUI;

/// <summary>Toast severity level, determines accent color and icon.</summary>
public enum ToastType { Info, Success, Warning, Error }

/// <summary>
/// Toast notification system for Origami. Manages the toast queue internally.
/// Use the fluent builder returned by <see cref="Origami.Toast(string)"/> to fire toasts.
/// Call <see cref="Draw"/> once per frame from the host's render loop.
/// </summary>
public sealed class Toasts
{
    // ── Instance (builder) state ─────────────────────────────

    private string _title;
    private string _message = "";
    private ToastType _type = ToastType.Info;
    private float _duration;

    internal Toasts(string title) => _title = title;

    /// <summary>Set the toast body message.</summary>
    public Toasts Message(string message) { _message = message; return this; }

    /// <summary>Set the toast type/severity (default Info).</summary>
    public Toasts Type(ToastType type) { _type = type; return this; }

    /// <summary>Set toast to Info style.</summary>
    public Toasts Info() { _type = ToastType.Info; return this; }

    /// <summary>Set toast to Success style.</summary>
    public Toasts Success() { _type = ToastType.Success; return this; }

    /// <summary>Set toast to Warning style.</summary>
    public Toasts Warning() { _type = ToastType.Warning; return this; }

    /// <summary>Set toast to Error style.</summary>
    public Toasts Error() { _type = ToastType.Error; return this; }

    /// <summary>
    /// Set the display duration in seconds. Set this to <c>0</c> to use the default duration, which depends on the
    /// length of the text.
    /// </summary>
    public Toasts Duration(float seconds) { _duration = seconds; return this; }

    /// <summary>Fire the toast notification. An identical toast already on screen is moved to the front and its counter bumped instead.</summary>
    public void Show()
    {
        float duration = _duration == 0 ? ReadingTime(_title, _message, _type) : _duration;
        int index = s_toasts.FindIndex(t => t.Title == _title && t.Message == _message && t.Type == _type);
        if (index < 0)
        {
            s_toasts.Add(new ToastEntry { Title = _title, Message = _message, Type = _type, Duration = duration });
            return;
        }

        ToastEntry toast = s_toasts[index];
        s_toasts.RemoveAt(index);
        toast.Count++;
        toast.Duration = duration;
        toast.Elapsed = MathF.Min(toast.Elapsed, FadeInTime);
        s_toasts.Add(toast);
    }

    // ── Static convenience shortcuts ────────────────────────

    /// <summary>Fire a toast immediately with the given parameters.</summary>
    /// <param name="title">The toast title.</param>
    /// <param name="message">The body text shown under the title.</param>
    /// <param name="type">The severity, which picks the accent colour and icon.</param>
    /// <param name="duration">Seconds to show the toast for, or <c>0</c> to use the default, which depends on the
    /// length of the text.</param>
    public static void Show(string title, string message, ToastType type = ToastType.Info, float duration = 0)
        => new Toasts(title) { _message = message, _type = type, _duration = duration }.Show();

    /// <summary>
    /// Works out how long a toast should stay on screen so its text can be read: a short base time
    /// plus time per character, never less than 3 seconds (5 for errors) and never more than 15.
    /// </summary>
    private static float ReadingTime(string title, string message, ToastType type)
    {
        const float BaseTime = 1.5f;          // time to notice the toast and start reading
        const float SecondsPerChar = 0.06f;   // about 200 words per minute
        float min = type == ToastType.Error ? 5f : 3f;
        int chars = (title?.Length ?? 0) + (message?.Length ?? 0);
        return Math.Clamp(BaseTime + chars * SecondsPerChar, min, 15f);
    }

    /// <summary>Fire an Info toast.</summary>
    public static void Info(string title, string message) => Show(title, message, ToastType.Info);

    /// <summary>Fire a Success toast.</summary>
    public static void Success(string title, string message) => Show(title, message, ToastType.Success);

    /// <summary>Fire a Warning toast.</summary>
    public static void Warning(string title, string message) => Show(title, message, ToastType.Warning);

    /// <summary>Fire an Error toast.</summary>
    public static void Error(string title, string message) => Show(title, message, ToastType.Error);

    // ── Static system (queue + rendering) ────────────────────

    private sealed class ToastEntry
    {
        public string Title = "";
        public string Message = "";
        public ToastType Type;
        public float Duration;
        public float Elapsed;
        public int Count = 1;
    }

    private static readonly List<ToastEntry> s_toasts = [];

    // Prototype .w2toast geometry (literal px, matching the Nebula HTML/CSS).
    private const float ToastWidth = 300f;   // >= min-width 240
    private const float BadgeSize = 26f;     // .tic 26x26
    private static float BadgeRadius => Origami.Current.Metrics.Rounding;
    private const float PadX = 13f;          // padding 11px 13px
    private const float PadY = 11f;
    private const float Gap = 11f;           // flex gap
    private static float CardRadius => Origami.Current.Metrics.ContainerRounding;
    private const float StackGap = 9f;       // .w2toast-stack gap 9

    private const float FadeInTime = 0.3f;
    private const float FadeOutTime = 0.5f;
    private const int ToastLayer = Layer.Overlay + 100000;

    /// <summary>Draw all active toasts. Call once per frame from the host render loop.</summary>
    public static void Draw(Paper paper)
    {
        if (s_toasts.Count == 0) return;

        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics metrics = theme.Metrics;
        Scribe.FontFile? font = theme.Font;
        if (font == null) return;
        Scribe.FontFile titleFace = theme.Medium ?? font;   // .w2toast title is weight 500

        // Age the toasts and drop the expired ones before laying anything out.
        float dt = paper.DeltaTime;
        for (int i = s_toasts.Count - 1; i >= 0; i--)
        {
            s_toasts[i].Elapsed += dt;
            if (s_toasts[i].Elapsed >= s_toasts[i].Duration)
                s_toasts.RemoveAt(i);
        }
        if (s_toasts.Count == 0) return;

        // A screen-sized column stacks the toasts against its bottom-right corner, oldest at the top,
        // so each card can size itself to its wrapped text.
        using (paper.Column("toast_stack")
            .PositionType(PositionType.SelfDirected)
            .Position(0, 0)
            .Size((float)paper.ScreenRect.Size.X, (float)paper.ScreenRect.Size.Y)
            .Padding(metrics.PaddingLarge)
            .Gap(StackGap)
            .Layer(ToastLayer)
            .IsNotInteractable()
            .Enter())
        {
            for (int i = 0; i < s_toasts.Count; i++)
                DrawToast(paper, s_toasts[i], i, theme, font, titleFace);
        }
    }

    /// <summary>Draws one queued toast card as the next entry in the toast stack.</summary>
    private static void DrawToast(Paper paper, ToastEntry toast, int i, OrigamiTheme theme, Scribe.FontFile font, Scribe.FontFile titleFace)
    {
        OrigamiMetrics metrics = theme.Metrics;

        float fadeIn = FadeInTime * paper.TransitionScale, fadeOut = FadeOutTime * paper.TransitionScale;
        float fade = 1f;
        if (toast.Elapsed < fadeIn)
            fade = toast.Elapsed / fadeIn;
        else if (toast.Elapsed > toast.Duration - fadeOut)
            fade = (toast.Duration - toast.Elapsed) / fadeOut;

        float slideX = (1f - MathF.Min(1f, toast.Elapsed / 0.2f)) * 40f;

        Color Fade(Color c) => Color.FromArgb(Math.Clamp((int)(c.A * fade), 0, 255), c.R, c.G, c.B);

        Color semantic = GetSemantic(toast.Type, theme);
        bool hasSub = !string.IsNullOrEmpty(toast.Message);

        Color bg = Fade(theme.Popover);
        Color border = Fade(theme.BorderStrong);
        Color shadow = Fade(theme.Shadow);
        Color titleColor = Fade(theme.Ink.C500);
        Color subColor = Fade(theme.Ink.C200);
        Color badgeBg = Fade(OrigamiTheme.WithAlpha(semantic, 38));
        Color iconColor = Fade(semantic);
        string title = toast.Count > 1 ? $"{toast.Title} (x{toast.Count})" : toast.Title;

        ToastType capType = toast.Type;

        // The first card takes up the free space above it, pushing the whole stack to the bottom.
        using (paper.Row($"toast_{i}")
            .Width(ToastWidth).Height(UnitValue.Auto)
            .Margin(UnitValue.Stretch(), 0, i == 0 ? UnitValue.Stretch() : 0, 0)
            .TranslateX(slideX)
            .BackgroundColor(bg)
            .BorderColor(border).BorderWidth(1)
            .Rounded(CardRadius)
            .DropShadow(0, 14, 40, 0, shadow)
            .Layer(ToastLayer)
            .IsNotInteractable()
            .Padding(PadX, PadY).Gap(Gap)
            .Enter())
        {
            using (paper.Box($"toast_ico_{i}")
                .Width(BadgeSize).Height(BadgeSize)
                .Margin(UnitValue.Auto, UnitValue.Stretch())
                .Rounded(BadgeRadius)
                .BackgroundColor(badgeBg)
                .IsNotInteractable()
                .Enter())
            {
                paper.Draw((canvas, rect) => DrawToastGlyph(canvas, rect, capType, iconColor));
            }

            using (paper.Column($"toast_txt_{i}")
                .Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                .Margin(UnitValue.Auto, UnitValue.Stretch())
                .Gap(2)
                .IsNotInteractable()
                .Enter())
            {
                paper.Box($"toast_t_{i}")
                    .Height(metrics.FontSize + 2f)
                    .Text(title, titleFace).TextColor(titleColor)
                    .FontSize(metrics.FontSize)
                    .Alignment(TextAlignment.MiddleLeft)
                    .IsNotInteractable();

                if (hasSub)
                    paper.Box($"toast_m_{i}")
                        .Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                        .Text(toast.Message, font).TextColor(subColor)
                        .FontSize(metrics.FontSizeSmall)
                        .Alignment(TextAlignment.Left)
                        .Wrap(Scribe.TextWrapMode.Wrap)
                        .IsNotInteractable();
            }
        }
    }

    /// <summary>
    /// Render a static, non-interactive <c>.w2toast</c> card inline in the current layout flow
    /// (for showcases / documentation). Unlike <see cref="Show()"/> this does not queue or auto-dismiss.
    /// </summary>
    public static void Preview(Paper paper, string id, string title, ToastType type, string message = "")
    {
        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics metrics = theme.Metrics;
        Scribe.FontFile? font = theme.Font;
        if (font == null) return;
        Scribe.FontFile titleFace = theme.Medium ?? font;

        Color semantic = GetSemantic(type, theme);
        bool hasSub = !string.IsNullOrEmpty(message);

        Color bg = theme.Popover;
        Color border = theme.BorderStrong;
        Color shadow = theme.Shadow;
        Color titleColor = theme.Ink.C500;
        Color subColor = theme.Ink.C200;
        var badgeBg = Color.FromArgb(38, semantic.R, semantic.G, semantic.B);
        Color iconColor = semantic;

        float mainH = metrics.FontSize + 2f;
        float subH = metrics.FontSizeSmall;
        float textH = mainH + (hasSub ? 2f + subH : 0f);
        float contentH = MathF.Max(BadgeSize, textH);
        float toastH = contentH + PadY * 2f;

        using (paper.Row(id)
            .Width(UnitValue.Stretch()).Height(toastH)
            .BackgroundColor(bg)
            .BorderColor(border).BorderWidth(1)
            .Rounded(CardRadius)
            .DropShadow(0, 14, 40, 0, shadow)
            .IsNotInteractable()
            .Padding(PadX, PadY).Gap(Gap)
            .Enter())
        {
            using (paper.Box("ico")
                .Width(BadgeSize).Height(BadgeSize)
                .Margin(0, UnitValue.Stretch())
                .Rounded(BadgeRadius)
                .BackgroundColor(badgeBg)
                .IsNotInteractable()
                .Enter())
            {
                paper.Draw((canvas, rect) => DrawToastGlyph(canvas, rect, type, iconColor));
            }

            using (paper.Column("txt")
                .Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                .Margin(0, UnitValue.Stretch())
                .Gap(2)
                .IsNotInteractable()
                .Enter())
            {
                paper.Box("t")
                    .Height(mainH)
                    .Text(title, titleFace).TextColor(titleColor)
                    .FontSize(metrics.FontSize)
                    .Alignment(TextAlignment.MiddleLeft)
                    .IsNotInteractable();

                if (hasSub)
                    paper.Box("m")
                        .Height(subH)
                        .Text(message, font).TextColor(subColor)
                        .FontSize(metrics.FontSizeSmall)
                        .Alignment(TextAlignment.MiddleLeft)
                        .IsNotInteractable();
            }
        }
    }

    /// <summary>Full-strength semantic colour for a toast type (#4ade80 / #fbbf24 / #fb7185 / #60a5fa).</summary>
    private static Color GetSemantic(ToastType type, OrigamiTheme theme) => type switch
    {
        ToastType.Success => theme.Green.C500,
        ToastType.Warning => theme.Amber.C500,
        ToastType.Error => theme.Red.C500,
        _ => theme.Blue.C500,
    };

    /// <summary>Draw the .tic vector glyph (check / x / info-dot / bang) centred in the badge.</summary>
    private static void DrawToastGlyph(Canvas canvas, Rect rect, ToastType type, Color color)
    {
        float cx = (float)(rect.Min.X + rect.Size.X * 0.5);
        float cy = (float)(rect.Min.Y + rect.Size.Y * 0.5);

        canvas.SaveState();
        canvas.SetStrokeColor(color);
        canvas.SetStrokeWidth(1.9f);
        canvas.SetStrokeCap(EndCapStyle.Round);

        switch (type)
        {
            case ToastType.Success:
                canvas.BeginPath();
                canvas.MoveTo(cx - 3.5f, cy);
                canvas.LineTo(cx - 1f, cy + 2.7f);
                canvas.LineTo(cx + 3.9f, cy - 2.9f);
                canvas.Stroke();
                break;

            case ToastType.Error:
                canvas.BeginPath();
                canvas.MoveTo(cx - 3.3f, cy - 3.3f); canvas.LineTo(cx + 3.3f, cy + 3.3f);
                canvas.MoveTo(cx + 3.3f, cy - 3.3f); canvas.LineTo(cx - 3.3f, cy + 3.3f);
                canvas.Stroke();
                break;

            case ToastType.Warning:                    // "!" — stem then dot
                canvas.BeginPath();
                canvas.MoveTo(cx, cy - 4.2f); canvas.LineTo(cx, cy + 1.2f);
                canvas.Stroke();
                canvas.CircleFilled(cx, cy + 3.9f, 1.3f, color);
                break;

            default:                                   // Info "i" — dot then stem
                canvas.CircleFilled(cx, cy - 3.7f, 1.3f, color);
                canvas.BeginPath();
                canvas.MoveTo(cx, cy - 0.6f); canvas.LineTo(cx, cy + 4.2f);
                canvas.Stroke();
                break;
        }

        canvas.RestoreState();
    }
}
