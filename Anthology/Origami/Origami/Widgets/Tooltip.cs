// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Vector;

using Color = System.Drawing.Color;

namespace Prowl.OrigamiUI;

/// <summary>The side of the anchor on which the tooltip prefers to appear.</summary>
public enum TooltipPlacement
{
    Top,
    Bottom,
    Left,
    Right
}

/// <summary>Whether the tooltip follows the cursor or sits beside its hovered element.</summary>
public enum TooltipAnchor
{
    Cursor,
    Element
}

/// <summary>Tooltip presentation. Tooltips flip to the opposite side when needed and stay on screen.</summary>
public sealed class TooltipOptions
{
    public TooltipPlacement Placement { get; set; } = TooltipPlacement.Bottom;
    public TooltipAnchor Anchor { get; set; } = TooltipAnchor.Cursor;
    public bool ShowArrow { get; set; }

    /// <summary>Hover delay in seconds, or null to use <see cref="TooltipSystem.ShowDelay"/>.</summary>
    public float? Delay { get; set; }
}

/// <summary>
/// Describes a tooltip's content. Supports plain text, title + description,
/// icon, shortcut hint, and fully custom draw callbacks.
/// </summary>
public sealed class TooltipContent
{
    public string Text = "";
    public string? Title;
    public string? Icon;
    public string? Shortcut;
    public Action<Paper>? CustomDraw;
    /// <summary>The widest the bubble gets, padding included.</summary>
    public float MaxWidth = 320f;
    /// <summary>The narrowest the bubble gets, for custom content that needs room the title does not give it.</summary>
    public float MinWidth;
    public TooltipOptions? Options;

    public TooltipContent() { }
    public TooltipContent(string text) => Text = text;

    /// <summary>Whether there is nothing to show.</summary>
    internal static bool IsNullOrEmpty(TooltipContent? content) => content == null
        || (string.IsNullOrEmpty(content.Title) && string.IsNullOrEmpty(content.Text) && string.IsNullOrEmpty(content.Icon)
            && string.IsNullOrEmpty(content.Shortcut) && content.CustomDraw == null);
}

/// <summary>
/// Static tooltip system for Origami. One tooltip visible at a time.
/// Hover delay, smart positioning, rich content support.
/// Call <see cref="Draw"/> once per frame at the end of your UI pass.
/// </summary>
public static class TooltipSystem
{
    private static TooltipContent? s_pending;
    private static int s_activeElementId;
    private static float s_hoverTime;
    private static float s_showDelay = SystemInformation.ToolTipDelay;
    private static float s_lastDeltaTime;

    public static float ShowDelay { get => s_showDelay; set => s_showDelay = MathF.Max(0f, value); }

    // The claim made this frame. An element and its parent can both be hovered and both have a
    // tooltip, and the deeper one is the one the pointer is really on, so it wins.
    private static TooltipContent? s_claim;
    private static int s_claimId;
    private static int s_claimDepth = -1;
    private static Paper? s_claimOwner;
    private static Paper? s_anchorOwner;

    public static void Hover(int elementId, TooltipContent content) => Hover(elementId, content, 0);

    /// <summary>
    /// Asks to show a tooltip for an element this frame. A deeper element outranks a shallower one. Empty content is ignored.
    /// </summary>
    public static void Hover(int elementId, TooltipContent content, int depth)
    {
        if (depth < s_claimDepth || TooltipContent.IsNullOrEmpty(content))
            return;

        s_claim = content;
        s_claimId = elementId;
        s_claimDepth = depth;
        s_claimOwner = null;
    }

    public static void Hover(int elementId, string text)
    {
        if (!string.IsNullOrEmpty(text))
            Hover(elementId, new TooltipContent(text));
    }

    /// <summary>
    /// Asks to show a tooltip for an element, ranked by how deep it sits in the tree. Empty content is ignored.
    /// </summary>
    public static void Hover(ElementHandle element, TooltipContent content)
    {
        if (TooltipContent.IsNullOrEmpty(content))
            return;

        int depth = Depth(element);
        if (depth < s_claimDepth)
            return;

        Hover(element.Data.ID, content, depth);
        s_claimOwner = element.Owner;
    }

    public static void Hover(ElementHandle element, string text)
    {
        if (!string.IsNullOrEmpty(text))
            Hover(element, new TooltipContent(text));
    }

    internal static int Depth(ElementHandle handle)
    {
        int depth = 0;
        for (ElementHandle h = handle.GetParentHandle(); h.IsValid; h = h.GetParentHandle())
            depth++;

        return depth;
    }

