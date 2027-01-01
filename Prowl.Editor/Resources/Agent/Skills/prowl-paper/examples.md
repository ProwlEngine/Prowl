# Paper UI examples

A menu with styled, animated buttons:

```csharp
using System;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using TextAlignment = Prowl.PaperUI.TextAlignment;

public sealed class MainMenu : Component
{
    private static readonly Color Idle = new(0.18f, 0.20f, 0.26f, 1f);
    private static readonly Color Hover = new(0.26f, 0.30f, 0.40f, 1f);
    private static readonly Color Pressed = new(0.12f, 0.13f, 0.18f, 1f);
    private static readonly Color Accent = new(1f, 0.72f, 0.35f, 1f);
    private int _plays;

    public override void OnGui(Paper paper)
    {
        FontFile? font = FontAsset.LoadDefault().FontFile;
        if (font == null) return;

        paper.PushID(InstanceID);
        using (paper.Column("menu")
            .PositionType(PositionType.SelfDirected)
            .AnchorLeft(40).AnchorTop(40)
            .Width(220).Height(UnitValue.Auto)
            .Gap(8)
            .IsNotInteractable()
            .Enter())
        {
            MenuButton(paper, font, "Play", () => _plays++, 0);
            MenuButton(paper, font, "Quit", () => Debug.Log("Quit"), 1);
        }
        paper.PopID();
    }

    private static void MenuButton(Paper paper, FontFile font, string label, Action onClick, int id)
    {
        paper.Box("button", id)
            .Height(40).Rounded(8)
            .BackgroundColor(Idle).BorderWidth(1).BorderColor(new Color(1f, 1f, 1f, 0.1f))
            .Scale(1f)
            .Hovered.BackgroundColor(Hover).BorderColor(Accent).End()
            .Active.BackgroundColor(Pressed).Scale(0.96f).End()
            .Transition(GuiProp.BackgroundColor, 0.12f)
            .Transition(GuiProp.BorderColor, 0.12f)
            .Transition(GuiProp.ScaleX, 0.08f, Easing.CubicOut)
            .Transition(GuiProp.ScaleY, 0.08f, Easing.CubicOut)
            .Text(label, font).FontSize(16).TextColor(Color.White)
            .Alignment(TextAlignment.MiddleCenter)
            .Cursor(PaperCursor.Pointer)
            .OnClick(_ => onClick());
    }
}
```

A scrolling, selectable list:

```csharp
using System;
using System.Collections.Generic;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using TextAlignment = Prowl.PaperUI.TextAlignment;

public sealed class InventoryList : Component
{
    private const float ViewHeight = 300f;
    private readonly List<string> _items = new();
    private float _scroll, _contentHeight;
    private int _selected = -1;

    public override void Start()
    {
        for (int i = 0; i < 40; i++) _items.Add($"Item {i + 1}");
    }

    public override void OnGui(Paper paper)
    {
        FontFile? font = FontAsset.LoadDefault().FontFile;
        if (font == null) return;

        using (paper.Column("inventory")
            .PositionType(PositionType.SelfDirected)
            .AnchorRight(20).AnchorTop(20)
            .Width(260).Height(ViewHeight)
            .BackgroundColor(new Color(0f, 0f, 0f, 0.6f)).Rounded(8)
            .Clip()
            .OnScroll(e =>
            {
                float max = MathF.Max(0f, _contentHeight - ViewHeight);
                _scroll = Math.Clamp(_scroll - e.Delta * 30f, 0f, max);
                e.StopPropagation();
            })
            .Enter())
        {
            using (paper.Column("content")
                .PositionType(PositionType.SelfDirected)
                .Top(-_scroll)
                .Height(UnitValue.Auto)
                .Padding(8).Gap(4)
                .OnPostLayout((handle, rect) => _contentHeight = rect.Size.Y)
                .Enter())
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    int index = i;
                    bool selected = index == _selected;
                    paper.Box("row", i)
                        .Height(28).Rounded(4).Padding(8, 8, 0, 0)
                        .BackgroundColor(selected ? new Color(1f, 0.72f, 0.35f, 1f) : new Color(1f, 1f, 1f, 0.06f))
                        .Hovered.BackgroundColor(new Color(1f, 1f, 1f, 0.14f)).End()
                        .Text(_items[i], font).FontSize(14)
                        .TextColor(selected ? new Color(0.05f, 0.05f, 0.08f, 1f) : Color.White)
                        .Alignment(TextAlignment.MiddleLeft)
                        .TextTruncate()
                        .Cursor(PaperCursor.Pointer)
                        .OnClick(_ => _selected = index);
                }
            }
        }
    }
}
```

