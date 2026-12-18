// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;

using Color = System.Drawing.Color;

namespace Prowl.OrigamiUI;

/// <summary>
/// Fluent builder for an Origami text field. One builder covers the common variations:
/// plain text, search, password, multi-line, with optional autocomplete.
/// </summary>
/// <remarks>
/// <para>Visual structure: an outer focusable row carries the border and background; inside,
/// optional leading slot, the editable text element (hooked to the row so focus / hover
/// inherit), and optional trailing slot (clear, password-eye, custom). Below the row,
/// helper or error text renders only when configured.</para>
/// <para>The text element is always Paper's <c>TextField</c> (single-line) or <c>TextArea</c>
/// (multi-line). Origami adds chrome, slot management, validation, and autocomplete on top.</para>
/// </remarks>
public sealed class TextFieldBuilder
{
    private readonly Paper _paper;
    private readonly string _id;
    private readonly OrigamiTheme _theme;
    private readonly string _value;
    private readonly Action<string> _setter;

    private OrigamiVariant _variant = OrigamiVariant.Default;
    private UnitValue _width = UnitValue.Stretch();
    private float _height = 24f;
    private bool _readOnly;
    private int _maxLength;
    private string _placeholder = "";
    private bool _selectAllOnFocus;
    private bool _mono;
    private string? _suffixText;
    private Action? _trailingContent;
    private Action<float>? _prefixDrag;
    private Action? _prefixDragStart, _prefixDragEnd;
    private bool _prefixDragSquare;
    private float _prefixPadL = 10f, _prefixPadR = 4f;

    // Slots
    private string? _leadingIconGlyph;
    private Action? _leadingIconClick;
    private string? _trailingIconGlyph;
    private Action? _trailingIconClick;
    private bool _showClearButton;
    private string? _prefixText;
    private Color? _prefixColor;

    // Modes
    private bool _isSearch;
    private bool _isPassword;
    private char _passwordMask = '●'; // ●
    private bool _multiLine;
    private int _multiLineRows = 4;

    // Behaviour
    private bool _submitOnEnter;
    private bool _commitOnEnter;
    private Action? _onEditEnd;
    private bool _autoFocus;

    // Filtering
    private Func<char, string, bool>? _charFilter;

    // Validation / helper
    private string? _error;
    private string? _helperText;
    private Func<string, (bool ok, string? message)>? _validator;

    // AutoComplete
    private IReadOnlyList<string>? _acItems;
    private Func<string, string, bool>? _acFilter;
    private Action<string>? _acOnPick;
    private int _acMax = 8;

    // Element-storage keys for the deferred "force-update next frame" channel. Populated by
    // ApplyPick / clear-button click; drained at the top of the next frame's render.
    private const string KeyForcePending = "force_pending";
    private const string KeyForceValue = "force_value";

    internal TextFieldBuilder(Paper paper, string id, string value, Action<string> setter, OrigamiTheme theme)
    {
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
        _id = id ?? throw new ArgumentNullException(nameof(id));
        _setter = setter ?? throw new ArgumentNullException(nameof(setter));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _value = value ?? string.Empty;
        _height = _theme.Metrics.RowHeight;
    }

    // ── Variant ────────────────────────────────────────────────────────

    public TextFieldBuilder Variant(OrigamiVariant variant) { _variant = variant; return this; }
    public TextFieldBuilder Primary() => Variant(OrigamiVariant.Primary);
    public TextFieldBuilder Success() => Variant(OrigamiVariant.Success);
    public TextFieldBuilder Warning() => Variant(OrigamiVariant.Warning);
    public TextFieldBuilder Danger() => Variant(OrigamiVariant.Danger);
    public TextFieldBuilder Info() => Variant(OrigamiVariant.Info);
    public TextFieldBuilder Subtle() => Variant(OrigamiVariant.Subtle);

    // ── Sizing ─────────────────────────────────────────────────────────

    public TextFieldBuilder Width(UnitValue width) { _width = width; return this; }
    public TextFieldBuilder Height(float height) { _height = MathF.Max(20, height); return this; }

    // ── Behaviour ──────────────────────────────────────────────────────

