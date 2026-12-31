// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;

using Color = System.Drawing.Color;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Prowl.OrigamiUI;

/// <summary>
/// Interface for anything that can be pushed onto the modal stack.
/// Implement this to create custom modals (file dialogs, asset selectors, etc.)
/// that participate in the unified stacking system.
/// </summary>
/// <summary>How a modal was closed without one of its own buttons answering it.</summary>
public enum ModalDismissReason
{
    /// <summary>The title bar's close button.</summary>
    CloseButton,
    /// <summary>The Escape key, while this modal was topmost.</summary>
    Escape,
    /// <summary>A click on the backdrop behind the modal.</summary>
    Backdrop,
    /// <summary>Every modal closed at once, by <see cref="Modal.PopAll"/>.</summary>
    All,
}

public interface IModal
{
    /// <summary>Whether clicking the backdrop closes this modal.</summary>
    bool CloseOnBackdrop { get; }

    /// <summary>Whether pressing Escape closes this modal.</summary>
    bool CloseOnEscape { get; }

    /// <summary>
    /// Invoked whenever the modal is <i>dismissed</i> rather than answered - closed by its close button,
    /// by Escape, or by the backdrop - with the reason it went. Runs after the matching per-reason
    /// callback below. Never invoked when one of the modal's own buttons closes it, since that button
    /// has already run the caller's handler.
    /// </summary>
    /// <remarks>
    /// Lets a dialog whose answer actually matters treat a dismissal as a definite outcome rather than
    /// silently doing nothing - an unsaved-changes prompt can take it as "discard", for instance.
    /// </remarks>
    Action<ModalDismissReason>? OnDismissed => null;

    /// <summary>
    /// Draw the modal content. The system provides the backdrop and layer management;
    /// the implementation draws its own window/panel. Use the provided layer value
    /// for all elements (backdrop is already drawn at layer - 1).
    /// </summary>
    /// <param name="paper">The Paper instance.</param>
    /// <param name="layer">The layer this modal should render on (backdrop is layer - 1).</param>
    /// <param name="stackIndex">Position in the stack (0 = bottom). Use for visual offset.</param>
    void Draw(Paper paper, int layer, int stackIndex);

    /// <summary>
    /// Render this modal's window content INLINE in the current layout flow (no backdrop, no
    /// positioning, no stack) so the very same modal can be reused as an embedded panel. This is
    /// what lets the modal system as a whole support embedding — a floating modal and an embedded
    /// one share one render path. Default: not embeddable; embeddable modals override it.
    /// </summary>
    void DrawEmbedded(Paper paper, string id)
        => throw new NotSupportedException($"{GetType().Name} does not support embedding.");
}

/// <summary>
/// A footer button of a <see cref="DialogModal"/>. Its members are read every frame, so a change shows on the next one.
/// </summary>
/// <param name="label">The text on the button.</param>
/// <param name="onClick">Runs when the button is pressed.</param>
/// <param name="variant">The button's style.</param>
/// <param name="enabled">Whether the button can be pressed; <c>false</c> greys it out.</param>
public sealed class DialogButton(string label, Action onClick, OrigamiVariant variant = OrigamiVariant.Default, bool enabled = true)
{
    /// <summary>The text on the button.</summary>
    public string Label { get; set; } = label;

    /// <summary>Runs when the button is pressed.</summary>
    public Action OnClick { get; set; } = onClick;

    /// <summary>The button's style.</summary>
    public OrigamiVariant Variant { get; set; } = variant;

    /// <summary>Whether the button can be pressed; <c>false</c> greys it out.</summary>
    public bool Enabled { get; set; } = enabled;
}

/// <summary>
/// Built-in dialog modal with title, content callback, and buttons.
/// Covers the common "confirm / message / custom dialog" use cases.
/// </summary>
public sealed class DialogModal : IModal
{
    // Whether the focus has been placed yet, which happens the first time the dialog is drawn on top.
    private bool _focusPlaced;

    /// <summary>The text in the title bar.</summary>
    public string Title = "";

    /// <summary>Draws the dialog's body, between the title bar and the footer buttons.</summary>
    public Action<Paper>? DrawContent;

