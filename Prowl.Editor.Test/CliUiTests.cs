// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;
using System.Text.Json.Nodes;

using Prowl.Cli;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Vector;

using Xunit;

// These tests treat the test thread as the engine's main thread, so they block on workers rather than await,
// which could resume on another thread.
#pragma warning disable xUnit1031

namespace Prowl.Editor.Test;

/// <summary>
/// The ui command against a Paper laid out here, since the harness has no Game view. Clicks and scrolls run through the
/// same simulated input and play mode input handler the Game view feeds a game's UI from.
/// </summary>
public class CliUiTests : EditorTestHarness
{
    private static Paper? s_paper;
    private readonly Paper _paper = new(new NullRenderer(), 1280, 800, new FontAtlasSettings());
    private readonly Scribe.FontFile _font;
    private readonly List<string> _clicked = [];
    private Action<Paper> _tree = _ => { };
    private float _scroll;
    private bool _covered;
    private int _frameMilliseconds = 1;
    private Action? _script;

    [CliCommand("test_ui")]
    internal static Task<object> Ui(CliEditorCommands.UiAction action, string query = "", int? id = null, int depth = 100, float delta = 0f, float deltaX = 0f)
        => CliEditorCommands.RunUi(s_paper ?? throw new CliException("No Paper."), action, query, id, depth, delta, deltaX);

    public CliUiTests()
    {
        CliCommands.Clear();
        foreach (Type type in new[] { typeof(CliEditorCommands), typeof(CliUiTests) })
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                CliCommands.Scan(method);

        using Stream? geist = EditorApplication.GetEmbeddedResource("Geist-Regular.ttf");
        Assert.NotNull(geist);
        _font = new Scribe.FontFile(geist);

        s_paper = _paper;
        Application.IsPlaying = true;
        Input.PushHandler(new GameViewInputHandler(new NullInputHandler()));
    }

    public override void Dispose()
    {
        SimulatedInput.Clear();
        Input.PopHandler();
        Application.IsPlaying = false;
        s_paper = null;
        SetEditor(null);
        CliCommands.Clear();
        base.Dispose();
    }

    // ================================================================
    //  Arguments
    // ================================================================

    [Fact]
    public void UiNeedsPlayModeAndAKnownActionAndTarget()
    {
        Application.IsPlaying = false;
        Assert.Contains("Play mode is not running", Fails("ui"));
        Assert.Contains("Play mode is not running", Fails("ui", "click", "--query", "Play", "--id=-5"));
        string[][] documented =
        [
            ["tree", "--depth", "4"],
            ["query", "Play"],
            ["click", "--query", "Play"],
            ["scroll", "--query", "inventory", "--delta", "-3"],
            ["scroll", "--id", "5", "--deltaX", "-3"],
            ["overflow"],
        ];
        foreach (string[] argv in documented)
            Assert.Contains("Play mode is not running", Fails("ui", argv));
        Assert.Contains("expects Tree|Query|Click|Scroll|Overflow", Fails("ui", "poke"));
        Assert.Contains("expects int", Fails("ui", "--id", "five"));
    }

    [Fact]
    public void ActionsNameTheArgumentTheyMiss()
    {
        Show(_ => { });

        Assert.Contains("--query", Fails("test_ui", "query"));
        Assert.Contains("--id or --query", Fails("test_ui", "click"));
        Assert.Contains("--delta", Fails("test_ui", "scroll", "--query", "list"));
    }

    // ================================================================
    //  Finding the game's UI
    // ================================================================

    [Fact]
    public void UiReadsAndClicksTheGameViewsPaper()
    {
        HostGameView();
        Show(Menu);

        Assert.Equal(["", "menu", "play", "play_label", "quit", "quit_label"], Keys(Result(Run("ui", "tree"))));
        Result(Run("ui", "click", "--query", "Play Game"));
        Assert.Equal(["play"], _clicked);
    }