    /// <summary>
    /// Settles the frame's claims into the tooltip to show. Only the winner counts toward the hover
    /// delay; before this, every claimant reset it in turn and nested tooltips never appeared.
    /// </summary>
    private static void TakeClaim()
    {
        if (s_claim != null)
        {
            if (s_activeElementId == s_claimId)
            {
                s_hoverTime += s_lastDeltaTime;
            }
            else
            {
                s_activeElementId = s_claimId;
                s_hoverTime = 0;
            }
        }

        s_pending = s_claim;
        s_anchorOwner = s_claimOwner;
        s_claim = null;
        s_claimOwner = null;
        s_claimDepth = -1;
    }

    public static void Draw(Paper paper)
    {
        s_lastDeltaTime = paper.DeltaTime;
        TakeClaim();

        if (s_pending == null)
        {
            s_activeElementId = 0;
            s_hoverTime = 0;
            return;
        }

        if (s_hoverTime < MathF.Max(0f, s_pending.Options?.Delay ?? s_showDelay))
        {
            s_pending = null;
            return;
        }

        OrigamiTheme theme = Origami.Current;
        Scribe.FontFile? font = theme.Font;
        if (font == null)
        {
            s_pending = null;
            return;
        }

        TooltipContent content = s_pending;
        s_pending = null;

        OrigamiRamp ink = theme.Ink;
        OrigamiMetrics m = theme.Metrics;
        float fontSize = m.FontSize - 1;        // ~11.5px
        float titleFontSize = m.FontSize;

        bool hasTitle = !string.IsNullOrEmpty(content.Title);
        bool hasIcon = !string.IsNullOrEmpty(content.Icon);
        bool hasShortcut = !string.IsNullOrEmpty(content.Shortcut);
        bool hasText = !string.IsNullOrEmpty(content.Text);

        // .w2tip padding: 6px 11px
        const float PadX = 11f;
        const float PadY = 6f;

        // Estimate width - cap at MaxWidth so long text wraps instead of stretching
        float textW = 0;
        if (hasTitle)
            textW = MathF.Max(textW, (float)paper.MeasureText(content.Title!, titleFontSize, font).X);
        if (hasText)
            textW = MathF.Max(textW, (float)paper.MeasureText(content.Text, fontSize, font).X);
        if (hasShortcut)
            textW += (float)paper.MeasureText(content.Shortcut!, fontSize, font).X + m.PaddingLarge;

        float naturalW = textW + PadX * 2 + (hasIcon ? m.HeaderHeight : 0f);
        float tooltipW = MathF.Min(content.MaxWidth, MathF.Max(content.MinWidth, naturalW));
        if (tooltipW < 40)
            tooltipW = 40;

        bool needsWrap = naturalW > content.MaxWidth;

        TooltipOptions? options = content.Options;
        bool useElementAnchor = options?.Anchor == TooltipAnchor.Element && s_anchorOwner == paper;
        int anchorId = s_activeElementId;
        Float2 pos = paper.PointerPos;
        Rect cursorAnchor = new Rect(pos.X, pos.Y, pos.X, pos.Y);
        TooltipPlacement placement = options?.Placement ?? TooltipPlacement.Bottom;
        // Limit width to the window too, including tooltips whose minimum width is very large.
        tooltipW = MathF.Min(tooltipW, MathF.Max(1f, paper.ScreenRect.Size.X - 8f));
        needsWrap |= naturalW > tooltipW;
        Color bgColor = theme.TooltipBackground;

        using (paper.Column("tt_root")
            .PositionType(PositionType.SelfDirected)
            .Position(0, 0)
            .Width(tooltipW).Height(UnitValue.Auto)
            .BackgroundColor(bgColor)
            .Rounded(m.ContainerRounding)
            .DropShadow(0, 6, 20, 0, Color.FromArgb(128, 0, 0, 0))
            .Padding(PadX, PadY)
            .Gap(m.SpacingSmall)
            .Layer(Layer.Topmost + 1000)
            .IsNotInteractable()
            .OnPostLayout((handle, rect) =>
            {
                // Hover claims come from the previous frame. Resolve the stable ID against this
                // frame's tree after layout so moving or resized elements keep their tooltip attached.
                ElementHandle anchorElement = useElementAnchor ? paper.FindElementByID(anchorId) : default;
                bool elementAnchor = anchorElement.IsValid;
                Rect anchor = elementAnchor ? anchorElement.Data.LayoutRect : cursorAnchor;

                // Use the measured height so wrapping and custom content position correctly
                // on the first visible frame, including when the preferred side must flip.
                Rect placed = PositionTooltip(anchor, rect.Size, paper.ScreenRect, placement,
                    elementAnchor, options?.ShowArrow == true);
                MoveTooltip(handle, placed.Min - rect.Min);
                if (options?.ShowArrow == true)
                    paper.Draw(ref handle, (canvas, r) => DrawArrow(canvas, r, anchor, bgColor, m.ContainerRounding));
            })
            .Enter())
        {
            if (hasTitle || hasIcon)
            {
                using (paper.Row("tt_hdr").Height(UnitValue.Auto).Gap(m.Spacing)
                    .MarginBottom(hasTitle && hasText ? fontSize * 0.3f : 0f).Enter())
                {
                    if (hasIcon)
                        paper.Box("tt_ico").Width(m.IconWidth).Height(18)
                            .Text(content.Icon!, font).TextColor(ink.C300)
                            .FontSize(fontSize).Alignment(TextAlignment.MiddleCenter);

                    if (hasTitle)
                    {
                        // Titles wrap like the text below them. Long file names would otherwise run out of the bubble.
                        ElementBuilder titleBox = paper.Box("tt_title").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                            .Text(content.Title!, font).TextColor(ink.C500)
                            .FontSize(titleFontSize).Alignment(TextAlignment.MiddleLeft);
                        if (needsWrap)
                            titleBox.Wrap(Scribe.TextWrapMode.Wrap);
                    }

                    if (hasShortcut)
                        paper.Box("tt_sc").Width(UnitValue.Auto).Height(UnitValue.Auto)
                            .Text(content.Shortcut!, font).TextColor(ink.C300)
                            .FontSize(fontSize - 1).Alignment(TextAlignment.MiddleRight);
                }
            }

            if (hasText)
            {
                ElementBuilder textBox = paper.Box("tt_text").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                    .Text(content.Text, font)
                    .TextColor(hasTitle ? ink.C300 : ink.C500)
                    .FontSize(fontSize).Alignment(TextAlignment.Left);
                if (needsWrap)
                    textBox.Wrap(Scribe.TextWrapMode.Wrap);
            }

            if (hasShortcut && !hasTitle && !hasIcon)
                paper.Box("tt_sc2").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                    .Text(content.Shortcut!, font).TextColor(ink.C300)
                    .FontSize(fontSize - 1).Alignment(TextAlignment.MiddleRight);

            content.CustomDraw?.Invoke(paper);
        }
    }