    public TextFieldBuilder ReadOnly(bool readOnly = true) { _readOnly = readOnly; return this; }
    public TextFieldBuilder MaxLength(int maxLength) { _maxLength = Math.Max(0, maxLength); return this; }
    public TextFieldBuilder Placeholder(string text) { _placeholder = text ?? string.Empty; return this; }
    public TextFieldBuilder SelectAllOnFocus(bool select = true) { _selectAllOnFocus = select; return this; }
    /// <summary>When true, pressing Enter in a single-line field commits the value and defocuses.</summary>
    public TextFieldBuilder SubmitOnEnter(bool submit = true) { _submitOnEnter = submit; return this; }
    /// <summary>Focus the field on the first frame it appears, and again each time it reappears after not being drawn.</summary>
    public TextFieldBuilder AutoFocus(bool autoFocus = true) { _autoFocus = autoFocus; return this; }
    /// <summary>
    /// Runs the setter once when an edit is finished instead of on every keystroke: on Enter (single-line), when the
    /// focus moves elsewhere, or when the field stops being drawn. Escape drops the edit. Suits names and any value
    /// that is costly or undoable to apply.
    /// </summary>
    public TextFieldBuilder CommitOnEnter(bool commit = true) { _commitOnEnter = commit; return this; }
    /// <summary>Runs when the field loses focus, which Enter also causes in a single-line field.</summary>
    public TextFieldBuilder OnEditEnd(Action onEditEnd) { _onEditEnd = onEditEnd; return this; }

    // ── Modes ──────────────────────────────────────────────────────────

    /// <summary>Render as a search field: leading magnifier, default "Search..." placeholder, clear button.</summary>
    public TextFieldBuilder Search(string placeholder = "Search...")
    {
        _isSearch = true;
        if (string.IsNullOrEmpty(_placeholder)) _placeholder = placeholder;
        _showClearButton = true;
        return this;
    }

    /// <summary>Mask the value with <paramref name="maskChar"/>. Adds a show/hide eye toggle on the right.</summary>
    public TextFieldBuilder Password(char maskChar = '●')
    {
        _isPassword = true;
        _passwordMask = maskChar;
        return this;
    }

    /// <summary>Render as a multi-line text area. Height is computed from <paramref name="rows"/>.</summary>
    public TextFieldBuilder MultiLine(int rows = 4)
    {
        _multiLine = true;
        _multiLineRows = Math.Max(2, rows);
        return this;
    }

    // ── Slots ──────────────────────────────────────────────────────────

    /// <summary>Glyph to show at the left of the input. If <paramref name="onClick"/> is set the icon is clickable.</summary>
    public TextFieldBuilder LeadingIcon(string glyph, Action? onClick = null)
    {
        _leadingIconGlyph = glyph;
        _leadingIconClick = onClick;
        return this;
    }

    /// <summary>Glyph to show at the right of the input.</summary>
    public TextFieldBuilder TrailingIcon(string glyph, Action? onClick = null)
    {
        _trailingIconGlyph = glyph;
        _trailingIconClick = onClick;
        return this;
    }

    /// <summary>Show a small "X" clear button on the right while the value is non-empty.</summary>
    public TextFieldBuilder ClearButton(bool enabled = true) { _showClearButton = enabled; return this; }

    /// <summary>
    /// Show a small colored label badge inside the field, before the text input.
    /// Useful for channel labels like "X", "Y", "Z" in vector fields or "H", "S", "V" in color fields.
    /// </summary>
    public TextFieldBuilder Prefix(string text, Color color) { _prefixText = text; _prefixColor = color; return this; }

    /// <summary>Small muted mono suffix inside the field, after the input (e.g. "kg", "%", "px").</summary>
    public TextFieldBuilder Suffix(string text) { _suffixText = text; return this; }

    /// <summary>Render the input text in the theme's monospace face (for value/code fields).</summary>
    public TextFieldBuilder Mono(bool mono = true) { _mono = mono; return this; }

    /// <summary>Render caller content in the trailing slot (e.g. a numeric stepper).</summary>
    public TextFieldBuilder TrailingContent(Action render) { _trailingContent = render; return this; }

    /// <summary>
    /// Make the <see cref="Prefix"/> label a horizontal drag handle; <paramref name="onDelta"/> gets the
    /// pixel delta X each frame, bracketed by <paramref name="onStart"/>/<paramref name="onEnd"/>.
    /// <paramref name="square"/> gives the handle a full-height square grab area. A read-only field
    /// keeps the handle's layout but takes no drag.
    /// </summary>
    public TextFieldBuilder PrefixDrag(Action<float> onDelta, Action? onStart = null, Action? onEnd = null, bool square = true)
    {
        _prefixDrag = onDelta;
        _prefixDragStart = onStart;
        _prefixDragEnd = onEnd;
        _prefixDragSquare = square;
        return this;
    }