    [Fact]
    public void UiSaysSoWhenTheGameViewIsBehindAMaximizedPanelOrHasNotDrawn()
    {
        (EditorApplication editor, GameViewPanel game, DockPanel other) = HostGameView();
        Show(Menu);
        Assert.True(editor.IsPanelShowing(game));

        Assert.True(editor.Maximizer.Maximize(other));
        Assert.False(editor.IsPanelShowing(game));
        Assert.True(editor.IsPanelShowing(other));
        Assert.Contains("not showing", Run("ui", "tree").Error);

        Assert.True(editor.Maximizer.Maximize(game));
        Assert.True(editor.IsPanelShowing(game));
        Result(Run("ui", "tree"));

        game.ForgetGamePaper();
        Assert.Contains("has not drawn yet", Run("ui", "tree").Error);
    }

    [Fact]
    public void PlayModeRestartingWhileAScrollSettlesIsAnError()
    {
        (_, GameViewPanel game, _) = HostGameView();
        var next = new Paper(new NullRenderer(), 1280, 800, new FontAtlasSettings());
        Show(List);
        _tree = paper =>
        {
            List(paper);
            if (_scroll > 0f) SetField(game, "_gamePaper", next);
        };

        Assert.Contains("Play mode restarted", Run("ui", "scroll", "--query", "row1", "--delta", "-1").Error);
    }

    [Fact]
    public void PlayModeStoppingWhileAScrollSettlesIsAnError()
    {
        Show(List);
        _tree = paper =>
        {
            List(paper);
            if (_scroll > 0f) Application.IsPlaying = false;
        };

        Assert.Contains("Play mode is not running", Run("test_ui", "scroll", "--query", "row1", "--delta", "-1").Error);
        Assert.Equal(100f, _scroll);
    }

    [Theory]
    [InlineData("click", false)]
    [InlineData("click", true)]
    [InlineData("scroll", false)]
    public void AGameViewCoveredMidCommandIsAnErrorThoughScriptsReadTheInput(string action, bool afterThePress)
    {
        Show(List);
        int downs = 0, ups = 0, turns = 0;
        _script = () =>
        {
            if (Input.GetMouseButtonDown(0)) downs++;
            if (Input.GetMouseButtonUp(0)) ups++;
            if (Input.MouseWheelDelta != 0f) turns++;
            if (afterThePress ? downs > 0 && !Input.GetMouseButtonDown(0) : SimulatedInput.Pointer != null) _covered = true;
        };

        Assert.Contains("did not take the input", Run("test_ui", action, "--query", "row1", "--delta", "-1").Error);
        Assert.Equal(action == "click" ? (1, 1, 0) : (0, 0, 1), (downs, ups, turns));
        Assert.Empty(_clicked);
        Assert.Equal(0f, _scroll);
    }

    [Fact]
    public void AStepIsAFrameThePausedWorldRan()
    {
        Scene world = Scene.Main;
        void Frame()
        {
            Time.AdvanceFrame(1f / 60f);
            world.Tick(1f / 60f);
        }

        Frame();
        Assert.True(world.RanThisFrame);
        world.Paused = true;
        Frame();
        Assert.False(world.RanThisFrame);
        world.RequestStep();
        Assert.False(world.RanThisFrame);
        Frame();
        Assert.True(world.RanThisFrame);
        Assert.False(world.IsStepPending);
        Frame();
        Assert.False(world.RanThisFrame);
    }

    [Fact]
    public void PlayModeStoppingBeforeTheUiIsReadIsAnError()
    {
        HostGameView();
        Show(Menu);

        Task<object> run = CliEditorCommands.Ui(CliEditorCommands.UiAction.Tree);
        Assert.False(run.IsCompleted);
        Application.IsPlaying = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!run.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            CliServer.PumpContinuations();
            Thread.Sleep(1);
        }