    /// <summary>The footer buttons, in the order they are drawn. Add to it with <see cref="Button"/>.</summary>
    public List<DialogButton> Buttons { get; } = [];

    /// <summary>The dialog's width in pixels.</summary>
    public float Width = 344f;

    /// <summary>The first button stands apart, at the left: another way out rather than an answer to the question.</summary>
    public bool LeadingFirstButton;

    /// <summary>The dialog's height in pixels, or 0 to fit its content.</summary>
    public float Height;

    /// <inheritdoc/>
    public bool CloseOnBackdrop { get; set; }

    /// <inheritdoc/>
    public bool CloseOnEscape { get; set; } = true;

    /// <inheritdoc/>
    public Action<ModalDismissReason>? OnDismissed { get; set; }

    /// <summary>Optional leading vector icon in the title bar (host paints into the slot rect).</summary>
    public IOrigamiIcon? Icon;

    /// <summary>Adds a footer button.</summary>
    /// <param name="label">The text on the button.</param>
    /// <param name="onClick">Runs when the button is pressed.</param>
    /// <param name="variant">The button's style.</param>
    /// <param name="enabled">Whether the button can be pressed; <c>false</c> greys it out.</param>
    /// <returns>This dialog, so calls can be chained.</returns>
    public DialogModal Button(string label, Action onClick, OrigamiVariant variant = OrigamiVariant.Default, bool enabled = true)
    {
        Buttons.Add(new DialogButton(label, onClick, variant, enabled));
        return this;
    }

    // Nebula .w2modal / .w2mm tokens.

    public void Draw(Paper paper, int layer, int stackIndex)
    {
        OrigamiTheme theme = Origami.Current;
        if (theme.Font == null) return;

        float screenW = (float)paper.ScreenRect.Size.X;
        float screenH = (float)paper.ScreenRect.Size.Y;
        float offsetY = stackIndex * 20f;
        float dialogX = (screenW - Width) / 2;
        float dialogY = screenH * 0.24f + offsetY;

        int id = Modal.IdOf(this);
        ElementBuilder container = paper.Column($"omd_dlg_{id}")
            .PositionType(PositionType.SelfDirected)
            .Position(dialogX, dialogY)
            .Width(Width).Height(Height > 0 ? UnitValue.Pixels(Height) : UnitValue.Auto)
            .BackgroundColor(theme.Popover)
            .BorderColor(theme.BorderStrong).BorderWidth(1)
            .Rounded(theme.Metrics.ContainerRounding).Clip()
            .DropShadow(0, 24, 64, 0, Color.FromArgb(166, 0, 0, 0))
            .Layer(layer)
            .StopEventPropagation();

        using (container.Enter())
            DrawInner(paper, $"omd_{id}", embedded: false,
                onClose: () => Modal.Dismiss(this, ModalDismissReason.CloseButton));
    }

    /// <summary>Fixed embedded width in px; null = stretch to fill. Set by <see cref="ModalBuilder.ShowEmbedded"/>.</summary>
    public float? EmbeddedWidth;

    /// <summary>
    /// Render this modal's window chrome inline in the current layout flow (no backdrop, no
    /// overlay layer) — the embedded half of the shared render path. Use for anatomy previews /
    /// embedding a dialog inside a panel.
    /// </summary>
    public void DrawEmbedded(Paper paper, string id)
    {
        if (Origami.Current.Font == null) return;
        ElementBuilder container = paper.Column(id)
            .Width(EmbeddedWidth.HasValue ? UnitValue.Pixels(EmbeddedWidth.Value) : UnitValue.Stretch())
            .Height(Height > 0 ? UnitValue.Pixels(Height) : UnitValue.Auto)
            .BorderColor(Origami.Current.BorderSoft).BorderWidth(1)
            .Rounded(Origami.Current.Metrics.ContainerRounding).Clip();

        using (container.Enter())
            DrawInner(paper, id, embedded: true, onClose: null);
    }