    /// <summary>Make the <see cref="Prefix"/> label a horizontal drag handle; <paramref name="onDelta"/> gets the pixel delta X each frame.</summary>
    public TextFieldBuilder PrefixDrag(Action<float> onDelta) => PrefixDrag(onDelta, null, null, true);

    /// <summary>Left/right padding around the <see cref="Prefix"/> label (default 10/4). Use tight values for vector axis tags.</summary>
    public TextFieldBuilder PrefixPad(float left, float right) { _prefixPadL = left; _prefixPadR = right; return this; }

    // ── Filtering ──────────────────────────────────────────────────────

    public TextFieldBuilder CharFilter(Func<char, string, bool> filter) { _charFilter = filter; return this; }

    /// <summary>Allow only digits and an optional leading <c>-</c>.</summary>
    public TextFieldBuilder IntFilter() => CharFilter(static (c, cur) =>
        char.IsDigit(c) || (c == '-' && !cur.Contains('-')));

    /// <summary>Allow digits, single decimal point, optional leading <c>-</c>, and exponent <c>e/E</c>.</summary>
    public TextFieldBuilder FloatFilter() => CharFilter(static (c, cur) =>
    {
        if (char.IsDigit(c)) return true;
        if (c == '-' && (cur.Length == 0 || cur.EndsWith('e') || cur.EndsWith('E'))) return true;
        if ((c == '.' || c == ',') && !cur.Contains('.') && !cur.Contains(',')) return true;
        if ((c == 'e' || c == 'E') && cur.Length > 0 && !cur.Contains('e') && !cur.Contains('E')) return true;
        return false;
    });

    /// <summary>Allow ASCII letters and digits only.</summary>
    public TextFieldBuilder AlphaNumeric() => CharFilter(static (c, _) => char.IsLetterOrDigit(c));

    /// <summary>Reject space characters.</summary>
    public TextFieldBuilder NoSpaces() => CharFilter(static (c, _) => c != ' ');

    // ── Validation / helper ────────────────────────────────────────────

    /// <summary>Force an error state with a message under the field. Overrides any validator output.</summary>
    public TextFieldBuilder Error(string? message) { _error = message; return this; }

    /// <summary>Muted hint shown under the field when no error is active.</summary>
    public TextFieldBuilder HelperText(string? text) { _helperText = text; return this; }

    /// <summary>
    /// Validator returning <c>(ok, message)</c>. Runs every frame on the current value;
    /// when <c>ok</c> is false the field renders in the error state with the message.
    /// </summary>
    public TextFieldBuilder Validator(Func<string, (bool ok, string? message)> validator)
    {
        _validator = validator;
        return this;
    }

    // ── AutoComplete ───────────────────────────────────────────────────

    /// <summary>
    /// Show a popover of suggestions filtered by the current value. Picking a suggestion
    /// (click or Enter) replaces the value and closes the popover. Default filter is
    /// case-insensitive substring; override with <see cref="AutoCompleteFilter"/>.
    /// </summary>
    public TextFieldBuilder AutoComplete(IReadOnlyList<string> items, Action<string>? onPick = null, int max = 8)
    {
        _acItems = items;
        _acOnPick = onPick;
        _acMax = Math.Max(1, max);
        return this;
    }

    /// <summary>Custom autocomplete filter — <c>(item, currentValue) => bool</c>.</summary>
    public TextFieldBuilder AutoCompleteFilter(Func<string, string, bool> filter) { _acFilter = filter; return this; }

    // ── Terminator ─────────────────────────────────────────────────────

