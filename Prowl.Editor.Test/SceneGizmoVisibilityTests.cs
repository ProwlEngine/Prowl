using System;
using System.Text.Json.Nodes;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Graphite.Rendering;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public sealed class SceneGizmoProbe : Component
{
    public int Draws;
    public int SelectedDraws;
    public float SelectedOpacity;
    public Float3? SelectedLineStart;

    public override void DrawGizmos() => Draws++;

    public override void DrawGizmosSelected()
    {
        SelectedDraws++;
        GizmoBatch batch = Scene.Active.Gizmos.Batch;
        SelectedOpacity = batch.Opacity;
        Debug.DrawLine(Float3.Zero, Float3.UnitX, Color.White);
        SelectedLineStart = batch.TryGetLine(batch.PrimitiveCount - 1, out Float3 start, out _) ? start : null;
    }
}

public sealed class ThrowingGizmoProbe : Component
{
    public override void DrawGizmosSelected()
    {
        Debug.PushMatrix(Float4x4.CreateTranslation(new Float3(5, 0, 0)));
        throw new InvalidOperationException("Gizmo failed");
    }
}

public class SceneGizmoVisibilityTests : IDisposable
{
    private readonly bool _wasEditor = Application.IsEditor;
    private readonly bool _wasPlaying = Application.IsPlaying;

    public SceneGizmoVisibilityTests()
    {
        Application.IsEditor = true;
        Application.IsPlaying = false;
        Selection.Clear();
        Scene edited = Scene.CreateScene("Untitled", SceneMode.Edit);
        edited.Activate();
        Scene.Main = edited;
    }

    public void Dispose()
    {
        Selection.Clear();
        Scene.Shutdown();
        Application.IsPlaying = _wasPlaying;
        Application.IsEditor = _wasEditor;
    }

    private static Scene CreateScene(out SceneGizmoProbe probe)
    {
        var scene = new Scene(SceneMode.Edit);
        var go = new GameObject("Gizmo probe");
        probe = go.AddComponent<SceneGizmoProbe>();
        scene.Add(go);
        scene.Activate();
        return scene;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatesDoNotGenerateGizmosAndVisibleViewsRequestThemInEitherMode(bool playing)
    {
        Application.IsPlaying = playing;
        using Scene scene = CreateScene(out SceneGizmoProbe probe);
        var editor = new EditorApplication();
        editor.OnUpdate();
        editor.BeginRender();
        Assert.Equal(0, probe.Draws);

        new SceneViewPanel().DrawSceneGizmos(editor, scene);
        Assert.Equal(1, probe.Draws);
    }

    [Fact]
    public void MultipleVisibleViewsShareOneComponentGizmoPassPerRenderedFrame()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe probe);
        Selection.Select(probe.GameObject);
        var editor = new EditorApplication();
        var first = new SceneViewPanel();
        var second = new SceneViewPanel();

        editor.BeginRender();
        first.DrawSceneGizmos(editor, scene);
        second.DrawSceneGizmos(editor, scene);
        Assert.Equal(1, probe.Draws);
        Assert.Equal(1, probe.SelectedDraws);

        editor.BeginRender();
        second.DrawSceneGizmos(editor, scene);
        Assert.Equal(2, probe.Draws);
        Assert.Equal(2, probe.SelectedDraws);
    }

    [Fact]
    public void DisabledGizmosDoNotConsumeThePassForAnotherVisibleView()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe probe);
        var editor = new EditorApplication();
        var disabled = new SceneViewPanel();
        disabled.RestoreState(new JsonObject { ["gizmos"] = false });

        editor.BeginRender();
        disabled.DrawSceneGizmos(editor, scene);
        Assert.Equal(0, probe.Draws);
        new SceneViewPanel().DrawSceneGizmos(editor, scene);
        Assert.Equal(1, probe.Draws);
    }

    [Fact]
    public void FramesWithoutADrawingSceneViewDoNotGenerateGizmos()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe probe);
        var editor = new EditorApplication();
        editor.BeginRender();
        new SceneViewPanel().DrawSceneGizmos(editor, scene);
        Assert.Equal(1, probe.Draws);

        editor.OnUpdate();
        editor.BeginRender();
        editor.OnUpdate();
        Assert.Equal(1, probe.Draws);
    }

    [Fact]
    public void SelectedGizmosRespectTheComponentsNoGizmosFlag()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe hidden);
        SceneGizmoProbe shown = hidden.GameObject.AddComponent<SceneGizmoProbe>();
        hidden.HideFlags |= HideFlags.NoGizmos;

        DrawSelected(scene, hidden.GameObject);
        Assert.Equal(0, hidden.SelectedDraws);
        Assert.Equal(1, shown.SelectedDraws);
    }

    [Fact]
    public void SelectedGizmosRespectTheGameObjectsNoGizmosFlag()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe probe);
        probe.GameObject.HideFlags |= HideFlags.NoGizmos;

        DrawSelected(scene, probe.GameObject);
        Assert.Equal(0, probe.Draws);
        Assert.Equal(0, probe.SelectedDraws);
    }

    [Fact]
    public void SelectedGizmosAreDimmedForDisabledComponents()
    {
        using Scene scene = CreateScene(out SceneGizmoProbe disabled);
        SceneGizmoProbe enabled = disabled.GameObject.AddComponent<SceneGizmoProbe>();
        disabled.Enabled = false;

        DrawSelected(scene, disabled.GameObject);
        Assert.Equal(0, disabled.Draws);
        Assert.Equal(1, disabled.SelectedDraws);
        Assert.InRange(disabled.SelectedOpacity, 0.1f, 0.9f);
        Assert.Equal(1f, enabled.SelectedOpacity);
        Assert.Equal(1f, scene.Gizmos.Batch.Opacity);
    }

    [Fact]
    public void ThrowingSelectedGizmoIsLoggedAndDoesNotAffectTheOthers()
    {
        using var scene = new Scene(SceneMode.Edit);
        var go = new GameObject("Gizmo probe");
        go.AddComponent<ThrowingGizmoProbe>();
        SceneGizmoProbe probe = go.AddComponent<SceneGizmoProbe>();
        scene.Add(go);
        scene.Activate();

        int logged = 0;
        void Capture(LogEvent e)
        {
            if (e.Message.Contains(nameof(ThrowingGizmoProbe), StringComparison.Ordinal)) logged++;
        }
        Debug.OnLog += Capture;
        try { DrawSelected(scene, go); }
        finally { Debug.OnLog -= Capture; }

        Assert.Equal(1, probe.SelectedDraws);
        Assert.Equal(Float3.Zero, probe.SelectedLineStart);
        Assert.Equal(1, logged);
    }

    private static void DrawSelected(Scene scene, GameObject go)
    {
        Selection.Select(go);
        var editor = new EditorApplication();
        editor.BeginRender();
        new SceneViewPanel().DrawSceneGizmos(editor, scene);
    }
}