    /// <summary>
    /// Places the bubble beside its anchor, flips to the opposite side if it fits better,
    /// and clamps the result to the screen with a 4px margin.
    /// </summary>
    internal static Rect PositionTooltip(Rect anchor, Float2 size, Rect screen, TooltipPlacement placement,
        bool elementAnchor, bool showArrow = false)
    {
        Float2 center = (anchor.Min + anchor.Max) * 0.5f;
        bool centered = elementAnchor || showArrow;
        float gapX = elementAnchor ? 10f : 14f;
        float gapY = elementAnchor ? 10f : 18f;

        // Cursor tooltips keep the usual 14px/18px offset unless an arrow needs to face the anchor.
        Float2 Position(TooltipPlacement side) => side switch
        {
            TooltipPlacement.Top => new Float2(centered ? center.X - size.X / 2 : center.X + 14, anchor.Min.Y - gapY - size.Y),
            TooltipPlacement.Left => new Float2(anchor.Min.X - gapX - size.X, centered ? center.Y - size.Y / 2 : center.Y + 18),
            TooltipPlacement.Right => new Float2(anchor.Max.X + gapX, centered ? center.Y - size.Y / 2 : center.Y + 18),
            _ => new Float2(centered ? center.X - size.X / 2 : center.X + 14, anchor.Max.Y + gapY)
        };

        TooltipPlacement opposite = placement switch
        {
            TooltipPlacement.Top => TooltipPlacement.Bottom,
            TooltipPlacement.Left => TooltipPlacement.Right,
            TooltipPlacement.Right => TooltipPlacement.Left,
            _ => TooltipPlacement.Top
        };

        float minX = screen.Min.X + 4;
        float minY = screen.Min.Y + 4;
        float maxX = screen.Max.X - 4;
        float maxY = screen.Max.Y - 4;

        // Compare overflow along the placement axis before clamping to the screen.
        float Overflow(Float2 p) => placement == TooltipPlacement.Left || placement == TooltipPlacement.Right
            ? MathF.Max(0, minX - p.X) + MathF.Max(0, p.X + size.X - maxX)
            : MathF.Max(0, minY - p.Y) + MathF.Max(0, p.Y + size.Y - maxY);

        Float2 position = Position(placement);
        Float2 flipped = Position(opposite);
        if (Overflow(flipped) < Overflow(position))
            position = flipped;

        // Clamp to screen, including viewports too small to contain the entire bubble.
        position.X = Math.Clamp(position.X, minX, MathF.Max(minX, maxX - size.X));
        position.Y = Math.Clamp(position.Y, minY, MathF.Max(minY, maxY - size.Y));
        return new Rect(position.X, position.Y, position.X + size.X, position.Y + size.Y);
    }