    public void Show()
    {
        if (Origami.IsReadOnly) _readOnly = true;
        OrigamiRamp ramp = _theme.Get(_variant);
        OrigamiRamp ink = _theme.Ink;
        Scribe.FontFile? font = _theme.Font;
        if (font == null) return;
        OrigamiIcons icons = _theme.Icons;
        bool subtle = _variant == OrigamiVariant.Subtle;

        // Validation runs every frame on the present value; explicit Error() overrides.
        string? errorMsg = _error;
        if (errorMsg == null && _validator != null)
        {
            (bool ok, string? msg) = _validator(_value);
            if (!ok) errorMsg = msg ?? "Invalid";
        }
        bool hasError = !string.IsNullOrEmpty(errorMsg);

        // Nebula .w2field: glass-in fill, bd-soft border; focus goes accent; error goes red.
        Color glassIn = _theme.Glass;
        Color bdSoft = _theme.BorderSoft;
        Color bgColor = subtle ? Color.Transparent
                                   : (_variant == OrigamiVariant.Default ? glassIn : ramp.C200);
        Color idleBorder = hasError ? _theme.Red.C500
                          : subtle ? Color.Transparent
                                      : (_variant == OrigamiVariant.Default ? bdSoft : ramp.C400);
        Color focusBorder = hasError ? _theme.Red.C500
                          : (_variant == OrigamiVariant.Default ? _theme.FocusBorder : ramp.C500);

        // Total widget height = field row + helper line (when present).
        float helperH = (hasError || !string.IsNullOrEmpty(_helperText)) ? 16f : 0f;
        float fieldH = _multiLine ? ComputeMultiLineHeight((_mono && !_isSearch) ? (_theme.Mono ?? font) : font) : _height;

        using (_paper.Column(_id).Width(_width).Height(fieldH + helperH).Enter())
        {
            ElementHandle rowHandle = default;

            // ── Field row (border, slots, text element) ────────────────
            // Soft accent glow on focus (not a hard ring).
            Color glowColor = hasError ? Color.FromArgb(130, _theme.Red.C500) : _theme.FocusGlow;
            ElementBuilder rowBuilder = _paper.Row("row")
                .Width(UnitValue.Stretch()).Height(fieldH)
                .BackgroundColor(bgColor)
                .BorderColor(idleBorder).BorderWidth(1)
                .Focused.BorderColor(focusBorder).Glow(0, 0, 10, 1, glowColor).End()
                .Rounded(_theme.Metrics.Rounding)
                .TabIndex(0);
            if (_commitOnEnter || _onEditEnd != null)
            {
                bool commit = _commitOnEnter;
                Action? onEditEnd = _onEditEnd;
                rowBuilder.OnFocusChange(e =>
                {
                    if (e.IsFocused) return;
                    if (commit) TextFieldCommits.Commit(e.Source.Data.ID);
                    onEditEnd?.Invoke();
                });
            }

            using (rowBuilder.Enter())
            {
                rowHandle = _paper.CurrentParent;
                int commitKey = rowHandle.Data.ID;
                if (_commitOnEnter) TextFieldCommits.Seen(commitKey, _setter);
                if (_paper.IsElementFocused(commitKey)) TextFieldCommits.SeenFocused();

                // Leading slot ─────────────────────────────────────────
                if (_isSearch)
                {
                    DrawVecIcon($"{_id}_lead", "search", ink.C300, leftPad: 10, rightPad: 4, click: null, fieldH);
                }
                else if (!string.IsNullOrEmpty(_leadingIconGlyph))
                {
                    DrawIcon($"{_id}_lead", _leadingIconGlyph!, ink.C400, leftPad: 8, rightPad: 4, click: _leadingIconClick, font);
                }

                // Prefix (.pre) ────────────────────────────────────────
                // Simple padded colored label before the input (channel tag / draggable label).
                if (!string.IsNullOrEmpty(_prefixText))
                {
                    ElementBuilder pfx = _paper.Box("pfx")
                        .Height(fieldH).Width(UnitValue.Auto)
                        .Text(_prefixText!, font)
                        .TextColor(_prefixColor ?? ink.C200)
                        .Alignment(TextAlignment.MiddleCenter);
                    if (_prefixDrag != null)
                    {
                        // Padded rather than margined so the whole tag (not just its glyph) takes the
                        // drag. Laid out the same when read-only so the field never reflows.
                        pfx.MarginRight(2) // gap before the value
                           .FontSize(_theme.Metrics.FontSize);
                        // A square handle centres its tag, so it pads evenly; the side pads would
                        // push the glyph off-centre.
                        if (_prefixDragSquare)
                        {
                            float pad = MathF.Min(_prefixPadL, _prefixPadR);
                            pfx.MinWidth(fieldH).Padding(pad, 0);
                        }
                        else pfx.Padding(_prefixPadL, _prefixPadR, 0, 0);
                        if (_readOnly) pfx.IsNotInteractable();
                        else
                        {
                            float r = MathF.Max(0f, _theme.Metrics.Rounding - 1f);
                            Action<float> d = _prefixDrag;
                            Action? start = _prefixDragStart;
                            Action? end = _prefixDragEnd;
                            pfx.Rounded(r, 0f, 0f, r)
                               .Hovered.BackgroundColor(_theme.Hover).End()
                               .OnDragStart(_ => start?.Invoke())
                               // Wrap the pointer so scrubbing never runs out of screen; PointerDelta
                               // stays continuous across the wrap, so the maths here is unchanged.
                               .OnDragging(_ =>
                               {
                                   _paper.WrapPointer();
                                   d((float)_paper.PointerDelta.X);
                               })
                               .OnDragEnd(_ => end?.Invoke())
                               .Cursor(PaperCursor.ResizeHorizontal);
                        }
                    }
                    else pfx.Margin(_prefixPadL, _prefixPadR, 0, 0).FontSize(_theme.Metrics.FontSize - 1).IsNotInteractable();
                }

                // The edit element ─────────────────────────────────────
                ElementBuilder.TextInputSettings settings = ElementBuilder.TextInputSettings.Default;
                settings.Font = (_mono && !_isSearch) ? (_theme.Mono ?? font) : font;
                settings.TextColor = ink.C500;
                settings.PlaceholderColor = ink.C300;
                settings.Placeholder = _placeholder;
                settings.ReadOnly = _readOnly;
                settings.MaxLength = _maxLength;
                settings.SelectAllOnFocus = _selectAllOnFocus;
                settings.CharFilter = _charFilter;
                if (_multiLine) settings.DoWrap = true;

                bool pwShow = _paper.GetElementStorage(rowHandle, "pwShow", false);
                if (_isPassword && !pwShow)
                    settings.MaskChar = _passwordMask;

                // Drain any pending programmatic value push (autocomplete pick, clear-button,
                // future Validator rewrites). Paper applies this even when the field is focused;
                // we don't otherwise sync from external while focused, because filters /
                // formatters can round-trip in-progress chars (e.g. "0." > 0 > "0") and the
                // string compare would fire spurious select-alls.
                bool forcePending = _paper.GetElementStorage(rowHandle, KeyForcePending, false);
                if (forcePending)
                {
                    settings.ForceValue = _paper.GetElementStorage(rowHandle, KeyForceValue, _value);
                    settings.ForceSelectAll = true;
                    _paper.SetElementStorage(rowHandle, KeyForcePending, false);
                }

                bool noLeftPad = _isSearch || !string.IsNullOrEmpty(_leadingIconGlyph) || !string.IsNullOrEmpty(_prefixText);
                float editLeftPad = noLeftPad ? 0 : 8;

                // Inner edit element. HookToParent + IsNotInteractable lets the row collect
                // clicks (so it gains focus via TabIndex(0)) while the textfield's own event
                // handlers (cursor placement, drag-select, keyboard) still fire via the hook.
                ElementBuilder editBuilder = _paper.Box("tf")
                    .Width(UnitValue.Stretch())
                    .Height(_multiLine ? UnitValue.Stretch() : _theme.Metrics.FontSize)
                    .Margin(editLeftPad, _multiLine ? 8 : 0, _multiLine ? 6 : UnitValue.Stretch(), _multiLine ? 6 : UnitValue.Stretch())
                    .HookToParent()
                    .IsNotInteractable()
                    .FontSize(_theme.Metrics.FontSize);

                Action<string?> onChange = v => _setter(v ?? string.Empty);
                if (_commitOnEnter)
                {
                    Action<string> setter = _setter;
                    string original = _value;
                    onChange = v => TextFieldCommits.Change(commitKey, setter, original, v ?? string.Empty);
                }

                if (_multiLine)
                    editBuilder.TextArea(_value, settings, onChange: onChange, intID: _id.GetHashCode());
                else
                    editBuilder.TextField(_value, settings, onChange: onChange, intID: _id.GetHashCode());

                // Enter finishes the edit through the focus loss, Escape drops it first so nothing is applied.
                if (_commitOnEnter && _paper.IsElementFocused(commitKey))
                {
                    if (!_multiLine && (_paper.IsKeyPressed(PaperKey.Enter) || _paper.IsKeyPressed(PaperKey.KeypadEnter)))
                        _paper.ClearFocus();
                    else if (_paper.IsKeyPressed(PaperKey.Escape))
                    {
                        TextFieldCommits.Discard(commitKey);
                        _paper.ClearFocus();
                    }
                }

                // After the edit element exists, so the focus reaches it and select all on focus applies.
                // Element storage is dropped when the row is not drawn, so this fires once per appearance.
                if (_autoFocus && !_readOnly && !_paper.GetElementStorage(rowHandle, "af_done", false))
                {
                    _paper.SetFocus(rowHandle);
                    _paper.SetElementStorage(rowHandle, "af_done", true);
                }

                // Suffix (.suf) — muted mono unit after the input.
                if (!string.IsNullOrEmpty(_suffixText))
                {
                    _paper.Box("suf").Width(UnitValue.Auto).Height(fieldH)
                        .Margin(2, 10, 0, 0)
                        .Text(_suffixText!, _theme.Mono ?? font)
                        .TextColor(ink.C200)
                        .FontSize(_theme.Metrics.FontSize - 3)
                        .Alignment(TextAlignment.MiddleRight)
                        .IsNotInteractable();
                }

                // Trailing slot ────────────────────────────────────────
                bool drewTrailing = false;

                if (_showClearButton && !string.IsNullOrEmpty(_value) && !_readOnly)
                {
                    ElementHandle capturedRowForClear = rowHandle;
                    DrawVecIcon($"{_id}_clear", "x", ink.C400, leftPad: 4, rightPad: _isPassword ? 0 : 8,
                        click: () =>
                        {
                            _setter(string.Empty);
                            // Force-push so the focused field's internal value also clears
                            // (without this, the focused-state-wins rule would leave the old
                            // text visible until blur).
                            QueueForceUpdate(capturedRowForClear, string.Empty);
                        }, fieldH);
                    drewTrailing = true;
                }

                if (_isPassword)
                {
                    ElementHandle capturedRow = rowHandle;
                    DrawObjIcon($"{_id}_eye", pwShow ? icons.EyeOff : icons.Eye, ink.C400, leftPad: 4, rightPad: 6,
                        click: () => _paper.SetElementStorage(capturedRow, "pwShow", !pwShow));
                    drewTrailing = true;
                }

                if (!drewTrailing && _trailingContent != null)
                {
                    _trailingContent();
                    drewTrailing = true;
                }

                if (!drewTrailing && !string.IsNullOrEmpty(_trailingIconGlyph))
                {
                    DrawIcon($"{_id}_trail", _trailingIconGlyph!, ink.C400, leftPad: 4, rightPad: 6,
                        click: _trailingIconClick, font);
                }
                else if (!drewTrailing)
                {
                    // Reserve trailing padding so the text doesn't kiss the right border.
                    _paper.Box("endpad").Width(6).Height(fieldH).IsNotInteractable();
                }

                // AutoComplete popover ─────────────────────────────────
                if (_acItems != null && _acItems.Count > 0)
                    DrawAutoCompletePopover(rowHandle, ramp);

                // Submit on Enter: defocus the field when Enter is pressed (single-line only)
                if (_submitOnEnter && !_multiLine && _paper.IsParentFocusWithin
                    && _paper.IsKeyPressed(PaperKey.Enter))
                {
                    _paper.ClearFocus();
                }
            }

            // ── Helper / error line ───────────────────────────────────
            if (helperH > 0f)
            {
                string text = errorMsg ?? _helperText ?? string.Empty;
                Color color = hasError ? _theme.Red.C600 : ink.C300;
                _paper.Box("help")
                    .Width(UnitValue.Stretch()).Height(helperH)
                    .Margin(2, 2, 2, 0)
                    .Alignment(TextAlignment.MiddleLeft)
                    .IsNotInteractable()
                    .Text(text, font).TextColor(color).FontSize(_theme.Metrics.FontSize - 2);
            }
        }
    }