If the wheel scrolls the wrong way, flip the sign of `e.Delta`.

A text field that keeps its value and submits on Enter, without the game reacting to the typing:

```csharp
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using TextAlignment = Prowl.PaperUI.TextAlignment;

public sealed class NameEntry : Component
{
    private string _name = "";
    private string _submitted = "";
    private Paper? _paper;

    public override void Update()
    {
        bool typing = _paper != null && _paper.WantsCaptureKeyboard;
        if (!typing && Input.GetKeyDown(KeyCode.I)) Debug.Log("Inventory hotkey");
    }

    public override void OnGui(Paper paper)
    {
        _paper = paper;
        FontFile? font = FontAsset.LoadDefault().FontFile;
        if (font == null) return;

        using (paper.Column("name panel")
            .PositionType(PositionType.SelfDirected)
            .AnchorLeft(40).AnchorBottom(40)
            .Width(320).Height(UnitValue.Auto)
            .BackgroundColor(new Color(0f, 0f, 0f, 0.7f)).Rounded(10).Padding(14).Gap(8)
            .Enter())
        {
            paper.Box("name field")
                .Height(34).Rounded(6).Padding(10, 10, 0, 0)
                .BackgroundColor(new Color(1f, 1f, 1f, 0.08f))
                .BorderWidth(1).BorderColor(new Color(1f, 1f, 1f, 0.15f))
                .Focused.BorderColor(new Color(1f, 0.72f, 0.35f, 1f)).End()
                .FontSize(16)
                .Alignment(TextAlignment.MiddleLeft)
                .TabIndex(0)
                .TextField(_name, font, v => _name = v, Color.White, "Enter your name", new Color(1f, 1f, 1f, 0.4f))
                .OnKeyPressed(e =>
                {
                    if (e.Key == PaperKey.Enter)
                    {
                        _submitted = _name;
                        paper.ClearFocus();
                    }
                });

            paper.Box("echo").Height(UnitValue.Auto)
                .Text(_submitted.Length > 0 ? $"Hello {_submitted}" : "Press Enter to submit", font)
                .FontSize(14).TextColor(new Color(0.7f, 0.75f, 0.85f, 1f))
                .Wrap(TextWrapMode.Wrap);
        }
    }
}
```

A panel that slides in with a progress bar, and a centred crosshair:

```csharp
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using TextAlignment = Prowl.PaperUI.TextAlignment;

public sealed class LoadingPanel : Component
{
    private bool _open = true;
    private float _progress;

    public override void Update()
    {
        if (Input.GetKeyDown(KeyCode.F1)) _open = !_open;
        _progress = (_progress + Time.DeltaTime * 0.1f) % 1f;
    }

    public override void OnGui(Paper paper)
    {
        FontFile? font = FontAsset.LoadDefault().FontFile;
        if (font == null) return;

        using (paper.Box("drawer host")
            .PositionType(PositionType.SelfDirected)
            .AnchorLeft(0).AnchorTop(80)
            .Width(300).Height(UnitValue.Auto)
            .IsNotInteractable()
            .Enter())
        {
            float t = paper.AnimateBool(_open, 0.25f, Easing.CubicInOut);
            float shown = paper.AnimateFloat(_progress, 10f);

            using (paper.Column("drawer")
                .Width(280).Height(UnitValue.Auto)
                .TranslateX(-300f * (1f - t))
                .Opacity(t)
                .BackgroundColor(new Color(0.02f, 0.03f, 0.06f, 0.85f))
                .Rounded(0, 10, 10, 0)
                .Padding(14).Gap(8)
                .IsNotInteractable()
                .Enter())
            {
                paper.Box("label").Height(20)
                    .Text($"Loading {shown * 100f:0}%", font).FontSize(14).TextColor(Color.White)
                    .Alignment(TextAlignment.MiddleLeft);

                using (paper.Box("track").Height(10).Rounded(5).BackgroundColor(new Color(1f, 1f, 1f, 0.1f)).Enter())
                    paper.Box("fill").Width(UnitValue.Percentage(shown * 100f)).Rounded(5)
                        .BackgroundColor(new Color(1f, 0.72f, 0.35f, 1f));
            }
        }

        using (paper.Box("crosshair")
            .PositionType(PositionType.SelfDirected)
            .Width(8).Height(8)
            .Margin(UnitValue.Stretch())
            .IsNotInteractable()
            .Enter())
            paper.Draw((canvas, rect) => canvas.CircleFilled(rect.Min.X + 4f, rect.Min.Y + 4f, 3f, Color.White));
    }
}
```