        Assert.Contains("Play mode is not running", Assert.IsType<CliException>(run.Exception?.InnerException).Message);
    }

    [Theory]
    [InlineData("click")]
    [InlineData("scroll")]
    public void PlayModeStoppingBeforeTheInputLandsIsAnError(string action)
    {
        Show(List);
        _tree = paper =>
        {
            List(paper);
            if (SimulatedInput.Pointer != null) Application.IsPlaying = false;
        };

        Assert.Contains("Play mode is not running", Run("test_ui", action, "--query", "row1", "--delta", "-1").Error);
        Assert.Equal(0f, _scroll);
        Assert.Empty(_clicked);
        Assert.False(SimulatedInput.Busy);
    }

    // ================================================================
    //  Tree and query
    // ================================================================

    [Fact]
    public void TreeListsElementsWithDepthTextAndBounds()
    {
        Show(Menu);

        JsonObject tree = Ok("test_ui", "tree");
        Assert.Equal("[1280,800]", Json(tree["viewport"]));
        Assert.Equal(["", "menu", "play", "play_label", "quit", "quit_label"], Keys(tree));
        Assert.Equal([0, 1, 2, 3, 2, 3], Elements(tree).Select(e => (int)At(e, "depth")));

        JsonObject label = Named(tree, "play_label");
        Assert.Equal("Play Game", label["text"]?.GetValue<string>());
        Assert.Equal("[110,60,180,30]", Json(label["bounds"]));
        Assert.False(label.ContainsKey("visible"));
    }

    [Fact]
    public void TreeStartsAtAnIdStopsAtADepthAndKeepsOnlyMatchingBranches()
    {
        Show(Menu);
        JsonObject tree = Ok("test_ui", "tree");

        JsonObject shallow = Ok("test_ui", "tree", "--depth", "1");
        Assert.Equal(["", "menu"], Keys(shallow));
        Assert.Equal(2, At(Named(shallow, "menu"), "childCount"));

        Assert.Equal(["play", "play_label"], Keys(Ok("test_ui", "tree", $"--id={Id(tree, "play")}")));
        Assert.Equal(["", "menu", "quit", "quit_label"], Keys(Ok("test_ui", "tree", "--query", "QUIT")));
        Assert.Contains("No element with id 12345", Fails("test_ui", "tree", "--id", "12345"));
    }

    [Fact]
    public void TreeDoesNotCountTheDevToolsAmongTheChildren()
    {
        _paper.DevTools.Enabled = true;
        _paper.DevTools.Font = _font;
        _paper.SetKeyState(PaperKey.F12, true);
        Show(Menu);

        JsonObject root = Assert.Single(Elements(Ok("test_ui", "tree", "--depth", "0")));
        Assert.Equal(1, At(root, "childCount"));
        Assert.Equal(["", "__dt_appviewport"], Keys(Ok("test_ui", "tree", "--depth", "1")));
    }

    [Fact]
    public void TreeOfADeepUiStillSerializes()
    {
        Show(paper =>
        {
            var scopes = new Stack<IDisposable>();
            for (int i = 0; i < 90; i++) scopes.Push(paper.Box("level", i).Enter());
            while (scopes.Count > 0) scopes.Pop().Dispose();
        });

        Assert.Equal(91, Elements(Ok("test_ui", "tree")).Count);
    }

    [Fact]
    public void QueryMatchesTextAndKeysIgnoringCaseAndReportsWhatShows()
    {
        Show(paper =>
        {
            Menu(paper);
            using (Place(paper, "clipper", 600, 0, 100, 100).Clip().Enter())
                Place(paper, "game_badge", 80, 0, 50, 20);
            Place(paper, "game_hidden", 0, 0, 50, 20).Visible(false);
        });

        JsonObject found = Ok("test_ui", "query", "GAME");
        Assert.Equal(["play_label", "game_badge", "game_hidden"], Keys(found));
        Assert.Equal(3, At(found, "count"));
        Assert.Equal("[680,0,20,20]", Json(Named(found, "game_badge")["visibleBounds"]));
        Assert.False(Named(found, "game_hidden")["visible"]?.GetValue<bool>());
        Assert.Equal(0, At(Ok("test_ui", "query", "nothing like it"), "count"));
    }

    // ================================================================
    //  Click
    // ================================================================

    [Fact]
    public void ClickPressesTheButtonAroundALabel()
    {
        Show(Menu);

        JsonObject result = Drive("click", "--query", "play game");
        Assert.Equal(["play"], _clicked);
        Assert.Equal("play_label", result["element"]?["key"]?.GetValue<string>());
        Assert.Equal("play", result["hit"]?["key"]?.GetValue<string>());
        Assert.Equal("[200,75]", Json(result["at"]));

        Drive("click", $"--id={Id(Ok("test_ui", "tree"), "quit")}");
        Assert.Equal(["play", "quit"], _clicked);
    }

    [Fact]
    public void ClickLandsOnTheShowingPartOfAMovedAndHalfClippedElement()
    {
        Show(paper =>
        {
            using (Place(paper, "panel", 100, 100, 100, 100).Translate(300, 0).Clip().Enter())
                Button(paper, "half", 80, 0, 100, 40);
        });

        Assert.Equal("[490,120]", Json(Drive("click", "--query", "half")["at"]));
        Assert.Equal(["half"], _clicked);
    }

    [Fact]
    public void ClickPicksAPixelInsideAThinElement()
    {
        Show(paper =>
        {
            Button(paper, "between", 10.6f, 0, 0.6f, 50);
            Button(paper, "left", 21, 0, 1, 50);
            Button(paper, "right", 22, 0, 1, 50);
            Button(paper, "sliver", 30.2f, 0, 0.6f, 50);
        });

        Assert.Equal("[11,25]", Json(Drive("click", "--query", "between")["at"]));
        Assert.Equal("[21,25]", Json(Drive("click", "--query", "left")["at"]));
        Assert.Equal("[22,25]", Json(Drive("click", "--query", "right")["at"]));
        Assert.Equal(["between", "left", "right"], _clicked);
        Assert.Contains("Too little of", Fails("test_ui", "click", "--query", "sliver"));
    }

    [Fact]
    public void ClickPrefersAFullMatchAndAsksWhichWhenSeveralFit()
    {
        Show(paper =>
        {
            Button(paper, "save", 0, 0, 50, 50);
            Button(paper, "save_as", 100, 0, 50, 50);
            Button(paper, "save_all", 200, 0, 50, 50);
        });

        Drive("click", "--query", "save");
        Assert.Equal(["save"], _clicked);

        string error = Fails("test_ui", "click", "--query", "save_");
        Assert.Contains("2 elements match", error);
        Assert.Contains($"{Id(Ok("test_ui", "tree"), "save_all")} (save_all)", error);
        Assert.Contains("No visible element", Fails("test_ui", "click", "--query", "load"));
    }

    [Fact]
    public void ClickRefusesWhatAPlayerCouldNotClick()
    {
        Show(paper =>
        {
            Button(paper, "covered", 0, 0, 50, 50);
            Place(paper, "modal", 0, 0, 400, 400).Layer(Layer.Overlay);
            Button(paper, "hidden", 500, 0, 50, 50).Visible(false);
            Button(paper, "offscreen", 1300, 0, 50, 50);
            List(paper);
        });
        JsonObject tree = Ok("test_ui", "tree");

        Assert.Contains("(covered) is covered by", Fails("test_ui", "click", "--query", "covered"));
        Assert.Contains("is hidden", Fails("test_ui", "click", $"--id={Id(tree, "hidden")}"));
        Assert.EndsWith("(offscreen) is out of view.", Fails("test_ui", "click", "--query", "offscreen"));
        Assert.Contains($"is out of view. Scroll {Id(tree, "list")} (list) first", Fails("test_ui", "click", "--query", "row9"));
        Assert.Empty(_clicked);
        Assert.False(SimulatedInput.Busy);
    }

    [Fact]
    public void ClickNamesTheDevToolsWhenTheyAreInTheWay()
    {
        _paper.DevTools.Enabled = true;
        _paper.DevTools.Font = _font;
        _paper.SetKeyState(PaperKey.F12, true);
        Show(paper =>
        {
            Button(paper, "popup", 0, 700, 100, 50).Layer(Layer.Overlay);
            Button(paper, "label", 0, 0, 100, 50).IsNotInteractable();
        });

        Assert.Contains("(popup) is covered by DevTools at [50, 725]", Fails("test_ui", "click", "--query", "popup"));
    }

    [Fact]
    public void ClickSaysSoWhenTheGameIsPaused()
    {
        Show(Menu);
        Scene.Main.Paused = true;
        try { Assert.Contains("paused", Fails("test_ui", "click", "--query", "play")); }
        finally { Scene.Main.Paused = false; }
    }

    // ================================================================
    //  Scroll
    // ================================================================

    [Fact]
    public void ScrollBringsARowIntoViewForAClick()
    {
        Show(List);

        JsonObject result = Drive("scroll", "--query", "row1", "--delta", "-3");
        Assert.Equal(300f, _scroll);
        Assert.Equal("row1", result["element"]?["key"]?.GetValue<string>());
        Assert.Equal("[600,-200,200,100]", Json(result["element"]?["bounds"]));

        Drive("click", "--query", "row4");
        Assert.Equal(["row4"], _clicked);

        Drive("scroll", "--query", "list", "--delta", "1");
        Assert.Equal(200f, _scroll);
    }

    [Fact]
    public void ScrollReportsNoElementOnceItsRowIsNoLongerMade()
    {
        // Only the rows in view are made.
        void Rows(Paper paper)
        {
            using (Place(paper, "list", 600, 0, 200, 300).Clip().OnScroll(e => _scroll = Math.Clamp(_scroll - e.Delta * 100, 0, 700)).Enter())
                for (int i = 0; i < 10; i++)
                    if (i * 100 - _scroll is > -100 and < 300)
                        Button(paper, $"row{i}", 0, i * 100 - _scroll, 200, 100);
        }
        Show(Rows);

        JsonObject result = Drive("scroll", "--query", "row1", "--delta", "-3");
        Assert.Equal(300f, _scroll);
        Assert.Null(result["element"]);
        Assert.Equal("row1", result["hit"]?["key"]?.GetValue<string>());
    }

    [Fact]
    public void ScrollTurnsTheWheelSideways()
    {
        var turned = new List<Float2>();
        Show(paper => Place(paper, "strip", 0, 0, 100, 100).OnScroll(e => turned.Add(new Float2(e.DeltaX, e.Delta))));

        Drive("scroll", "--query", "strip", "--deltaX", "-2");

        Assert.Equal([new Float2(-2, 0)], turned);
    }

    [Fact]
    public void InputLandsWhereAimedHoweverSlowlyTheGameRuns()
    {
        Show(List);
        _frameMilliseconds = 350;

        Drive("click", "--query", "row1");
        Assert.Equal(["row1"], _clicked);

        Drive("scroll", "--query", "list", "--delta", "-1");
        Assert.Equal(100f, _scroll);
    }

    // ================================================================
    //  Simulated input
    // ================================================================

    [Fact]
    public void ASecondAimedInputIsRefusedAndLeavesTheFirstOnTarget()
    {
        Show(List);
        List<string> refused = [];
        _tree = paper =>
        {
            List(paper);
            if (SimulatedInput.Pointer == null || refused.Count > 0) return;
            // Called directly, since the server is busy with the click this frame is part of.
            foreach (Task<object> second in new[]
            {
                CliEditorCommands.RunUi(paper, CliEditorCommands.UiAction.Click, "row2", null, 0, 0f, 0f),
                CliEditorCommands.RunUi(paper, CliEditorCommands.UiAction.Scroll, "list", null, 0, -1f, 0f),
                CliEditorCommands.InputCommand(CliEditorCommands.InputAction.Mouse, position: "[700,250]"),
            })
                refused.Add(second.Exception?.InnerException?.Message ?? "");
        };

        Assert.Equal("[700,50]", Json(Drive("click", "--query", "row0")["at"]));
        Assert.Equal(3, refused.Count);
        Assert.All(refused, error => Assert.Contains("Another click or scroll is still in progress", error));
        Assert.Equal(["row0"], _clicked);
        Assert.Equal(0f, _scroll);

        Drive("click", "--query", "row2");
        Assert.Equal(["row0", "row2"], _clicked);
    }

    [Fact]
    public void ThePointerIsLetGoOnceTheInputIsDone()
    {
        Show(List);

        Drive("click", "--query", "row1");
        Assert.Null(PointerInGameplay());
        Drive("scroll", "--query", "list", "--delta", "-1");
        Assert.Null(PointerInGameplay());
    }

    [Fact]
    public void ThePointerIsOnlyThereForGameplay()
    {
        SimulatedInput.PressButton(0, 60, new Int2(5, 6));

        Assert.Null(SimulatedInput.Pointer);
        Assert.Equal(new Int2(5, 6), PointerInGameplay());
        SimulatedInput.Clear();
        Assert.Null(PointerInGameplay());
    }

    [Fact]
    public void InputNothingReadsIsGivenUpOnAndLeavesOtherInputAlone()
    {
        Show(List);
        SimulatedInput.Hold key = SimulatedInput.Press(KeyCode.W, 60);
        SimulatedInput.Hold button = SimulatedInput.PressButton(1, 0);
        _tree = paper =>
        {
            List(paper);
            if (SimulatedInput.Pointer == new Int2(700, 150)) Scene.Main.Paused = true;
        };

        try { Assert.Contains("did not take the input", Run("test_ui", "scroll", "--query", "list", "--delta", "-1").Error); }
        finally { Scene.Main.Paused = false; }

        Assert.True(button.Finished);
        Assert.False(button.ReachedUI);
        Assert.Null(PointerInGameplay());
        Assert.False(key.Finished);
        Assert.True(InGameplay(() => Input.GetKey(KeyCode.W)));

        // Nothing is left over to scroll the list once the game runs again.
        _tree = List;
        for (int i = 0; i < 5; i++) Step();
        Assert.Equal(0f, _scroll);
    }

    [Fact]
    public void InputWaitsOnlyForWhatItSent()
    {
        Show(List);
        SimulatedInput.Hold key = SimulatedInput.Press(KeyCode.W, 60);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Result(Run("input", "mouse", "--position", "[700,50]"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"Took {clock.Elapsed}");
        Assert.Equal(["row0"], _clicked);
        Assert.False(key.Finished);

        Result(Run("input", "look", "--delta", "[1,0]", "--seconds", "0.05"));
        Assert.False(key.Finished);
    }

    [Fact]
    public void InputThatIsReplacedIsFinishedWithoutReachingTheUI()
    {
        SimulatedInput.Hold[] first = [SimulatedInput.Press(KeyCode.W, 60), SimulatedInput.PressButton(0, 60),
            SimulatedInput.Scroll(new Float2(0, 1), Int2.Zero), SimulatedInput.Look(Float2.One, 60)];
        SimulatedInput.Hold[] second = [SimulatedInput.Press(KeyCode.W, 60), SimulatedInput.PressButton(0, 60),
            SimulatedInput.Scroll(new Float2(0, 1), Int2.Zero), SimulatedInput.Look(Float2.One, 60)];

        Assert.All(first, hold => Assert.True(hold is { Finished: true, ReachedUI: false }));
        Assert.All(second, hold => Assert.False(hold.Finished));
        SimulatedInput.Clear();
        Assert.All(second, hold => Assert.True(hold is { Finished: true, ReachedUI: false }));
    }

    // ================================================================
    //  Overflow
    // ================================================================

    [Fact]
    public void OverflowWalksTheTreeOnce()
    {
        Show(paper => { for (int i = 0; i < 1000; i++) paper.Box("item", i).PositionType(PositionType.SelfDirected).Position(0, 0).Size(1); });
        static long Allocated(Action action)
        {
            action();
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        long walk = Allocated(() => _paper.CaptureLayout());
        long command = Allocated(() => CliEditorCommands.RunUi(_paper, CliEditorCommands.UiAction.Overflow, "", null, 0, 0f, 0f));
        Assert.InRange(command, walk, walk * 3 / 2);
    }

    [Fact]
    public void OverflowReportsPixelsPastTheViewportAndClips()
    {
        void Hud(Paper paper)
        {
            Place(paper, "minimap", 1200, 0, 200, 200);
            using (Place(paper, "card", 0, 300, 100, 50).Clip().Enter())
                Place(paper, "title", 10, -5, 120, 20);
            List(paper);
        }

        Show(Hud);
        JsonObject sweep = Ok("test_ui", "overflow");
        Assert.Equal("[1280,800]", Json(sweep["viewport"]));
        Assert.Equal(["minimap", "title"], Keys(sweep));
        Assert.Equal("{\"right\":120}", Json(Named(sweep, "minimap")["overflow"]));
        Assert.Equal("[0,0,1280,800]", Json(Named(sweep, "minimap")["clip"]));
        Assert.Equal("{\"top\":5,\"right\":30}", Json(Named(sweep, "title")["overflow"]));
        Assert.Equal("[0,300,100,50]", Json(Named(sweep, "title")["clip"]));

        _paper.SetResolution(1920, 1080);
        Show(Hud);
        sweep = Ok("test_ui", "overflow");
        Assert.Equal("[1920,1080]", Json(sweep["viewport"]));
        Assert.Equal(["title"], Keys(sweep));
    }

    // ================================================================
    //  Scenes and helpers
    // ================================================================

    private void Menu(Paper paper)
    {
        using (Place(paper, "menu", 100, 50, 200, 200).Enter())
        {
            using (Button(paper, "play", 0, 0, 200, 50).Enter())
                Place(paper, "play_label", 10, 10, 180, 30).Text("Play Game", _font).IsNotInteractable();
            using (Button(paper, "quit", 0, 60, 200, 50).Enter())
                Place(paper, "quit_label", 10, 10, 180, 30).Text("Quit", _font).IsNotInteractable();
        }
    }

    // Ten rows of 100 in a view of 300, scrolled 100 for each wheel click.
    private void List(Paper paper)
    {
        using (Place(paper, "list", 600, 0, 200, 300).Clip().OnScroll(e => _scroll = Math.Clamp(_scroll - e.Delta * 100, 0, 700)).Enter())
        using (Place(paper, "content", 0, -_scroll, 200, 1000).Enter())
            for (int i = 0; i < 10; i++)
                Button(paper, $"row{i}", 0, i * 100, 200, 100);
    }

    private ElementBuilder Button(Paper paper, string key, float x, float y, float width, float height)
        => Place(paper, key, x, y, width, height).OnClick(_ => _clicked.Add(key));

    private static ElementBuilder Place(Paper paper, string key, float x, float y, float width, float height)
        => paper.Box(key).PositionType(PositionType.SelfDirected).Position(x, y).Size(width, height);

    private void Show(Action<Paper> tree)
    {
        _tree = tree;
        Frame();
    }

    // One frame of the game's UI, reading input the way the Game view does. PaperInputBridge needs a window, so the
    // pointer is passed on here.
    private void Frame()
    {
        Application.IsGameplayExecuting = !Scene.Main.Paused;
        try
        {
            if (SimulatedInput.Pointer is { } at) _paper.SetPointerPosition(at.X, at.Y);
            else _paper.SetPointerAbsent();
            _paper.SetPointerState(PaperMouseBtn.Left, _paper.PointerPos.X, _paper.PointerPos.Y, Input.GetMouseButton(0), false);
            _paper.SetPointerWheel(Input.MouseWheelDelta);
            _paper.SetPointerWheelX(Input.MouseWheelDeltaX);
            _paper.BeginFrame(Time.UnscaledDeltaTime);
            _tree(_paper);
            _paper.EndFrame();
            if (Application.IsGameplayExecuting) SimulatedInput.MarkReachedUI();
        }
        finally { Application.IsGameplayExecuting = false; }
    }

    private static T InGameplay<T>(Func<T> read)
    {
        Application.IsGameplayExecuting = true;
        try { return read(); }
        finally { Application.IsGameplayExecuting = false; }
    }

    private static Int2? PointerInGameplay() => InGameplay(() => SimulatedInput.Pointer);

    // An editor with just a dock, the Game view beside another panel, showing the Paper laid out here.
    private (EditorApplication, GameViewPanel, DockPanel) HostGameView()
    {
        var game = new GameViewPanel();
        var other = new OtherPanel();
        var dock = new DockSpace(DockNode.Split(SplitDirection.Horizontal, 0.5f, DockNode.Leaf(game), DockNode.Leaf(other)));
        var editor = new EditorApplication();
        SetField(editor, "_dockSpace", dock);
        SetField(editor, "_panelMaximizer", new PanelMaximizer(dock));
        SetField(game, "_gamePaper", _paper);
        SetEditor(editor);
        return (editor, game, other);
    }

    private static void SetField(object target, string name, object value)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(target, value);
    }

    private static void SetEditor(EditorApplication? editor)
        => typeof(EditorApplication).GetProperty(nameof(EditorApplication.Instance))?.SetValue(null, editor);

    private sealed class OtherPanel : DockPanel
    {
        public override string Title => "Other";
        public override void OnGUI(Paper paper, float width, float height) { }
    }

    // One editor frame, in the order the editor runs them.
    private void Step()
    {
        Time.AdvanceFrame(1f / 60f);
        MainThreadContext.Current?.Pump();
        if (_script is { } script) InGameplay(() => { script(); return 0; });
        SimulatedInput.Tick();
        CliServer.PumpContinuations();
        if (!_covered) Frame();
    }

    private JsonObject Drive(params string[] argv) => Result(Run("test_ui", argv));

    // Runs a command that waits for input to play out, drawing frames until it is done.
    private CliRunResponse Run(string command, params string[] argv)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        MainThreadContext.Install();
        try
        {
            Task<CliRunResponse> run = Task.Run(() => CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv], TimeoutSeconds = 20 }));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!run.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                Step();
                Thread.Sleep(_frameMilliseconds);
            }
            Assert.True(run.IsCompleted);
            return run.Result;
        }
        finally
        {
            MainThreadContext.Uninstall();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static JsonObject Ok(string command, params string[] argv)
        => Result(CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] }));

    private static string Fails(string command, params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });
        Assert.False(response.Ok, $"{command} should have failed");
        return response.Error ?? "";
    }

    // Read back from text, as the CLI gets it.
    private static JsonObject Result(CliRunResponse response)
    {
        Assert.True(response.Ok, response.Error);
        string text = System.Text.Json.JsonSerializer.Serialize(response, CliProtocol.Json);
        return Assert.IsType<JsonObject>(System.Text.Json.JsonSerializer.Deserialize<CliRunResponse>(text, CliProtocol.Json)?.Result);
    }

    private static List<JsonObject> Elements(JsonObject result) => [.. (result["elements"] as JsonArray ?? []).OfType<JsonObject>()];

    private static IEnumerable<string> Keys(JsonObject result) => Elements(result).Select(e => e["key"]?.GetValue<string>() ?? "");

    private static JsonObject Named(JsonObject result, string key) => Elements(result).Single(e => e["key"]?.GetValue<string>() == key);

    private static double At(JsonObject node, string name) => node[name]?.GetValue<double>() ?? throw new KeyNotFoundException(name);

    private static int Id(JsonObject result, string key) => (int)At(Named(result, key), "id");

    private static string Json(JsonNode? node) => node?.ToJsonString() ?? "null";

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls) { }
    }
}