    // ── Internals ──────────────────────────────────────────────────────

    // Rows of the line box Scribe lays the text out in (the font's ascent to descent plus its line gap, scaled
    // by Paper's line height setting), plus the edit element's 6 px top and bottom margins and the 1 px border.
    private float ComputeMultiLineHeight(Scribe.FontFile? font)
    {
        float size = _theme.Metrics.FontSize;
        float line = font != null && font.Ascent - font.Descent > 0
            ? (font.Ascent - font.Descent + font.Linegap) * font.ScaleForPixelHeight(size)
            : size;
        return MathF.Ceiling(line * _paper.TextLineHeightScale * _multiLineRows + 14f);
    }

    private void DrawIcon(string id, string glyph, Color color, float leftPad, float rightPad, Action? click, Prowl.Scribe.FontFile font)
    {
        ElementBuilder box = _paper.Box(id)
            .Width(16).Height(_height)
            .Margin(leftPad, rightPad, 0, 0)
            .Alignment(TextAlignment.MiddleCenter)
            .Text(glyph, font)
            .TextColor(color)
            .FontSize(_theme.Metrics.FontSize);

        if (click != null)
        {
            box.Hovered.TextColor(_theme.Ink.C500).End();
            box.OnClick(_ => click()).Cursor(PaperCursor.Pointer);
        }
        else
        {
            box.IsNotInteractable();
        }
    }