    private void DrawInner(Paper paper, string idp, bool embedded, Action? onClose)
    {
        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        Scribe.FontFile font = theme.Font!;
        OrigamiRamp ink = theme.Ink;
        float radius = m.ContainerRounding;
        float headH = m.FontSize + 18f;

        // ── Head (.w2mm-head): glass-in strip, leading icon + title + close X ──
        using (paper.Row($"{idp}_head").Width(UnitValue.Stretch()).Height(headH)
            .BackgroundColor(theme.Glass).RoundedTop(radius)
            .Padding(11, 0).Gap(8)
            .Enter())
        {
            if (Icon != null)
            {
                IOrigamiIcon icon = Icon;
                paper.Box($"{idp}_hico").Width(15).Height(headH).IsNotInteractable()
                    .OnPostLayout((h, r) => paper.Draw(ref h, (canvas, rr) =>
                    {
                        const float Sz = 15f;
                        float ix = (float)(rr.Min.X + (rr.Size.X - Sz) * 0.5f);
                        float iy = (float)(rr.Min.Y + (rr.Size.Y - Sz) * 0.5f);
                        icon.Draw(canvas, new Prowl.Vector.Rect(ix, iy, ix + Sz, iy + Sz), ink.C500);
                    }));
            }

            paper.Box($"{idp}_title").Width(UnitValue.Stretch()).Height(headH)
                .Text(Title, theme.SemiBold ?? font).TextColor(ink.C500)
                .FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft).IsNotInteractable();

            if (onClose != null)
            {
                Action close = onClose;
                paper.Box($"{idp}_x").Width(18).Height(18)
                    .Margin(0, UnitValue.Stretch())
                    .Rounded(m.SmallRounding)
                    .Hovered.BackgroundColor(theme.Hover).End()
                    .OnClick(0, (_, _) => close())
                    .OnPostLayout((h, r) => paper.Draw(ref h, (canvas, rr) =>
                    {
                        float cx = (float)(rr.Min.X + rr.Size.X * 0.5f);
                        float cy = (float)(rr.Min.Y + rr.Size.Y * 0.5f);
                        canvas.SaveState();
                        canvas.SetStrokeColor(ink.C200);
                        canvas.SetStrokeWidth(1.4f);
                        canvas.SetStrokeCap(EndCapStyle.Round);
                        canvas.BeginPath();
                        canvas.MoveTo(cx - 3.2f, cy - 3.2f); canvas.LineTo(cx + 3.2f, cy + 3.2f);
                        canvas.MoveTo(cx + 3.2f, cy - 3.2f); canvas.LineTo(cx - 3.2f, cy + 3.2f);
                        canvas.Stroke();
                        canvas.RestoreState();
                    }));
            }
        }

        paper.Box($"{idp}_hdiv").Width(UnitValue.Stretch()).Height(1).BackgroundColor(theme.BorderSoft).IsNotInteractable();

        // ── Body (.w2mm-body): t-mid text, padding 11 ──
        int focusBefore = paper.FocusedElementId;   // DrawContent may change focus, so we remember what it was before.
        using (paper.Column($"{idp}_body")
            .Width(UnitValue.Stretch()).Height(UnitValue.Auto)
            .Padding(11).Gap(m.SpacingMedium)
            .TextColor(ink.C300).FontSize(m.FontSize)
            .Enter())
        {
            DrawContent?.Invoke(paper);
        }

        // ── Foot (.w2mm-foot): right-aligned buttons, border-top ──
        ElementHandle focusTarget = default;
        if (Buttons.Count > 0)
        {
            paper.Box($"{idp}_fdiv").Width(UnitValue.Stretch()).Height(1).BackgroundColor(theme.BorderSoft).IsNotInteractable();
            using (paper.Row($"{idp}_foot").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                .Padding(11, 10).Gap(8).JustifyContent(LayoutJustification.End)
                .Enter())
            {
                // The last plain button stands in for the primary one only when no button asks for a style itself.
                bool styled = Buttons.Exists(x => x.Variant != OrigamiVariant.Default);
                for (int b = 0; b < Buttons.Count; b++)
                {
                    DialogButton button = Buttons[b];
                    ButtonBuilder btn = Origami.Button(paper, $"{idp}_btn_{b}", button.Label, button.OnClick);
                    if (embedded) btn.Small();
                    if (!button.Enabled) btn.Disabled();
                    bool primaryDefault = button.Variant == OrigamiVariant.Primary
                        || (!styled && button.Variant == OrigamiVariant.Default && b == Buttons.Count - 1);
                    if (primaryDefault) btn.Primary().WithHandle(h => focusTarget = h);
                    else if (button.Variant == OrigamiVariant.Danger) btn.Danger().Soft();
                    else if (button.Variant == OrigamiVariant.Success) btn.Success();
                    else if (button.Variant == OrigamiVariant.Warning) btn.Warning();
                    else if (button.Variant == OrigamiVariant.Info) btn.Info();
                    btn.Show();
                    if (b == 0 && LeadingFirstButton && Buttons.Count > 1)
                        paper.Box($"{idp}_lead").Width(UnitValue.Stretch()).Height(1).IsNotInteractable();
                }
            }
        }

