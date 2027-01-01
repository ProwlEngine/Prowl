// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Editor;

public static partial class CliEditorCommands
{
    // ================================================================
    //  Game UI
    // ================================================================

    public enum UiAction { Tree, Query, Click, Scroll, Overflow }

    [CliCommand("ui", "Reads and drives the running game's Paper UI: tree and query list elements, click and scroll use the real pointer on one, overflow lists those cut off by the viewport or a clipping parent")]
    public static async Task<object> Ui(
        [CliArg("action")] UiAction action = UiAction.Tree,
        [CliArg("query", "Text or key to look for, ignoring case. For click and scroll a full match wins over a partial one. For tree, keeps the branches that hold a match")] string query = "",
        [CliArg("id", "Element id from an earlier result, to click or scroll, or to start the tree at. Ids last until the game restarts")] int? id = null,
        [CliArg("depth", "Levels to descend for tree")] int depth = 100,
        [CliArg("delta", "Wheel clicks for scroll. Negative scrolls down")] float delta = 0f,
        [CliArg("deltaX", "Sideways wheel clicks for scroll. Negative scrolls right")] float deltaX = 0f)
    {
        RequirePlaying();

        // The UI is laid out as the view draws, so wait for a frame or two that include the last change.
        await CliServer.NextFrame();
        await CliServer.NextFrame();
        RequirePlaying();

        if (EditorApplication.Instance is not { } editor || editor.FindOpenPanel<GameViewPanel>() is not { GamePaper: { } paper } panel || !editor.IsPanelShowing(panel))
            throw new CliException("The game view is not showing or has not drawn yet. If it is not showing, open it with 'menu --path Window/Game'; if it is, try again.");
        object result = await RunUi(paper, action, query, id, depth, delta, deltaX);
        if (panel.GamePaper != paper) throw new CliException("Play mode restarted before the command was done, so its result is about UI that is gone.");
        return result;
    }

    /// <summary> Runs a ui action against a Paper that has laid out a frame. </summary>
    internal static async Task<object> RunUi(Paper paper, UiAction action, string query, int? id, int depth, float delta, float deltaX)
    {
        float[] viewport = [paper.Width, paper.Height];
        if (action == UiAction.Overflow)
        {
            const float Rounding = 0.5f;
            List<PaperOverflow> overflows = paper.FindOverflows(Rounding);
            return new { viewport, count = overflows.Count, elements = overflows.Select(UiOverflow).ToList() };
        }

        List<PaperElement> elements = paper.CaptureLayout();
        switch (action)
        {
            case UiAction.Tree:
                List<JsonObject> tree = UiTree(elements, query, id, Math.Max(0, depth));
                return new { viewport, count = tree.Count, elements = tree };
            case UiAction.Query:
                List<int> found = UiMatches(elements, Require(query, "query"));
                return new { viewport, count = found.Count, elements = found.Select(i => UiNode(elements[i])).ToList() };
        }

        if (action == UiAction.Scroll && delta == 0f && deltaX == 0f) throw new CliException("Give --delta or --deltaX.");
        if (EditorApplication.IsPlayPaused) throw new CliException("The game is paused, so it takes no input. Run 'play --action resume' first.");

        RequireFreePointer();

        int index = UiFind(elements, query, id);
        (Int2 at, PaperElement hit) = UiAim(paper, elements, index);
        JsonObject? element = UiNode(elements[index]);
        long since = LogHistory.NextSeq;

        // Input nothing reads ends by itself, well before the wait does.
        SimulatedInput.Hold input = action == UiAction.Click
            ? SimulatedInput.PressButton(0, 0.1, at)
            : SimulatedInput.Scroll(new Float2(deltaX, delta), at);
        await CliServer.WaitUntil(() => input.Finished, TimeSpan.FromSeconds(10));
        RequirePlaying();
        if (!input.ReachedUI)
            throw new CliException("The game's UI did not take the input. It may be paused, the game view hidden, or other input sent meanwhile.");

        if (action == UiAction.Scroll)
        {
            // Scroll views ease into place, so where things are is only worth reporting once they stop.
            List<Rect> last = [];
            await CliServer.WaitUntil(() =>
            {
                List<Rect> now = [.. paper.CaptureLayout().Select(e => e.Bounds)];
                bool still = now.SequenceEqual(last);
                last = now;
                return still;
            }, TimeSpan.FromSeconds(1));
            RequirePlaying();

            // A list that only makes the rows in view no longer has one that scrolled away.
            int targetId = elements[index].ID;
            elements = paper.CaptureLayout();
            index = elements.FindIndex(e => e.ID == targetId);
            element = index >= 0 ? UiNode(elements[index]) : null;
        }

        return new
        {
            element,
            at = new[] { at.X, at.Y },
            hit = UiNode(hit),
            errors = ErrorsSince(since),
        };
    }