    private void DrawObjIcon(string id, IOrigamiIcon? icon, Color color, float leftPad, float rightPad, Action? click)
    {
        ElementBuilder box = _paper.Box(id).Width(16).Height(_height).Margin(leftPad, rightPad, 0, 0)
            .Icon(_paper, icon, color, size: 15f);

        if (click != null) box.OnClick(_ => click()).Cursor(PaperCursor.Pointer);
        else box.IsNotInteractable();
    }

    // Vector search magnifier / clear-X (the icon font ships empty glyphs).
    private void DrawVecIcon(string id, string kind, Color color, float leftPad, float rightPad, Action? click, float fieldH)
    {
        ElementBuilder box = _paper.Box(id).Width(16).Height(fieldH).Margin(leftPad, rightPad, 0, 0);
        if (click != null) box.OnClick(_ => click()).Cursor(PaperCursor.Pointer);
        else box.IsNotInteractable();
        box.OnPostLayout((h, r) => _paper.Draw(ref h, (canvas, rr) =>
        {
            float cx = (float)(rr.Min.X + rr.Size.X * 0.5f);
            float cy = (float)(rr.Min.Y + rr.Size.Y * 0.5f);
            canvas.SaveState();
            canvas.SetStrokeColor(color);
            canvas.SetStrokeWidth(1.5f);
            canvas.SetStrokeCap(Prowl.Quill.EndCapStyle.Round);
            if (kind == "search")
            {
                canvas.BeginPath(); canvas.Circle(cx - 1.2f, cy - 1.2f, 3.6f); canvas.Stroke();
                canvas.BeginPath(); canvas.MoveTo(cx + 1.6f, cy + 1.6f); canvas.LineTo(cx + 4.4f, cy + 4.4f); canvas.Stroke();
            }
            else // "x"
            {
                canvas.BeginPath();
                canvas.MoveTo(cx - 3f, cy - 3f); canvas.LineTo(cx + 3f, cy + 3f);
                canvas.MoveTo(cx + 3f, cy - 3f); canvas.LineTo(cx - 3f, cy + 3f);
                canvas.Stroke();
            }
            canvas.RestoreState();
        }));
    }