        // Set the focus to the primary button. This is done after drawing the buttons, so the Enter that opened
        // the dialog does not also press it.
        if (!_focusPlaced && !embedded && Modal.IsTop(this))
        {
            _focusPlaced = true;
            if (focusTarget.IsValid && paper.FocusedElementId == focusBefore)
                paper.SetFocus(focusTarget);
        }
    }
}

/// <summary>
/// A modal that wraps a custom draw callback. The callback is responsible for
/// rendering its own window chrome. Use for full-screen modals like file dialogs,
/// asset selectors, or anything that needs complete layout control.
/// </summary>
public sealed class CustomDrawModal : IModal
{
    private readonly Action<Paper, int, int> _draw;

    public bool CloseOnBackdrop { get; set; }
    public bool CloseOnEscape { get; set; } = true;

    public Action<ModalDismissReason>? OnDismissed { get; set; }

    /// <param name="draw">Callback: (paper, layer, stackIndex). Render your window on the given layer.</param>
    public CustomDrawModal(Action<Paper, int, int> draw) => _draw = draw;

    public void Draw(Paper paper, int layer, int stackIndex) => _draw(paper, layer, stackIndex);
}

/// <summary>
/// Static push/pop modal stack for Origami. Any <see cref="IModal"/> can be pushed.
/// Modals stack with progressively darker backdrops. Renders above Layer.Overlay + 1000.
///
/// Built-in modal types:
/// - <see cref="DialogModal"/> for confirm/message/custom dialogs
/// - <see cref="CustomDrawModal"/> for full-control modals (file dialogs, selectors)
///
/// Convenience methods: <see cref="Confirm"/>, <see cref="Message"/>, <see cref="Custom"/>.
/// </summary>
public static class Modal
{
    private static readonly List<IModal> s_stack = [];

    // A backdrop click this soon after opening is the second click of the double click that opened the modal.
    // TODO: unify this with Paper's MaxDoubleClickTime?
    private const int BackdropGraceMs = 300;

    // Keeps track of the most recently focused IModal.
    private static IModal? s_focusedModal;

    // Keeps track of how long the _focusedModal has been active.
    private static long s_focusedTime;

    // A stable id per modal instance, so element ids and the focus tracked by them survive the stack shifting.
    private static readonly ConditionalWeakTable<IModal, StrongBox<int>> s_ids = [];
    private static int s_nextId;

    internal static int IdOf(IModal modal) => s_ids.GetValue(modal, _ => new StrongBox<int>(++s_nextId)).Value;

    public static int Count => s_stack.Count;
    public static bool IsOpen => s_stack.Count > 0;

    /// <summary>Whether <paramref name="modal"/> is still on the stack.</summary>
    public static bool Contains(IModal modal) => s_stack.Contains(modal);

    /// <summary>Whether <paramref name="modal"/> is the one on top, the only one keys should reach.</summary>
    public static bool IsTop(IModal modal) => s_stack.Count > 0 && ReferenceEquals(s_stack[^1], modal);

    // Modals that drew a popup, such as an open dropdown list, this frame and the last.
    private static HashSet<IModal> s_popupModals = new(ReferenceEqualityComparer.Instance);
    private static HashSet<IModal> s_lastPopupModals = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a popup such as a dropdown list was open inside <paramref name="modal"/> this frame or the last.
    /// Keys like Enter and Escape belong to that popup rather than the modal.</summary>
    public static bool HasOpenPopup(IModal modal) => s_popupModals.Contains(modal) || s_lastPopupModals.Contains(modal);