    // A flat list with depths rather than nested objects, since UI nests deeper than JSON readers allow by default.
    private static List<JsonObject> UiTree(List<PaperElement> elements, string query, int? id, int depth)
    {
        int start = id is { } wanted ? UiFindId(elements, wanted) : 0;
        HashSet<int>? kept = null;
        if (query.Length > 0)
        {
            kept = [];
            foreach (int match in UiMatches(elements, query))
                for (int i = match; i >= 0 && kept.Add(i); i = elements[i].Parent) { }
        }

        var nodes = new List<JsonObject>();
        for (int i = start; i < elements.Count; i++)
        {
            int level = elements[i].Depth - elements[start].Depth;
            if (i > start && level <= 0) break;
            if (level > depth || kept?.Contains(i) == false) continue;

            JsonObject node = UiNode(elements[i]);
            node["depth"] = level;
            int children = 0;
            if (level == depth)
            {
                for (int j = i + 1; j < elements.Count && elements[j].Depth > elements[i].Depth; j++)
                    if (elements[j].Parent == i) children++;
            }
            if (children > 0) node["childCount"] = children;
            nodes.Add(node);
        }
        return nodes;
    }

    private static List<int> UiMatches(List<PaperElement> elements, string query)
        => [.. Enumerable.Range(0, elements.Count).Where(i =>
            elements[i].Key.Contains(query, StringComparison.OrdinalIgnoreCase) || elements[i].Text.Contains(query, StringComparison.OrdinalIgnoreCase))];

    private static int UiFindId(List<PaperElement> elements, int id)
    {
        int index = elements.FindIndex(e => e.ID == id);
        return index >= 0 ? index : throw new CliException($"No element with id {id} is in the UI now. Look it up again with 'ui --action query'.");
    }

    /// <summary> The one element an id or query means. Hidden elements only answer to their id. </summary>
    private static int UiFind(List<PaperElement> elements, string query, int? id)
    {
        if (id is { } wanted) return UiFindId(elements, wanted);
        if (query.Length == 0) throw new CliException("Give --id or --query.");

        List<int> matches = [.. UiMatches(elements, query).Where(i => elements[i].Visible)];
        List<int> exact = [.. matches.Where(i =>
            elements[i].Key.Equals(query, StringComparison.OrdinalIgnoreCase) || elements[i].Text.Equals(query, StringComparison.OrdinalIgnoreCase))];
        if (exact.Count > 0) matches = exact;

        // A button and the label in it often both match. They are the same target, so the inner one stands for both.
        List<int> targets = [.. matches.Where(i => !matches.Any(other => UiIsInside(elements, other, i)))];
        return targets.Count switch
        {
            1 => targets[0],
            0 => throw new CliException($"No visible element has '{query}' in its text or key."),
            _ => throw new CliException($"{targets.Count} elements match '{query}'. Pick one with --id: {string.Join(", ", targets.Take(20).Select(i => UiName(elements[i])))}{(targets.Count > 20 ? ", ..." : "")}"),
        };
    }

    private static bool UiIsInside(List<PaperElement> elements, int index, int ancestor)
    {
        for (int i = elements[index].Parent; i >= 0; i = elements[i].Parent)
            if (i == ancestor) return true;
        return false;
    }

