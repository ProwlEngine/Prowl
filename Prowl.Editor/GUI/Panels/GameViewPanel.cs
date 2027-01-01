using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.GUI;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Spatial;

using Color = System.Drawing.Color;
// Aliased to avoid clashing with Prowl.PaperUI types used elsewhere in this file.

namespace Prowl.Editor.GUI.Panels;

public enum GameViewOnPlay { Focus, Maximize, Nothing }
public enum PauseOnLog { Off, ErrorsAndExceptions, ExceptionsOnly }
public enum ScriptChangesDuringPlay { HotReload, StopPlaying, WaitUntilStopped }

/// <summary>What entering, running and leaving play mode does in the editor.</summary>
[EditorPreferences("Play Mode", EditorIcons.Play, order: 25)]
public sealed class PlayModePreferences : EditorPreferences
{
    [Tooltip("Saves the open scene before play starts. An untitled scene is not saved.")]
    public bool SaveSceneOnPlay;

    [Tooltip("What the Game view does when play starts.")]
    public GameViewOnPlay GameViewOnPlay = GameViewOnPlay.Focus;

    [Tooltip("Dims the editor around the Game view and rings it while the game runs.")]
    public bool SpotlightGameView = true;

    [Tooltip("How dark the editor around the Game view gets while playing.")]
    [Range(0, 1)] public float SpotlightDim = 0.3f;

    public bool ClearConsoleOnPlay;
    public bool ClearConsoleOnBuild;

    [Tooltip("Pauses the game when it logs an error or exception.")]
    public PauseOnLog PauseOn = PauseOnLog.Off;

    [Tooltip("What happens when scripts change while the game is playing.")]
    public ScriptChangesDuringPlay ScriptChanges = ScriptChangesDuringPlay.HotReload;

    [Tooltip("Keeps edit mode undo history through play, instead of clearing it when play starts and stops.")]
    public bool KeepUndoHistory;
}

/// <summary>How the game image is sized inside the Game view.</summary>
public enum GameViewScale { Fit, PixelPerfect, Zoom }

public class GameViewPanel : DockPanel
{
    [MenuItem("Window/Game", priority: 1)]
    static void Open() => EditorApplication.Instance?.TogglePanel<GameViewPanel>();

    public override string Title => Loc.Get("panel.game");
    public override string Icon => EditorIcons.Gamepad;

    private RenderTexture? _rt;

    /// <summary> What the game view last rendered into, or null before it has drawn. </summary>
    internal RenderTexture? RenderTarget => _rt;

    /// <summary>The aspect the Game view last showed its cameras at, for previews that should match it.</summary>
    internal static float LastAspect { get; private set; } = 16f / 9f;
    private int _resolutionIndex = -1; // read from the project on first use, see ResolutionIndex
    private bool _showStats;
    private bool _showGizmos;
    private GameViewScale _scale = GameViewScale.Fit;
    private float _zoom = 1f;
    private static readonly float[] s_zooms = [0.25f, 0.5f, 1f, 1.5f, 2f, 3f, 4f];

    private RenderStats.Frame _gameStats; // snapshot from last game render (persists when paused)
    private Rect _displayAbsRect; // game-view rect in paper coords, cached for routing UI input next frame

    // Separate Paper instance for in-game UI
    private PaperRenderer? _gamePaperRenderer;
    private Paper? _gamePaper;

    /// <summary> The Paper the game's own UI is drawn with, or null before play mode has drawn any. </summary>
    internal Paper? GamePaper => _gamePaper;

    /// <summary> Drops the game's UI as play mode ends, so the next session starts without the last one's elements and focus. </summary>
    internal void ForgetGamePaper() => _gamePaper = null;

    private readonly PanelLockContext _lockContext = new();
    private bool _lockContextPushed;

    // Negative sizes are an aspect ratio, zero is the panel's own size.
    private static readonly (string name, int w, int h)[] s_builtInResolutions =
    [
        ("Free", 0, 0),
        ("16:9", -16, -9),
        ("16:10", -16, -10),
        ("4:3", -4, -3),
        ("5:4", -5, -4),
        ("21:9", -21, -9),
        ("1:1", -1, -1),
        ("1920x1080", 1920, 1080),
        ("1280x720", 1280, 720),
        ("960x540", 960, 540),
        ("640x480", 640, 480),
        ("800x600", 800, 600),
    ];