    /// <summary>Push any modal onto the stack.</summary>
    public static void Push(IModal modal)
    {
        s_stack.Add(modal);
    }

    /// <summary>Pop the topmost modal.</summary>
    public static void Pop()
    {
        if (s_stack.Count > 0) s_stack.RemoveAt(s_stack.Count - 1);
    }

    /// <summary>Pop a specific modal from the stack (regardless of position).</summary>
    public static void Remove(IModal modal) => s_stack.Remove(modal);

    /// <summary>Closes <paramref name="modal"/> as a dismissal, running <see cref="IModal.OnDismissed"/>.
    /// For a modal drawing its own close affordance rather than using the built-in title bar.</summary>
    public static void Dismiss(IModal modal, ModalDismissReason reason)
    {
        if (!s_stack.Remove(modal)) return;
        modal.OnDismissed?.Invoke(reason);
    }

    /// <summary>Dismisses every modal on the stack, topmost first. One pushed by a dismissal stays open.
    /// A dismissal that throws does not stop the rest, their exceptions are rethrown together at the end.</summary>
    public static void PopAll()
    {
        IModal[] closing = [.. s_stack];
        s_stack.Clear();
        List<Exception>? errors = null;
        for (int i = closing.Length - 1; i >= 0; i--)
        {
            try { closing[i].OnDismissed?.Invoke(ModalDismissReason.All); }
            catch (Exception e) { (errors ??= []).Add(e); }
        }
        if (errors != null) throw new AggregateException(errors);
    }

    /// <summary>
    /// Render any embeddable modal INLINE in the current layout flow (no stack, no backdrop) — the
    /// same content it would draw when floating. Throws if the modal doesn't support embedding.
    /// </summary>
    public static void DrawEmbedded(Paper paper, string id, IModal modal) => modal.DrawEmbedded(paper, id);

    // ── Convenience shortcuts ────────────────────────────────

    /// <summary>Push a confirmation dialog with Yes/No buttons.</summary>
    public static void Confirm(string title, string message, Action onYes, Action? onNo = null)
    {
        OrigamiTheme theme = Origami.Current;
        if (theme.Font == null) return;

        var entry = new DialogModal
        {
            Title = title,
            Width = 380,
            CloseOnEscape = true,
            DrawContent = paper =>
            {
                paper.Box("modal_msg")
                    .Size(UnitValue.Auto)
                    .Wrap(Scribe.TextWrapMode.Wrap)
                    .Text(message, theme.Font);
            }
        };
        entry.Button("Yes", () => { if (s_stack.Remove(entry)) onYes(); }, OrigamiVariant.Primary);
        entry.Button("No", () => { if (s_stack.Remove(entry)) onNo?.Invoke(); });
        Push(entry);
    }

    /// <summary>Push a message dialog with an OK button.</summary>
    public static void Message(string title, string message)
    {
        OrigamiTheme theme = Origami.Current;
        if (theme.Font == null) return;

        var entry = new DialogModal
        {
            Title = title,
            Width = 380,
            CloseOnEscape = true,
            DrawContent = paper =>
            {
                paper.Box("modal_msg")
                    .Size(UnitValue.Auto)
                    .Wrap(Scribe.TextWrapMode.Wrap)
                    .Text(message, theme.Font);
            }
        };
        entry.Button("OK", () => Remove(entry), OrigamiVariant.Primary);
        Push(entry);
    }

    /// <summary>Push a dialog modal with caller-defined content and buttons.</summary>
    public static DialogModal Custom(string title, Action<Paper> drawContent, float width = 400, float height = 0)
    {
        var entry = new DialogModal
        {
            Title = title,
            DrawContent = drawContent,
            Width = width,
            Height = height,
        };
        Push(entry);
        return entry;
    }

    /// <summary>Push a fully custom modal where the caller controls all rendering.</summary>
    public static CustomDrawModal PushCustomDraw(Action<Paper, int, int> draw, bool closeOnEscape = true, bool closeOnBackdrop = false)
    {
        var modal = new CustomDrawModal(draw)
        {
            CloseOnEscape = closeOnEscape,
            CloseOnBackdrop = closeOnBackdrop
        };
        Push(modal);
        return modal;
    }

