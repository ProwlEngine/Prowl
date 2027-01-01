// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Color = System.Drawing.Color;

namespace Prowl.OrigamiUI;

/// <summary>Visual style for a tab strip.</summary>
public enum TabsStyle
{
    /// <summary>Flat tabs with an accent underline under the active one (prototype <c>.w2tabs</c>). Default.</summary>
    Underline,
    /// <summary>Rounded pills inside a padded track (prototype <c>.w2tabpills</c>).</summary>
    Pills,
}

/// <summary>
/// A horizontal tab strip. Controlled — the caller owns the selected index and Origami calls
/// the setter on change. Optionally closeable (X per tab) and draggable (for docking hosts).
/// Construct via <c>Origami.Tabs</c>; add tabs with <see cref="Tab(string)"/> overloads; call
/// <see cref="Show"/>.
/// </summary>
public sealed class TabsBuilder
{
    private readonly Paper _paper;
    private readonly string _id;
    private readonly OrigamiTheme _theme;
    private readonly int _selectedIndex;
    private readonly Action<int> _onSelect;

    private OrigamiVariant _variant = OrigamiVariant.Default;
    private TabsStyle _style = TabsStyle.Underline;
    private float _height;
    private UnitValue? _width;

    private Action<int>? _onClose;
    private Action<int, Float2>? _onTabPress;

    private readonly List<TabItem> _items = [];

    internal TabsBuilder(Paper paper, string id, int selectedIndex, Action<int> onSelect, OrigamiTheme theme)
    {
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
        _id = id ?? throw new ArgumentNullException(nameof(id));
        _onSelect = onSelect ?? throw new ArgumentNullException(nameof(onSelect));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _selectedIndex = selectedIndex;
    }

    // ── Style / variant / sizing ──────────────────────────────────────

    public TabsBuilder Variant(OrigamiVariant v) { _variant = v; return this; }
    public TabsBuilder Style(TabsStyle s) { _style = s; return this; }
    public TabsBuilder Underline() { _style = TabsStyle.Underline; return this; }
    public TabsBuilder Pills() { _style = TabsStyle.Pills; return this; }
    public TabsBuilder Height(float h) { _height = MathF.Max(20, h); return this; }
    public TabsBuilder Width(UnitValue w) { _width = w; return this; }

    // ── Tabs ──────────────────────────────────────────────────────────

    public TabsBuilder Tab(string label) { _items.Add(new TabItem(label, null, null, null)); return this; }
    public TabsBuilder Tab(string label, IOrigamiIcon icon) { _items.Add(new TabItem(label, icon, null, null)); return this; }
    public TabsBuilder Tab(string label, IOrigamiIcon? icon, string? badge) { _items.Add(new TabItem(label, icon, null, badge)); return this; }
    public TabsBuilder GlyphTab(string label, string glyph, string? badge = null) { _items.Add(new TabItem(label, null, glyph, badge)); return this; }

    // ── Optional behaviours ───────────────────────────────────────────

    /// <summary>Show a close affordance on each tab; the callback fires with the tab index.</summary>
    public TabsBuilder Closeable(Action<int> onClose) { _onClose = onClose; return this; }

    /// <summary>Fires when a tab is pressed (pointer-down) — docking hosts use this to start a drag-out.</summary>
    public TabsBuilder OnTabPress(Action<int, Float2> onPress) { _onTabPress = onPress; return this; }

    // ── Terminator ─────────────────────────────────────────────────────

    public void Show()
    {
        if (_items.Count == 0) return;
        OrigamiMetrics metrics = _theme.Metrics;
        FontFile? font = _theme.Font;
        bool isDefault = _variant == OrigamiVariant.Default;
        bool isSubtle = _variant == OrigamiVariant.Subtle;
        OrigamiRamp accent = (isDefault || isSubtle) ? _theme.Primary : _theme.Get(_variant);
        float fs = metrics.FontSize;

        if (_style == TabsStyle.Pills)
            ShowPills(fs, accent, font);
        else
            ShowUnderline(fs, accent, font);
    }

    // ── Underline ─────────────────────────────────────────────────────

    private void ShowUnderline(float fs, OrigamiRamp accent, Prowl.Scribe.FontFile? font)
    {
        float th = _height > 0 ? _height : fs + 16f;
        const float PadX = 13f;

        using (_paper.Row(_id).Width(_width ?? UnitValue.Auto).Height(th).Enter())
        {
            HandleKeys();
            _paper.Box("bb").PositionType(PositionType.SelfDirected)
                .Left(0).Top(th - 1).Width(UnitValue.Stretch()).Height(1)
                .IsNotInteractable().BackgroundColor(_theme.Neutral.C200);

            for (int i = 0; i < _items.Count; i++)
                Tab(i, th, PadX, fs, accent, font, pills: false);
        }
    }

    // ── Pills ─────────────────────────────────────────────────────────