    // The built in sizes, then the project's own.
    private static (string name, int w, int h)[] Resolutions =>
    [
        .. s_builtInResolutions,
        .. EditorRegistries.GetSettings<ProjectsEditorSettings>().CustomResolutions
            .Select(r => (r.Name, r.Aspect ? -r.Width : r.Width, r.Aspect ? -r.Height : r.Height)),
    ];

    public override void OnGUI(Paper paper, float width, float height)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        PlayModeSpotlight.MarkGameViewDrawn();

        using (paper.Column("gv_root").Size(width, height).Enter())
        {
            DrawGameView(paper, font, width, height);
        }
    }

    public override bool SerializeState(System.Text.Json.Nodes.JsonObject state)
    {
        state["showStats"] = _showStats;
        state["showGizmos"] = _showGizmos;
        state["scale"] = _scale.ToString();
        state["zoom"] = _zoom;
        return true;
    }

    public override void RestoreState(System.Text.Json.Nodes.JsonObject state)
    {
        _showStats = state["showStats"]?.GetValue<bool>() == true;
        _showGizmos = state["showGizmos"]?.GetValue<bool>() == true;
        if (Enum.TryParse(state["scale"]?.GetValue<string>(), out GameViewScale scale)) _scale = scale;
        _zoom = state["zoom"]?.GetValue<float>() ?? 1f;
    }

    // The layout is otherwise only written on save, so view choices are written straight away. Not during play,
    // where the other panels' state is the play session's and must not be kept.
    private static void SaveViewState()
    {
        if (!Application.IsPlaying)
            EditorApplication.Instance?.SaveDockLayout();
    }

    private static void ToggleMaximizeOnPlay()
    {
        PlayModePreferences prefs = Preferences.Get<PlayModePreferences>();
        prefs.GameViewOnPlay = prefs.GameViewOnPlay == GameViewOnPlay.Maximize ? GameViewOnPlay.Focus : GameViewOnPlay.Maximize;
        Preferences.Changed(Preferences.SectionOf(prefs));
    }

    private void AddCustomResolution()
    {
        string name = "", width = "1920", height = "1080";
        bool aspect = false;
        DialogModal dialog = Origami.Dialog(Loc.Get("game.add_resolution"), paper =>
        {
            EditorGUI.Row(paper, "gv_res_name", Loc.Get("game.resolution_name"), () => Origami.TextField(paper, "gv_res_name_v", name, v => name = v).Show());
            EditorGUI.Row(paper, "gv_res_w", Loc.Get("game.resolution_width"), () => Origami.TextField(paper, "gv_res_w_v", width, v => width = v).Show());
            EditorGUI.Row(paper, "gv_res_h", Loc.Get("game.resolution_height"), () => Origami.TextField(paper, "gv_res_h_v", height, v => height = v).Show());
            EditorGUI.SettingsToggle(paper, "gv_res_aspect", Loc.Get("game.resolution_aspect"), aspect, v => aspect = v, separator: false);
        }, 380);
        dialog.Button(Loc.Get("dialog.save"), () =>
            {
                if (!int.TryParse(width, out int w) || !int.TryParse(height, out int h) || w <= 0 || h <= 0) return;
                Modal.Remove(dialog);
                if (string.IsNullOrWhiteSpace(name)) name = aspect ? $"{w}:{h}" : $"{w}x{h}";
                ProjectsEditorSettings settings = EditorRegistries.GetSettings<ProjectsEditorSettings>();
                settings.CustomResolutions.Add(new GameViewResolution { Name = name.Trim(), Width = w, Height = h, Aspect = aspect });
                EditorRegistries.SaveSettings();
                SetResolution(Resolutions.Length - 1);
            }, OrigamiVariant.Primary)
            .Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
    }

    private void RemoveCustomResolution(int custom)
    {
        ProjectsEditorSettings settings = EditorRegistries.GetSettings<ProjectsEditorSettings>();
        settings.CustomResolutions.RemoveAt(custom);
        EditorRegistries.SaveSettings();
        if (ResolutionIndex >= Resolutions.Length) SetResolution(0);
        else InvalidateRT();
    }

    public override float HeaderWidth => 28f;
    public override void OnHeaderContent(Paper paper, float width, float height)
    {
        EditorGUI.HeaderIconButton(paper, "gv_hdr_settings", EditorIcons.Gear, Loc.Get("game.settings"), () =>
            Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, b =>
            {
                b.Header(Loc.Get("panel.game"));
                (string name, int w, int h)[] resolutions = Resolutions;
                b.Submenu(Loc.Get("game.resolution"), sub =>
                {
                    for (int i = 0; i < resolutions.Length; i++)
                    {
                        int idx = i;
                        if (i == s_builtInResolutions.Length) sub.Separator();
                        sub.Item(resolutions[i].name, () => SetResolution(idx), on: idx == ResolutionIndex);
                    }
                    sub.Separator();
                    sub.Item(Loc.Get("game.add_resolution"), AddCustomResolution, icon: EditorIcons.Plus);
                    if (resolutions.Length > s_builtInResolutions.Length)
                        sub.Submenu(Loc.Get("game.remove_resolution"), remove =>
                        {
                            for (int i = s_builtInResolutions.Length; i < resolutions.Length; i++)
                            {
                                int custom = i - s_builtInResolutions.Length;
                                remove.Item(resolutions[i].name, () => RemoveCustomResolution(custom));
                            }
                        });
                }, EditorIcons.Expand);
                b.Submenu(Loc.Get("game.scale"), sub =>
                {
                    sub.Item(Loc.Get("game.scale_fit"), () => { _scale = GameViewScale.Fit; SaveViewState(); }, on: _scale == GameViewScale.Fit);
                    sub.Item(Loc.Get("game.scale_pixel_perfect"), () => { _scale = GameViewScale.PixelPerfect; SaveViewState(); }, on: _scale == GameViewScale.PixelPerfect);
                    sub.Separator();
                    foreach (float zoom in s_zooms)
                        sub.Item($"{zoom * 100:0}%", () => { _scale = GameViewScale.Zoom; _zoom = zoom; SaveViewState(); },
                            on: _scale == GameViewScale.Zoom && Math.Abs(_zoom - zoom) < 0.001f);
                }, EditorIcons.MagnifyingGlass);
                b.Toggle(Loc.Get("game.show_stats"), () => { _showStats = !_showStats; SaveViewState(); }, () => _showStats);
                b.Toggle(Loc.Get("scene.show_gizmos"), () => { _showGizmos = !_showGizmos; SaveViewState(); }, () => _showGizmos);
                b.Toggle(Loc.Get("game.maximize_on_play"), ToggleMaximizeOnPlay,
                    () => Preferences.Get<PlayModePreferences>().GameViewOnPlay == GameViewOnPlay.Maximize);
            }));
    }

    // The project remembers the last resolution picked, so the next session (or a newly opened Game view)
    // starts on it. Read on first use rather than at construction, since the default layout builds its
    // panels before any project's settings are loaded.
    internal int ResolutionIndex
    {
        get
        {
            if (_resolutionIndex < 0)
                _resolutionIndex = Math.Clamp(EditorRegistries.GetSettings<ProjectsEditorSettings>().SelectedResolutionIndex, 0, Resolutions.Length - 1);
            return _resolutionIndex;
        }
    }

    internal void SetResolution(int index)
    {
        _resolutionIndex = index;
        InvalidateRT();

        ProjectsEditorSettings settings = EditorRegistries.GetSettings<ProjectsEditorSettings>();
        if (settings.SelectedResolutionIndex == index) return;
        settings.SelectedResolutionIndex = index;
        EditorRegistries.SaveSettings();
    }

    /// <summary>
    /// The worlds the game view draws and feeds input, lowest render order first: Main, and in play every running
    /// world play code presented over it.
    /// </summary>
    internal static List<Scene> HostedWorlds()
    {
        List<Scene> worlds = [];
        if (!Scene.HasMain) return worlds;
        Scene main = Scene.Main;
        worlds.Add(main);
        if (!Application.IsPlaying) return worlds;
        foreach (Scene world in Scene.All)
            if (world.Present && world.State == SceneState.Running && !ReferenceEquals(world, main))
                worlds.Add(world);
        return [.. worlds.OrderBy(world => world.RenderOrder)];
    }

    private void DrawGameView(Paper paper, Scribe.FontFile font, float width, float height)
    {
        using (paper.Box("gv_game").Clip().Enter())
        {
            Scene scene = Scene.Main;
            if (scene.IsNotValid())
            {
                paper.Box("gv_no_scene")
                    .Size(width, height)
                    .BackgroundColor(EditorTheme.Neutral100)
                    .Text(Loc.Get("panel.game") + " - " + Loc.Get("selector.no_scene"), font)
                    .TextColor(EditorTheme.Ink300)
                    .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);
                return;
            }

            // Determine render size from resolution/aspect setting
            (string _, int targetW, int targetH) = Resolutions[ResolutionIndex];
            int rtW, rtH;
            if (targetW == 0 && targetH == 0)
            {
                // Free - match panel
                rtW = (int)MathF.Max(1, width);
                rtH = (int)MathF.Max(1, height);
            }
            else if (targetW < 0 && targetH < 0)
            {
                // Aspect ratio mode - fit panel with given ratio
                float aspect = (float)(-targetW) / (-targetH);
                float panelAspect = width / height;
                if (aspect > panelAspect)
                {
                    rtW = (int)MathF.Max(1, width);
                    rtH = (int)MathF.Max(1, width / aspect);
                }
                else
                {
                    rtH = (int)MathF.Max(1, height);
                    rtW = (int)MathF.Max(1, height * aspect);
                }
            }
            else
            {
                // Fixed resolution
                rtW = targetW;
                rtH = targetH;
            }

            EnsureRT(rtW, rtH);

            List<Scene> hosted = HostedWorlds();
            foreach (Scene world in hosted)
            {
                List<Camera> cameras = [.. world.Cameras
                    .Where(c => c.EnabledInHierarchy && !c.GameObject.HideFlags.HasFlag(HideFlags.HideAndDontSave))
                    .OrderBy(c => c.Depth)];
                if (_showGizmos)
                    EditorApplication.Instance?.DrawSceneGizmos(world);

                foreach (Camera cam in cameras)
                {
                    try
                    {
                        cam.Render(new CameraRenderOptions { FallbackTarget = _rt, Kind = Prowl.Graphite.Rendering.ViewKind.Game, DisplayGizmos = _showGizmos });
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[GameView] Camera '{cam.GameObject.Name}' render threw and was skipped: {ex.Message}");
                    }
                }
            }
            RenderStats.EndFrame();
            _gameStats = RenderStats.Last; // snapshot for stats overlay (persists when paused/stepped)

            bool hovered = paper.IsParentHovered;
            // A lock pins the pointer at the lock center, so overlapping windows steal hover without the user aiming at them.
            GameViewInputHandler.IsGameViewFocused = hovered || (_lockContextPushed && Input.CursorLocked && Input.IsTopLockContext(_lockContext));

            Float2 pointerInRT = Float2.Zero;
            bool pointerInside = false;

            // The game's UI runs in the frames its scripts do, which while paused are the ones a step ran.
            bool uiRuns = scene.IsPlaying && (!scene.Paused || scene.RanThisFrame);

            if (_displayAbsRect.Size.X > 0 && _displayAbsRect.Size.Y > 0)
            {
                Float2 origin = new((float)_displayAbsRect.Min.X, (float)_displayAbsRect.Min.Y);
                Float2 size = new((float)_displayAbsRect.Size.X, (float)_displayAbsRect.Size.Y);
                Float2 local = paper.PointerPos - origin;
                pointerInRT = new(local.X * (rtW / size.X), local.Y * (rtH / size.Y));
                pointerInside = local.X >= 0 && local.Y >= 0 && local.X <= size.X && local.Y <= size.Y;

                // A click the CLI simulates stands in for the real pointer, for scripts, Paper and GameObject UI alike.
                // It is there only for gameplay: the UI below, and the scripts a pending step is about to run.
                bool wasExecuting = Application.IsGameplayExecuting;
                Application.IsGameplayExecuting = uiRuns || (scene.IsPlaying && scene.IsStepPending);
                Int2? simulatedPointer = SimulatedInput.Pointer;
                Application.IsGameplayExecuting = wasExecuting;
                if (simulatedPointer is { } simulated)
                {
                    pointerInRT = new Float2(simulated.X, simulated.Y);
                    pointerInside = true;
                    hovered = true;
                }

                _lockContext.PanelOrigin = origin;
                _lockContext.PanelSize = size;
                if (!_lockContextPushed)
                {
                    Input.PushLockContext(_lockContext);
                    _lockContextPushed = true;
                }

                // Gameplay scripts read Input.MousePosition in render-target pixel space (matching
                // Camera.PixelWidth/Height), so picking works from the editor like a standalone build.
                GameViewInputHandler.Viewport = new GameViewInputHandler.GameViewport(origin, size, new Int2(rtW, rtH));

                foreach (Scene world in hosted)
                    world.Input.Viewport = new SceneInput.HostViewport
                    {
                        ReferenceSize = new Float2(rtW, rtH),
                        PointerPosition = pointerInRT,
                        ReceivesInput = hovered && pointerInside,
                    };
            }
            else
            {
                GameViewInputHandler.Viewport = null;
                foreach (Scene world in hosted)
                    world.Input.Viewport = null;
            }

            // Render game UI into the RT
            if (Application.IsPlaying && _rt.IsValid())
            {
                // Held here, since the game's own UI code can stop play mode, which forgets the field.
                Paper gamePaper = EnsureGamePaper(rtW, rtH);
                _gamePaperRenderer!.UpdateProjection(rtW, rtH);
                _gamePaperRenderer.Target = _rt;

                // The game's UI is gameplay, so it reads input the way the scene update does, simulated input included.
                bool wasGameplay = Application.IsGameplayExecuting;
                Application.IsGameplayExecuting = uiRuns;
                try
                {
                    bool receivesPointer = hovered && pointerInside;
                    PaperInputBridge.Pump(gamePaper, pointerInRT, receivesPointer || Input.TouchCount > 0);

                    // Counted as UI, the same as in a build, not as the editor drawing it.
                    using (FrameStats.UI.Scope())
                    {
                        gamePaper.BeginFrame(Time.UnscaledDeltaTime, -1f);
                        foreach (Scene world in hosted)
                            world.OnGui(gamePaper);
                        gamePaper.EndFrame();
                    }
                    // While a finger is down the UI is fed that instead of the pointer.
                    if (uiRuns && receivesPointer && Input.TouchCount == 0) SimulatedInput.MarkReachedUI();
                }
                finally
                {
                    Application.IsGameplayExecuting = wasGameplay;
                }
            }

            // Display with letterboxing
            if (_rt.IsValid() && _rt.MainTexture.IsValid())
            {
                float aspect = rtW / (float)rtH;
                float panelAspect = width / height;
                float displayW, displayH, offsetX, offsetY;

                if (_scale != GameViewScale.Fit)
                {
                    // A fixed size shows one render target pixel per screen pixel, the panel sized ones fill the panel at
                    // 100%. Either way times the zoom, centred and cut off by the panel.
                    float pixel = targetW > 0 ? 1f / Math.Max(0.01f, paper.DpiScale) : 1f;
                    float factor = (_scale == GameViewScale.Zoom ? _zoom : 1f) * pixel;
                    displayW = rtW * factor;
                    displayH = rtH * factor;
                    offsetX = (width - displayW) / 2;
                    offsetY = (height - displayH) / 2;
                    paper.Box("gv_bg").PositionType(PositionType.SelfDirected).Position(0, 0).Size(width, height)
                        .BackgroundColor(Color.Black).IsNotInteractable();
                }
                else if (aspect > panelAspect)
                {
                    displayW = width;
                    displayH = width / aspect;
                    offsetX = 0;
                    offsetY = (height - displayH) / 2;
                }
                else
                {
                    displayH = height;
                    displayW = height * aspect;
                    offsetX = (width - displayW) / 2;
                    offsetY = 0;
                }

                // Letterbox bars
                if (_scale == GameViewScale.Fit && offsetY > 0)
                {
                    paper.Box("gv_bar_top")
                        .PositionType(PositionType.SelfDirected).Position(0, 0).Size(width, offsetY)
                        .BackgroundColor(Color.Black);
                    paper.Box("gv_bar_bot")
                        .PositionType(PositionType.SelfDirected).Position(0, offsetY + displayH).Size(width, offsetY)
                        .BackgroundColor(Color.Black);
                }
                if (_scale == GameViewScale.Fit && offsetX > 0)
                {
                    paper.Box("gv_bar_left")
                        .PositionType(PositionType.SelfDirected).Position(0, 0).Size(offsetX, height)
                        .BackgroundColor(Color.Black);
                    paper.Box("gv_bar_right")
                        .PositionType(PositionType.SelfDirected).Position(offsetX + displayW, 0).Size(offsetX, height)
                        .BackgroundColor(Color.Black);
                }

                // Game viewport - rounded rect with a hairline border
                RenderTexture capturedRT = _rt;
                paper.Box("gv_display")
                    .PositionType(PositionType.SelfDirected)
                    .Position(offsetX, offsetY).Size(displayW, displayH)
                    .OnPostLayout((handle, rect) =>
                    {
                        // Cache the absolute paper-coord rect so next frame's UI input maps into RT space.
                        _displayAbsRect = rect;
                        paper.Draw(ref handle, (canvas, r) =>
                    {
                        if (capturedRT.IsNotValid() || capturedRT.MainTexture.IsNotValid()) return;
                        float rx = (float)r.Min.X;
                        float ry = (float)r.Min.Y;
                        float rw = (float)r.Size.X;
                        float rh = (float)r.Size.Y;
                        float round = EditorTheme.Roundness;

                        // When the image fills to the top (no letterbox bar above), keep the top corners
                        // square so it butts flush against the panel header; when letterboxed, round them.
                        float topRound = offsetY > 0.5f ? round : 0f;

                        canvas.SetBrushTexture(capturedRT.MainTexture);
                        canvas.SetBrushTextureTransform(
                            Transform2D.CreateTranslation(rx, ry + rh) *
                            Transform2D.CreateScale(rw, -rh));
                        canvas.RoundedRectFilled(rx, ry, rw, rh, topRound, topRound, round, round, Color.White);
                        canvas.ClearBrushTexture();

                        // Hairline border inset by half its width so the stroke sits on top of the texture edge.
                        // Play mode is shown by the spotlight ring around the window, not here.
                        canvas.RoundedRect(rx + 0.5f, ry + 0.5f, rw - 1f, rh - 1f, topRound, topRound, round, round);
                        canvas.SetStrokeColor(EditorTheme.Ink200);
                        canvas.SetStrokeWidth(1f);
                        canvas.Stroke();
                    });
                    });

                // Stats overlay (top-right of viewport, theme sized)
                if (_showStats)
                    DrawStats(paper, font, Math.Min(width, offsetX + displayW), Math.Max(0, offsetY), displayW);
            }
            else
            {
                paper.Box("gv_black")
                    .Size(width, height)
                    .BackgroundColor(Color.Black);
            }
        }
    }

    private void DrawStats(Paper paper, Scribe.FontFile font, float rightEdge, float top, float displayW)
    {
        const float PanelW = 220f;
        const float GraphH = 50f;
        const float RowH = 13f;
        float pad = 7f;
        float x = rightEdge - PanelW - 6;
        float y = top + 6;
        float fs = EditorTheme.FontSizeSmall;

        RenderStats.Frame s = _gameStats;
        float fps = s.FrameTimeMs > 0 ? 1000f / s.FrameTimeMs : 0;

        using (paper.Column("gv_stats")
            .PositionType(PositionType.SelfDirected)
            .Position(x, y)
            .Width(PanelW).Height(UnitValue.Auto)
            .BackgroundColor(EditorTheme.Neutral200)
            .Rounded(Origami.Current.Metrics.ContainerRounding).Padding(pad).Gap(1)
            .Enter())
        {
            // FPS + frame time
            using (paper.Row("gv_st_fps").Height(16).Enter())
            {
                paper.Box("gv_st_fps_v")
                    .Text($"{fps:F0} FPS", font).TextColor(FpsColor(fps))
                    .FontSize(fs + 3).Alignment(TextAlignment.MiddleLeft);
                paper.Box("gv_st_fps_ms")
                    .Text(FormatMs(s.FrameTimeMs), font).TextColor(Dim)
                    .FontSize(fs).Alignment(TextAlignment.MiddleRight);
            }

            // Graph
            paper.Box("gv_st_graph")
                .Width(UnitValue.Stretch()).Height(GraphH)
                .IsNotInteractable()
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                    DrawFrameTimeGraph(canvas, r, font)));

            // General info
            if (_rt.IsValid())
                Row(paper, font, "gv_r", $"{_rt.Width}x{_rt.Height}", $"{s.Views} views", fs, RowH);

            Section(paper, font, "gv_ht", Loc.Get("gameview.sec_target"), "", fs);
            Row(paper, font, "gv_tdc", Loc.Get("gameview.draws"), $"{s.DrawCalls} ({s.DrawCommands} meshes)", fs, RowH,
                "Indirect draw calls issued for the views this frame, and the mesh pieces drawn by them. Renderables sharing a shader and mesh page draw in one call.");
            Row(paper, font, "gv_twa", Loc.Get("gameview.waited"), FormatMs((float)Graphics.LastFrameWaitMs), fs, RowH,
                "Time the main thread spent blocked at end of frame waiting for the render thread. " +
                "High values mean rendering is the bottleneck; near zero means the main thread takes longer than rendering.");
            if (s.ShaderCompiles > 0)
                Row(paper, font, "gv_tsc", "Compiling", $"{s.ShaderCompiles} shaders", fs, RowH,
                    "Shader variants compiling in the background. What needs them draws once they are ready.");

            if (s.ShadowDrawCalls > 0)
            {
                Section(paper, font, "gv_hs", Loc.Get("gameview.sec_shadows"), "", fs);
                Row(paper, font, "gv_sdc", Loc.Get("gameview.draws"), $"{s.ShadowDrawCalls} ({s.ShadowDrawCommands} meshes)", fs, RowH,
                    "Draw calls rendering shadow maps. Each shadowed light draws the casters it sees into its part of the shadow atlas.");
            }
        }
    }

    private static Color Dim => EditorTheme.Ink300;
    private static Color Val => EditorTheme.Ink500;
    private static Color Hdr => EditorTheme.Purple400;

    private static void DrawFrameTimeGraph(Quill.Canvas canvas, Rect r, Scribe.FontFile? font)
    {
        float x = (float)r.Min.X, y = (float)r.Min.Y;
        float w = (float)r.Size.X, h = (float)r.Size.Y;
        float[] history = RenderStats.FrameTimeHistory;
        int head = RenderStats.FrameTimeIndex;
        int len = history.Length;

        float round = EditorTheme.Roundness * 0.5f;
        canvas.RoundedRectFilled(x, y, w, h, round, round, round, round,
            Prowl.Vector.Color32.FromArgb(255, 10, 10, 14));

        float maxMs = 8f;
        for (int i = 0; i < len; i++)
            if (history[i] > maxMs) maxMs = history[i];
        maxMs = MathF.Ceiling(maxMs / 8f) * 8f;

        float gx = x + 1, gy = y + 1, gw = w - 2, gh = h - 2;

        // Target lines
        DrawTargetLine(canvas, font, gx, gy, gw, gh, maxMs, 16.67f, "60", EditorTheme.ToColor32(EditorTheme.Green400, 0.14f));
        DrawTargetLine(canvas, font, gx, gy, gw, gh, maxMs, 33.33f, "30", EditorTheme.ToColor32(EditorTheme.Amber400, 0.14f));

        // Bars
        float barW = gw / len;
        for (int i = 0; i < len; i++)
        {
            float ms = history[(head + i) % len];
            if (ms <= 0) continue;
            float barH = MathF.Min((ms / maxMs) * gh, gh);
            Vector.Color col = EditorTheme.ToColor32(ms < 16.67f ? EditorTheme.Green400
                : ms < 33.33f ? EditorTheme.Amber400 : EditorTheme.Red400, 0.78f);
            canvas.RectFilled(gx + i * barW, gy + gh - barH, MathF.Max(1, barW - 0.5f), barH, col);
        }
    }

    private static void DrawTargetLine(Quill.Canvas canvas, Scribe.FontFile? font,
        float gx, float gy, float gw, float gh, float maxMs, float targetMs, string label,
        Color32 color)
    {
        float ly = gy + gh - (targetMs / maxMs) * gh;
        if (ly <= gy || ly >= gy + gh) return;
        canvas.SetStrokeColor(color); canvas.SetStrokeWidth(0.5f);
        canvas.BeginPath(); canvas.MoveTo(gx, ly); canvas.LineTo(gx + gw, ly); canvas.Stroke();
        if (font != null)
            canvas.DrawText(label, gx + 1, ly - 8, color, 7, font, 0);
    }

    private static void Section(Paper paper, Scribe.FontFile font, string id, string label, float fs)
        => Section(paper, font, id, label, null, fs);

    private static void Section(Paper paper, Scribe.FontFile font, string id, string label, string? timing, float fs)
    {
        paper.Box($"{id}_s").Height(2);
        if (timing != null)
        {
            using (paper.Row(id).Height(11).Enter())
            {
                paper.Box($"{id}_l").Text(label, font).TextColor(Hdr)
                    .FontSize(fs - 1).Alignment(TextAlignment.MiddleLeft);
                paper.Box($"{id}_t").Text(timing, font).TextColor(Dim)
                    .FontSize(fs - 1).Alignment(TextAlignment.MiddleRight);
            }
        }
        else
        {
            paper.Box(id).Height(11).Text(label, font).TextColor(Hdr)
                .FontSize(fs - 1).Alignment(TextAlignment.MiddleLeft);
        }
    }

    private static void Row(Paper paper, Scribe.FontFile font, string id,
        string left, string right, float fs, float h, string? tooltip = null)
    {
        using (paper.Row(id).Height(h).Enter())
        {
            ElementBuilder lbl = paper.Box($"{id}_l").Text(left, font).TextColor(Dim).FontSize(fs).Alignment(TextAlignment.MiddleLeft);
            if (tooltip != null) lbl.Tooltip(tooltip);
            paper.Box($"{id}_r").Text(right, font).TextColor(Val).FontSize(fs).Alignment(TextAlignment.MiddleRight);
        }
    }

    // Fixed-width "XX.XXms" so changing values don't reflow the row.
    private static string FormatMs(float ms) => $"{ms,5:0.00}ms";

    private static Color FpsColor(float fps) =>
        fps >= 55 ? EditorTheme.Green400 :
        fps >= 28 ? EditorTheme.Amber400 :
        EditorTheme.Red400;

    private Paper EnsureGamePaper(int w, int h)
    {
        if (_gamePaperRenderer == null)
        {
            _gamePaperRenderer = new PaperRenderer();
            _gamePaperRenderer.Initialize(w, h);
        }

        if (_gamePaper == null)
            _gamePaper = new Paper(_gamePaperRenderer, w, h, new Quill.FontAtlasSettings());
        else
            _gamePaper.SetResolution(w, h);
        return _gamePaper;
    }

    private void EnsureRT(int w, int h)
    {
        LastAspect = w / (float)Math.Max(1, h);
        if (_rt.IsValid() && _rt.Width == w && _rt.Height == h) return;
        if (_rt.IsValid()) _rt.Dispose();
        _rt = new RenderTexture(w, h, true, [TextureFormat.RGBA8]);
    }

    private void InvalidateRT()
    {
        if (_rt.IsValid()) _rt.Dispose();
        _rt = null;
    }

    public override void OnClosed()
    {
        if (_lockContextPushed)
        {
            Input.PopLockContext();
            _lockContextPushed = false;
        }

        InvalidateRT();
        _gamePaperRenderer?.Dispose();
        _gamePaperRenderer = null;
        _gamePaper = null;
    }
}