    // ── Draw ─────────────────────────────────────────────────

    private const int BaseLayer = Layer.Overlay + 1000;

    // Each modal gets a band: backdrop, content, then room for the popups opened inside it.
    private const int LayerStep = 10;

    // Modals already drawn this pass, so one that moves up the stack while drawing is not drawn twice.
    private static readonly HashSet<IModal> s_drawn = new(ReferenceEqualityComparer.Instance);

    public static void Draw(Paper paper)
    {
        (s_lastPopupModals, s_popupModals) = (s_popupModals, s_lastPopupModals);
        s_popupModals.Clear();
        s_drawn.Clear();
        if (s_stack.Count == 0) return;

        // Only the modal on top when the pass starts takes Escape, so one pushed during the pass never sees the same press.
        IModal escapeTarget = s_stack[^1];

        // Counts backdrops drawn, which differs from the stack index once a modal closes during its own draw.
        int slot = -1;
        for (int i = 0; i < s_stack.Count; i++)
        {
            IModal modal = s_stack[i];
            if (!s_drawn.Add(modal)) continue;
            slot++;
            int layer = BaseLayer + slot * LayerStep;

            // It's relatively common for the user to double-click to open a modal.
            // So we momentarily (300ms) block input from reaching anything outside the modal.
            // Only the top-most modal blocks input.
            bool blockInput = i == s_stack.Count - 1 && (!modal.CloseOnBackdrop || modal != s_focusedModal || Stopwatch.GetElapsedTime(s_focusedTime).TotalMilliseconds < BackdropGraceMs);

            // Create a backdrop parent element.
            // If CloseOnBackdrop = False, it always covers everything, preventing event bubbling, and getting progressively darker for each stacked modal.
            // If CloseOnBackdrop = True, it covers everything, but only temporarily, and it's invisible.
            using (paper.Box($"omd_bg_{IdOf(modal)}")
                .PositionType(PositionType.SelfDirected)
                .Position(0, 0)
                .Size(blockInput ? UnitValue.Stretch() : 0, blockInput ? UnitValue.Stretch() : 0)
                .BackgroundColor(Color.FromArgb(modal.CloseOnBackdrop ? (byte)0 : (byte)Math.Min(200, 80 + i * 40), 0, 0, 0))
                .Layer(layer)
                .StopEventPropagation()
                .Enter())
            {
                // For modals with CloseOnBackdrop = True, the strategy for detecting clicks outside the modal is as follows:
                // 1. If the modal is the top-most modal, and it wasn't last frame, set the focus to the modal.
                // 2. Then, in subsequent frames the modal is top-most, check the focused element is the modal or a child of it.
                //    If it's not, that can only have been because the user clicked outside the modal, so dismiss it.
                if (modal.CloseOnBackdrop && i == s_stack.Count - 1)
                {
                    if (modal != s_focusedModal)
                    {
                        // This modal is either new, or another modal was dismissed, leaving one this as the top-most.
                        paper.SetFocus();   // This affects IsParentFocusWithin next frame.
                        s_focusedModal = modal;
                        s_focusedTime = Stopwatch.GetTimestamp();
                    }
                    else if(!paper.IsParentFocusWithin)
                    {
                        // The modal is no longer focused.
                        Dismiss(modal, ModalDismissReason.Backdrop);
                        break;
                    }
                }

                // Let the modal draw itself on layer + 1, with its popups above it
                int outerPopupLayer = Origami.PopupLayer;
                bool outerPopupDrawn = Origami.PopupDrawn;
                Origami.PopupLayer = layer + 3;
                Origami.PopupDrawn = false;
                try { modal.Draw(paper, layer + 1, i); }
                finally
                {
                    Origami.PopupLayer = outerPopupLayer;
                    if (Origami.PopupDrawn) s_popupModals.Add(modal);
                    Origami.PopupDrawn |= outerPopupDrawn;
                }
            }

            // A modal closed or moved up during its own draw shifts the ones above it down, so the next one is at this index now.
            int at = s_stack.IndexOf(modal);
            if (at != i)
            {
                i = at < 0 || at > i ? i - 1 : at;
                continue;
            }

            // Escape handling for the topmost modal only, and only once its popups have closed
            if (i == s_stack.Count - 1 && ReferenceEquals(modal, escapeTarget) && modal.CloseOnEscape && !HasOpenPopup(modal) && paper.IsKeyPressed(PaperKey.Escape))
            {
                s_stack.RemoveAt(i);
                modal.OnDismissed?.Invoke(ModalDismissReason.Escape);
                break;
            }
        }
    }
}