    private void ShowPills(float fs, OrigamiRamp accent, Prowl.Scribe.FontFile? font)
    {
        float th = _height > 0 ? _height : fs + 16f;
        const float PadX = 14f;

        using (_paper.Row(_id).Width(_width ?? UnitValue.Auto).Height(th)
            .Rounded(MathF.Min(th * 0.5f, _theme.Metrics.Rounding * 2.5f)).BackgroundColor(_theme.Glass) // glass-in track
            .BorderWidth(1).BorderColor(_theme.Neutral.C200).Padding(3).Enter())
        {
            HandleKeys();
            for (int i = 0; i < _items.Count; i++)
                Tab(i, th - 6f, PadX, fs, accent, font, pills: true);
        }
    }

    /// <summary>Left, Right, Home and End switch tabs while the focus is on the strip.</summary>
    private void HandleKeys()
    {
        if (!KeyNav.FocusWithin(_paper, _paper.CurrentParent)) return;

        if (_paper.IsKeyPressed(PaperKey.Home) || _paper.IsKeyPressed(PaperKey.End)) KeyNav.TakeKeys(_paper);
        int step = KeyNav.Step(_paper, vertical: false, horizontal: true);
        int target = _paper.IsKeyPressed(PaperKey.Home) ? 0
            : _paper.IsKeyPressed(PaperKey.End) ? _items.Count - 1
            : step != 0 ? KeyNav.Next(_selectedIndex, _items.Count, step)
            : _selectedIndex;
        if (target >= 0 && target != _selectedIndex) _onSelect(target);
    }

    // ── Shared tab ────────────────────────────────────────────────────

    private void Tab(int i, float th, float padX, float fs, OrigamiRamp accent, Prowl.Scribe.FontFile? font, bool pills)
    {
        TabItem item = _items[i];
        bool isSelected = i == _selectedIndex;
        bool closeable = _onClose != null;
        float closeSize = closeable ? 15f : 0f;
        float pillR = MathF.Min(th * 0.5f, MathF.Max(0f, _theme.Metrics.Rounding * 2.5f - 3f));

        float badgeW = 0f;
        if (!string.IsNullOrEmpty(item.Badge) && font != null)
            badgeW = 8f + (float)_paper.MeasureText(item.Badge!, fs - 2f, font).X + 14f;

        bool hasIcon = item.Icon != null || !string.IsNullOrEmpty(item.Glyph);
        float labelW = font != null && !string.IsNullOrEmpty(item.Label) ? (float)_paper.MeasureText(item.Label, fs, font).X : 0f;
        float tabW = padX * 2f + (hasIcon ? fs + 7f : 0f) + labelW + badgeW + (closeable ? closeSize + 4f : 0f);

        int idx = i;
        ElementBuilder tabBox = _paper.Box($"{_id}_t{i}")
            .Width(tabW).Height(pills ? UnitValue.Stretch() : th)
            .OnClick(_ => _onSelect(idx))
            .Cursor(PaperCursor.Pointer);
        if (pills) tabBox.Rounded(pillR).MarginLeft(i == 0 ? 0 : 4);
        if (_onTabPress != null)
            tabBox.OnPress(e => { if (e.Button == PaperMouseBtn.Left) _onTabPress(idx, e.PointerPosition); });

        using (tabBox.Enter())
        {
            ElementHandle handle = _paper.CurrentParent;
            bool hovered = _paper.IsParentHovered;
            float hoverT = _paper.AnimateBool(hovered, 0.10f);
            float selT = _paper.AnimateBool(isSelected, 0.15f);

            var snap = new TabSnapshot
            {
                Pills = pills,
                PillR = pillR,
                PadX = padX,
                FontSize = fs,
                HoverT = hoverT,
                SelT = selT,
                Label = item.Label,
                Icon = item.Icon,
                Glyph = item.Glyph,
                Badge = item.Badge,
                CloseInset = closeable ? closeSize + 4f : 0f,
                Theme = _theme,
                Accent = accent,
                Font = font,
            };
            _paper.Draw((canvas, rect) => PaintTab(canvas, rect, in snap));

            if (closeable && (isSelected || hovered))
            {
                Action<int> onClose = _onClose!;
                _paper.Box("x", i)
                    .PositionType(PositionType.SelfDirected)
                    .Position(tabW - closeSize - padX + 4f, (th - closeSize) * 0.5f)
                    .Size(closeSize, closeSize).Rounded(MathF.Min(closeSize * 0.5f, _theme.Metrics.SmallRounding * 2.5f))
                    .Hovered.BackgroundColor(Color.FromArgb(60, _theme.Primary.C500.R, _theme.Primary.C500.G, _theme.Primary.C500.B)).End()
                    // Per-event stop (not blanket .StopEventPropagation()) so closing a tab doesn't
                    // also select it, while the wheel still bubbles to a parent ScrollView.
                    .OnClick(e => { e.StopPropagation(); onClose(idx); })
                    .Cursor(PaperCursor.Pointer)
                    .OnPostLayout((h2, r) => _paper.Draw(ref h2, (canvas, rr) =>
                    {
                        float cx = (float)(rr.Min.X + rr.Size.X / 2), cy = (float)(rr.Min.Y + rr.Size.Y / 2);
                        canvas.SaveState();
                        canvas.SetStrokeColor(_theme.Ink.C400);
                        canvas.SetStrokeWidth(1.2f);
                        canvas.SetStrokeCap(EndCapStyle.Round);
                        canvas.BeginPath();
                        canvas.MoveTo(cx - 3, cy - 3); canvas.LineTo(cx + 3, cy + 3);
                        canvas.MoveTo(cx + 3, cy - 3); canvas.LineTo(cx - 3, cy + 3);
                        canvas.Stroke();
                        canvas.RestoreState();
                    }));
            }
        }
    }