    /// <summary> The pixel to put the pointer on for an element, in the middle of what shows of it, and what takes the pointer there. </summary>
    private static (Int2 At, PaperElement Hit) UiAim(Paper paper, List<PaperElement> elements, int index)
    {
        PaperElement element = elements[index];
        if (!element.Visible) throw new CliException($"{UiName(element)} is hidden.");

        Rect shown = element.VisibleBounds;
        if (shown.Size.X <= 0f || shown.Size.Y <= 0f)
        {
            int scroller = element.Parent;
            while (scroller >= 0 && !(elements[scroller].Clips && elements[scroller].Scrolls)) scroller = elements[scroller].Parent;
            throw new CliException($"{UiName(element)} is out of view{(scroller >= 0 ? $". Scroll {UiName(elements[scroller])} first" : "")}.");
        }

        // A pixel on an edge two elements share goes to the later one, so the last one here is short of the far edge.
        int firstX = (int)MathF.Ceiling(shown.Min.X), firstY = (int)MathF.Ceiling(shown.Min.Y);
        int lastX = (int)MathF.Ceiling(shown.Max.X) - 1, lastY = (int)MathF.Ceiling(shown.Max.Y) - 1;
        if (lastX < firstX || lastY < firstY) throw new CliException($"Too little of {UiName(element)} shows to put the pointer on.");

        var at = new Int2(Math.Clamp((int)MathF.Round(shown.Center.X), firstX, lastX), Math.Clamp((int)MathF.Round(shown.Center.Y), firstY, lastY));
        ElementHandle under = paper.ElementAt(new Float2(at.X, at.Y));
        if (!under.IsValid) throw new CliException($"Nothing takes the pointer at {UiName(element)}.");

        // The DevTools' elements take the pointer but are left out of the captured ones.
        int hit = elements.FindIndex(e => e.ID == under.Data.ID);
        if (hit < 0) throw new CliException($"{UiName(element)} is covered by DevTools at [{at.X}, {at.Y}].");

        // A label lets the pointer through to the button around it, and a button's icon passes its click on to the button.
        if (hit != index && !UiIsInside(elements, hit, index) && !UiIsInside(elements, index, hit))
            throw new CliException($"{UiName(element)} is covered by {UiName(elements[hit])} at [{at.X}, {at.Y}].");
        return (at, elements[hit]);
    }

    private static string UiName(PaperElement element)
        => $"{element.ID} ({(element.Key.Length > 0 ? element.Key : "root")}{(element.Text.Length > 0 ? $" '{element.Text}'" : "")})";

    private static JsonObject UiNode(PaperElement element)
    {
        var node = new JsonObject { ["id"] = element.ID };
        if (element.Key.Length > 0) node["key"] = CliCommands.ToJson(element.Key);
        if (element.Text.Length > 0) node["text"] = CliCommands.ToJson(element.Text);
        node["bounds"] = UiRect(element.Bounds);
        if (!element.Visible) node["visible"] = false;
        else if (element.VisibleBounds != element.Bounds) node["visibleBounds"] = UiRect(element.VisibleBounds);
        if (element.Clips) node["clips"] = true;
        if (element.Scrolls) node["scrolls"] = true;
        return node;
    }

    private static JsonObject UiOverflow(PaperOverflow overflow)
    {
        JsonObject node = UiNode(overflow.Element);
        node["clip"] = UiRect(overflow.Element.Clip);
        var sides = new JsonObject();
        foreach ((string side, float pixels) in new[] { ("left", overflow.Left), ("top", overflow.Top), ("right", overflow.Right), ("bottom", overflow.Bottom) })
            if (pixels > 0f) sides[side] = CliCommands.ToJson(MathF.Round(pixels, 1));
        node["overflow"] = sides;
        return node;
    }

    // [x, y, width, height]
    private static JsonNode? UiRect(Rect rect)
        => CliCommands.ToJson(new[] { rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y }.Select(v => MathF.Round(v, 1)));
}