    private static void MoveTooltip(ElementHandle handle, Float2 delta)
    {
        // Post-layout positioning must move the bubble's content along with its background.
        handle.Data.X += delta.X;
        handle.Data.Y += delta.Y;
        foreach (int child in handle.Data.ChildIndices)
            MoveTooltip(new ElementHandle(handle.Owner, child), delta);
    }

    /// <summary>
    /// Draws the little 8px arrow (a square rotated 45 degrees) on the bubble edge facing
    /// the anchor. It follows the bubble when placement flips and stays clear of rounded corners.
    /// </summary>
    private static void DrawArrow(Canvas canvas, Rect rect, Rect anchor, Color color, float rounding)
    {
        const float HalfOffset = 5.6f;   // Half-diagonal of an 8px square rotated 45 degrees.
        Float2 target = (anchor.Min + anchor.Max) * 0.5f;
        bool vertical = target.Y < rect.Min.Y || target.Y > rect.Max.Y;
        if (!vertical && target.X >= rect.Min.X && target.X <= rect.Max.X)
            return;

        float length = vertical ? rect.Size.X : rect.Size.Y;
        float inset = MathF.Min(MathF.Max(0f, rounding) + HalfOffset, length / 2f);
        float ax = vertical ? Math.Clamp(target.X, rect.Min.X + inset, rect.Max.X - inset)
            : target.X < rect.Min.X ? rect.Min.X : rect.Max.X;
        float ay = vertical ? target.Y < rect.Min.Y ? rect.Min.Y : rect.Max.Y
            : Math.Clamp(target.Y, rect.Min.Y + inset, rect.Max.Y - inset);

        canvas.SaveState();
        canvas.BeginPath();
        canvas.MoveTo(ax, ay - HalfOffset);
        canvas.LineTo(ax + HalfOffset, ay);
        canvas.LineTo(ax, ay + HalfOffset);
        canvas.LineTo(ax - HalfOffset, ay);
        canvas.ClosePath();
        canvas.SetFillColor(color);
        canvas.Fill();
        canvas.RestoreState();
    }
}

/// <summary>
/// Extension methods to attach tooltips to any Paper ElementBuilder.
/// </summary>
public static class TooltipExtensions
{
    /// <summary>Shows text while the element is hovered. Does nothing if the text is empty.</summary>
    public static ElementBuilder Tooltip(this ElementBuilder builder, string text, TooltipOptions? options = null)
        => string.IsNullOrEmpty(text) ? builder : builder.Tooltip(new TooltipContent(text) { Options = options });

    /// <summary>Shows a title and description while the element is hovered. Does nothing if both are empty.</summary>
    public static ElementBuilder Tooltip(this ElementBuilder builder, string title, string description, TooltipOptions? options = null)
        => string.IsNullOrEmpty(title) && string.IsNullOrEmpty(description) ? builder
            : builder.Tooltip(new TooltipContent { Title = title, Text = description, Options = options });

    /// <summary>Shows a tooltip while the element is hovered. Does nothing if the content is empty.</summary>
    public static ElementBuilder Tooltip(this ElementBuilder builder, TooltipContent content)
    {
        if (TooltipContent.IsNullOrEmpty(content)) return builder;

        builder.OnHover(content, (captured, e) => TooltipSystem.Hover(e.Source, captured));
        return builder;
    }

    /// <summary>
    /// Sets a tooltip that only appears if the element text is truncated OR if a description is provided.
    /// </summary>
    /// <param name="builder">The label whose text may be truncated.</param>
    /// <param name="label">The label; <c>null</c> for none. </param>
    /// <param name="description">Text shown whether or not the label is truncated; <c>null</c> for none.</param>
    /// <param name="options">Optional tooltip styling and timing.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static ElementBuilder TooltipIfTruncated(this ElementBuilder builder, string? label,
        string? description = null, TooltipOptions? options = null)
    {
        bool hasLabel = !string.IsNullOrEmpty(label);
        bool hasDescription = !string.IsNullOrEmpty(description);

        // Label and description: the label titles the description.
        if (hasDescription)
            return builder.Tooltip(new TooltipContent { Title = hasLabel ? label : null, Text = description!, Options = options });

        // Label alone: shown as plain text, only while it is cut short.
        if (hasLabel && builder.WasTextTruncated)
            return builder.Tooltip(new TooltipContent(label!) { Options = options });

        return builder;
    }
}