/// <summary>
/// Fluent builder for dialog modals. Construct via <see cref="Origami.Modal(string)"/>
/// and call <see cref="Show"/> to push onto the modal stack.
/// </summary>
public sealed class ModalBuilder
{
    private string _title;
    private Action<Paper>? _content;
    private float _width = 344f;
    private float _height;
    private bool _closeOnBackdrop;
    private bool _closeOnEscape = true;
    private Action<ModalDismissReason>? _onDismissed;
    private IOrigamiIcon? _icon;
    private readonly List<(string Label, Action OnClick, OrigamiVariant Variant)> _buttons = [];

    internal ModalBuilder(string title) => _title = title;

    /// <summary>Set the modal body content via a draw callback.</summary>
    public ModalBuilder Content(Action<Paper> draw) { _content = draw; return this; }

    /// <summary>Set an optional leading vector icon in the title bar.</summary>
    public ModalBuilder Icon(IOrigamiIcon? icon) { _icon = icon; return this; }

    /// <summary>Set body content to a simple text message.</summary>
    public ModalBuilder Message(string text)
    {
        _content = paper => Origami.Label(paper, "modal_msg", text).Show();
        return this;
    }

    /// <summary>Set dialog width in pixels (default 400).</summary>
    public ModalBuilder Width(float width) { _width = width; return this; }

    /// <summary>Set dialog height in pixels (0 = auto-size to content).</summary>
    public ModalBuilder Height(float height) { _height = height; return this; }

    /// <summary>Allow closing by clicking the backdrop.</summary>
    public ModalBuilder CloseOnBackdrop(bool value = true) { _closeOnBackdrop = value; return this; }

    /// <summary>Allow closing with Escape key (default true).</summary>
    public ModalBuilder CloseOnEscape(bool value = true) { _closeOnEscape = value; return this; }

    /// <summary>Run when the modal is dismissed rather than answered by a button. The argument says
    /// which way it went, so a caller needing to tell them apart can switch on it.</summary>
    public ModalBuilder OnDismissed(Action<ModalDismissReason> handler) { _onDismissed = handler; return this; }

    /// <summary>Add a button to the dialog footer.</summary>
    public ModalBuilder Button(string label, Action onClick, OrigamiVariant variant = OrigamiVariant.Default)
    {
        _buttons.Add((label, onClick, variant));
        return this;
    }

    /// <summary>Add a primary-styled button.</summary>
    public ModalBuilder PrimaryButton(string label, Action onClick)
        => Button(label, onClick, OrigamiVariant.Primary);

    /// <summary>Add a danger-styled button.</summary>
    public ModalBuilder DangerButton(string label, Action onClick)
        => Button(label, onClick, OrigamiVariant.Danger);

    /// <summary>Build the configured <see cref="DialogModal"/> without pushing it.</summary>
    public DialogModal Build()
    {
        var entry = new DialogModal
        {
            Title = _title,
            DrawContent = _content,
            Icon = _icon,
            Width = _width,
            Height = _height,
            CloseOnBackdrop = _closeOnBackdrop,
            CloseOnEscape = _closeOnEscape,
            OnDismissed = _onDismissed,
        };
        foreach ((string? label, Action? onClick, OrigamiVariant variant) in _buttons)
            entry.Button(label, onClick, variant);
        return entry;
    }

    /// <summary>Push the configured modal onto the stack.</summary>
    public void Show() => Modal.Push(Build());

    /// <summary>Render the configured modal's window chrome inline (embedded, no overlay/backdrop).</summary>
    public void ShowEmbedded(Paper paper, string id, float? width = null)
    {
        DialogModal m = Build();
        m.EmbeddedWidth = width;
        m.DrawEmbedded(paper, id);
    }
}
