// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;

using Xunit;

namespace Prowl.Editor.Test;

public class PanelMaximizerFocusTests
{
    private sealed class TestPanel(string title) : DockPanel
    {
        public override string Title => title;
        public override void OnGUI(Paper paper, float width, float height) { }
    }

    [Fact]
    public void Focus_moves_to_the_maximized_panel_and_back()
    {
        var a = new TestPanel("A");
        var b = new TestPanel("B");
        DockNode leafA = DockNode.Leaf(a);
        DockNode leafB = DockNode.Leaf(b);
        var dock = new DockSpace(DockNode.Split(SplitDirection.Horizontal, 0.5f, leafA, leafB)) { FocusedNode = leafA };
        var maximizer = new PanelMaximizer(dock);

        Assert.True(maximizer.Maximize(a));
        // The stand-in the dock now draws holds the focus, so its tab shows the accent
        Assert.Same(dock.Root, dock.FocusedNode);

        maximizer.Restore();
        Assert.Same(leafA, dock.FocusedNode);
    }

    [Fact]
    public void Maximizing_leaves_focus_on_another_leaf_alone()
    {
        var a = new TestPanel("A");
        var b = new TestPanel("B");
        DockNode leafA = DockNode.Leaf(a);
        DockNode leafB = DockNode.Leaf(b);
        var dock = new DockSpace(DockNode.Split(SplitDirection.Horizontal, 0.5f, leafA, leafB)) { FocusedNode = leafB };
        var maximizer = new PanelMaximizer(dock);

        maximizer.Maximize(a);
        Assert.Same(leafB, dock.FocusedNode);

        maximizer.Restore();
        Assert.Same(leafB, dock.FocusedNode);
    }
}