    private void DrawAutoCompletePopover(ElementHandle rowHandle, OrigamiRamp ramp)
    {
        // Open whenever the row is focused, value is non-empty, has matches, and the user
        // hasn't suppressed it via Esc. Suppression auto-clears once the value goes empty
        // so future typing re-opens the popover without forcing the user to refocus.
        bool suppressed = _paper.GetElementStorage(rowHandle, "acHide", false);
        if (string.IsNullOrEmpty(_value) && suppressed)
        {
            _paper.SetElementStorage(rowHandle, "acHide", false);
            suppressed = false;
        }

        bool focused = _paper.IsElementFocused(rowHandle.Data.ID);
        if (!focused || string.IsNullOrEmpty(_value) || suppressed) return;

        // Filter candidates.
        var matches = new List<string>(Math.Min(_acItems!.Count, _acMax));
        for (int i = 0; i < _acItems.Count && matches.Count < _acMax; i++)
        {
            string item = _acItems[i];
            bool match = _acFilter != null
                ? _acFilter(item, _value)
                : item.Contains(_value, StringComparison.OrdinalIgnoreCase);
            if (match && !string.Equals(item, _value, StringComparison.Ordinal))
                matches.Add(item);
        }
        if (matches.Count == 0) return;

        // Highlight cursor.
        int hl = _paper.GetElementStorage(rowHandle, "acHl", 0);
        if (hl >= matches.Count) hl = matches.Count - 1;
        if (hl < 0) hl = 0;

        if (_paper.IsKeyPressed(PaperKey.Escape))
        {
            _paper.SetElementStorage(rowHandle, "acHide", true);
            return;
        }
        if (_paper.IsKeyPressedOrRepeating(PaperKey.Down))
        {
            hl = (hl + 1) % matches.Count;
            _paper.SetElementStorage(rowHandle, "acHl", hl);
        }
        else if (_paper.IsKeyPressedOrRepeating(PaperKey.Up))
        {
            hl = hl <= 0 ? matches.Count - 1 : hl - 1;
            _paper.SetElementStorage(rowHandle, "acHl", hl);
        }
        else if (_paper.IsKeyPressed(PaperKey.Enter) || _paper.IsKeyPressed(PaperKey.Tab))
        {
            string pick = matches[hl];
            ApplyPick(rowHandle, pick);
            return;
        }

        float rowH = 22f;
        float padY = 4f;
        float popH = matches.Count * rowH + padY * 2;
        Scribe.FontFile? font = _theme.Font;
        if (font == null) return;

        ElementHandle capturedRow = rowHandle;
        List<string> capturedMatches = matches;
        Color popBorder = _variant is OrigamiVariant.Default or OrigamiVariant.Subtle
            ? _theme.Neutral.C400 : ramp.C400;

        using (_paper.Column($"{_id}_acpop")
            .PositionType(PositionType.SelfDirected)
            .Position(0, _height - 1)
            .Width(UnitValue.Stretch())
            .Height(popH)
            .BackgroundColor(_theme.Neutral.C200)
            .BorderColor(popBorder).BorderWidth(1)
            .Rounded(_theme.Metrics.ContainerRounding)
            .Padding(4, padY)
            .HookToParent()
            .Layer(Origami.PopupLayer)
            .ClampToScreen()
            .StopEventPropagation()
            .Enter())
        {
            for (int i = 0; i < matches.Count; i++)
            {
                int idx = i;
                string item = matches[i];
                bool highlighted = i == hl;
                Color rowBg = highlighted ? ramp.C300 : Color.Transparent;

                _paper.Row("acrow", i)
                    .Height(rowH)
                    .BackgroundColor(rowBg)
                    .Hovered.BackgroundColor(ramp.C400).End()
                    .Rounded(_theme.Metrics.Rounding)
                    .Padding(8, 0)
                    .Alignment(TextAlignment.MiddleLeft)
                    .Text(item, font)
                    .TextColor(_theme.Ink.C500)
                    .FontSize(_theme.Metrics.FontSize)
                    .OnClick(_ => ApplyPick(capturedRow, item));
            }
        }
    }