    private struct TabSnapshot
    {
        public bool Pills;
        public float PadX, FontSize, HoverT, SelT, CloseInset, PillR;
        public string Label;
        public IOrigamiIcon? Icon;
        public string? Glyph, Badge;
        public OrigamiTheme Theme;
        public OrigamiRamp Accent;
        public Prowl.Scribe.FontFile? Font;
    }

    private static void PaintTab(Canvas canvas, Rect rect, in TabSnapshot s)
    {
        float x = (float)rect.Min.X, y = (float)rect.Min.Y;
        float w = (float)rect.Size.X, h = (float)rect.Size.Y;
        OrigamiRamp ink = s.Theme.Ink;
        Color acc = s.Accent.C500;

        Color labelCol;
        if (s.Pills)
        {
            // Selected pill: accent fill. Unselected: transparent + hover tint.
            if (s.HoverT > 0.001f && s.SelT < 0.99f)
                canvas.RoundedRectFilled(x, y, w, h, s.PillR, Color.FromArgb((int)(0.12f * 255 * s.HoverT * (1f - s.SelT)), acc.R, acc.G, acc.B));
            if (s.SelT > 0.01f)
                canvas.RoundedRectFilled(x, y, w, h, s.PillR, Color.FromArgb((int)(255 * s.SelT), acc.R, acc.G, acc.B));
            labelCol = OrigamiRamp.LerpColor(OrigamiRamp.LerpColor(ink.C300, ink.C400, s.HoverT), ink.C700, s.SelT);
        }
        else
        {
            labelCol = OrigamiRamp.LerpColor(OrigamiRamp.LerpColor(ink.C300, ink.C400, s.HoverT), ink.C500, s.SelT);
        }

        if (s.Font == null) return;

        // Content row: icon, label, badge — left group, close reserved on the right.
        float iconSize = s.FontSize;
        const float Gap = 7f;
        bool hasIcon = s.Icon != null || !string.IsNullOrEmpty(s.Glyph);
        Float2 labelSize = !string.IsNullOrEmpty(s.Label) ? canvas.MeasureText(s.Label, s.FontSize, s.Font) : new Float2(0, 0);
        float badgeW = 0f, badgeTextW = 0f;
        float bfs = s.FontSize - 2f;
        if (!string.IsNullOrEmpty(s.Badge))
        {
            badgeTextW = (float)canvas.MeasureText(s.Badge!, bfs, s.Font).X;
            badgeW = 8f + badgeTextW + 14f;
        }

        float contentW = (hasIcon ? iconSize + Gap : 0f) + (float)labelSize.X + badgeW;
        float avail = w - s.CloseInset;
        float cx = x + (avail - contentW) * 0.5f;
        if (cx < x + s.PadX) cx = x + s.PadX;
        float cy = y + (h - s.FontSize) * 0.5f;

        if (hasIcon)
        {
            float iy = y + (h - iconSize) * 0.5f;
            if (s.Icon != null) s.Icon.Draw(canvas, new Rect(new Float2(cx, iy), new Float2(cx + iconSize, iy + iconSize)), labelCol);
            else canvas.DrawText(s.Glyph!, cx, iy, labelCol, s.FontSize, s.Font);
            cx += iconSize + Gap;
        }
        if (!string.IsNullOrEmpty(s.Label))
        {
            canvas.DrawText(s.Label, cx, cy, labelCol, s.FontSize, s.Font);
            cx += (float)labelSize.X;
        }
        if (!string.IsNullOrEmpty(s.Badge))
        {
            float bh = bfs + 7f, bw = badgeTextW + 14f;
            float bx = cx + 8f, by = y + (h - bh) * 0.5f;
            canvas.RoundedRectFilled(bx, by, bw, bh, MathF.Min(bh * 0.5f, s.Theme.Metrics.SmallRounding * 3f), Color.FromArgb(45, acc.R, acc.G, acc.B));
            Float2 bts = canvas.MeasureText(s.Badge!, bfs, s.Font);
            canvas.DrawText(s.Badge!, bx + (bw - (float)bts.X) * 0.5f, by + (bh - (float)bts.Y) * 0.5f, s.Accent.C700, bfs, s.Font);
        }
    }
    private readonly record struct TabItem(string Label, IOrigamiIcon? Icon, string? Glyph, string? Badge);
}