    private void ApplyPick(ElementHandle rowHandle, string pick)
    {
        _setter(pick);
        _acOnPick?.Invoke(pick);
        // Push the picked value into the focused field's internal state on the next frame.
        QueueForceUpdate(rowHandle, pick);
        _paper.SetElementStorage(rowHandle, "acHide", true);
        _paper.SetElementStorage(rowHandle, "acHl", 0);
    }

    /// <summary>
    /// Queue a programmatic value push for the next frame. The drain at the top of
    /// <see cref="Show"/> turns this into a <c>TextInputSettings.ForceValue</c>, which Paper
    /// applies to the field's internal state even when focused.
    /// </summary>
    private void QueueForceUpdate(ElementHandle rowHandle, string value)
    {
        _paper.SetElementStorage(rowHandle, KeyForceValue, value);
        _paper.SetElementStorage(rowHandle, KeyForcePending, true);
    }
}

/// <summary>Edits of <see cref="TextFieldBuilder.CommitOnEnter"/> fields that are typed but not applied yet, by field row id.</summary>
public static class TextFieldCommits
{
    private sealed class Edit
    {
        public required Action<string> Setter;
        public required string Original;
        public string Draft = string.Empty;
        public int Seen;
    }

    private static readonly Dictionary<int, Edit> s_edits = [];
    private static int s_frame;
    private static int s_focusedFrame = -1;

    /// <summary>Whether a text field had keyboard focus in the last frame drawn.</summary>
    public static bool AnyFocused => s_focusedFrame >= s_frame - 1;

    /// <summary>Applies every typed edit now, as if each field lost focus.</summary>
    public static void CommitAll()
    {
        if (s_edits.Count == 0) return;
        foreach (int key in s_edits.Keys.ToArray())
            Commit(key);
    }

    /// <summary>Drops every typed edit without applying it.</summary>
    public static void DiscardAll() => s_edits.Clear();

    internal static void SeenFocused() => s_focusedFrame = s_frame;

    internal static void Change(int key, Action<string> setter, string original, string draft)
    {
        if (!s_edits.TryGetValue(key, out Edit? edit))
            s_edits[key] = edit = new Edit { Setter = setter, Original = original, Seen = s_frame };
        edit.Draft = draft;
    }

    // The latest setter wins, since it closes over this frame's target.
    internal static void Seen(int key, Action<string> setter)
    {
        if (!s_edits.TryGetValue(key, out Edit? edit)) return;
        edit.Seen = s_frame;
        edit.Setter = setter;
    }

    internal static void Commit(int key)
    {
        if (!s_edits.Remove(key, out Edit? edit)) return;
        if (edit.Draft != edit.Original) edit.Setter(edit.Draft);
    }

    internal static void Discard(int key) => s_edits.Remove(key);

    /// <summary>Applies the edits of fields that were not drawn this frame, such as after the selection changed.</summary>
    internal static void EndFrame()
    {
        if (s_edits.Count > 0)
            foreach ((int key, Edit? edit) in s_edits.ToArray())
                if (edit.Seen < s_frame) Commit(key);
        s_frame++;
    }
}
