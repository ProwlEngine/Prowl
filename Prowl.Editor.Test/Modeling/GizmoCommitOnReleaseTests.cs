// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Modeling;
using Prowl.Runtime;
using Prowl.Runtime.CSG;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Xunit;

namespace Prowl.Editor.Test.Modeling;

/// <summary>Verifies that releasing a gizmo drag commits immediately even when the cursor stays over the handle, and that hovering an arrow keeps picking off the geometry beneath it.</summary>
public sealed class GizmoCommitOnReleaseTests : EditorTestHarness
{
    private static readonly Rect s_viewport = new(0, 0, 800, 600);

    private ModelObject OpenBoxModel()
    {
        CSGControlMesh? box = CSGControlMesh.FromPlanes(GeometryGenerator.BoxPlanes(new Float3(2f), Float3.Zero));
        Assert.NotNull(box);
        GeometryData mesh = new CSGBrushTarget(box, [.. Enumerable.Range(0, box.Polygons.Count).Select(_ => new SurfaceData { Scale = Float2.One })]).Target.Mesh;
        var doc = new PMeshDocument { Objects = { new PMeshObject { Name = "Box", Mesh = mesh } } };
        File.WriteAllBytes(AssetAbsolutePath("Box.pmesh"), doc.Write());
        Assets.Refresh();
        AssetEntry? entry = Assets.GetEntry("Box.pmesh");
        Assert.NotNull(entry);
        ModelEditingMode.Open(entry.Guid);
        Assert.NotNull(ModelEditingMode.World);
        GameObject? body = ModelEditingMode.World.FindObject("Box");
        Assert.NotNull(body);
        ModelObject? model = body.GetComponent<ModelObject>();
        Assert.NotNull(model);
        return model;
    }

    [Fact]
    public void VertexMoveCommitsOnReleaseWhileStillHoveringArrowAndSupportsUndo()
        => AssertModelingVertexRelease(pressGrabOnRelease: false);

    [Fact]
    public void GrabShortcutOnReleaseFrameDoesNotCrashModelingTool()
        => AssertModelingVertexRelease(pressGrabOnRelease: true);

    private void AssertModelingVertexRelease(bool pressGrabOnRelease)
    {
        bool prevGridSnap = SceneTools.GridSnap;
        var input = new TransformHandlesSnapTests.MouseAndKeys();
        var handles = new HandleContext { PanelFocused = pressGrabOnRelease };
        var ctx = new SceneToolContext(handles);
        var tool = new ModelMeshTool();
        Camera camera = CreateCamera(new Float3(0f, 0f, -10f), Float3.Zero);
        ModelObject model = OpenBoxModel();
        GeometryData.Vertex vertex = model.Mesh.Vertices[0];
        Float3 startPos = vertex.Point;

        if (pressGrabOnRelease) ModelShortcuts.Register();
        Selection.Select(model.GameObject);
        Undo.Clear();
        SceneTools.GridSnap = false;
        Input.PushHandler(input);
        try
        {
            ctx.Begin(EditorSceneManager.EditedWorld, camera);
            ctx.CurrentTool = tool;
            tool.Gizmo = ModelMeshTool.EditGizmo.Move;

            void Step(Float2 mouse)
            {
                handles.BeginFrame(camera, s_viewport, mouse, true);
                tool.OnSceneInput(ctx);
            }

            // First tick enters model edit mode and populates _selection.
            Step(Float2.Zero);
            tool.SetMode(SelectMode.Vertex);

            FieldInfo? selectionField = typeof(ModelMeshTool).GetField("_selection", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(selectionField);
            var selections = selectionField.GetValue(tool) as Dictionary<ModelObject, ElementSelection>;
            Assert.NotNull(selections);
            selections[model].Clear();
            selections[model].Vertices.Add(vertex);

            handles.BeginFrame(camera, s_viewport, Float2.Zero, true);
            Float2? origin = handles.WorldToScreen(startPos);
            Float2? xTip = handles.WorldToScreen(startPos + Float3.UnitX);
            Assert.True(origin.HasValue && xTip.HasValue);
            Float2 xUnit = xTip.Value - origin.Value;
            Float2 grab = origin.Value + xUnit / Float2.Length(xUnit) * 40f;
            Float2 end = grab + xUnit * 1.5f;

            // Hover and press the X arrow.
            Step(grab);
            input.Down = input.Held = true;
            Step(grab);
            input.Down = false;

            // Drag along X, then release without moving the mouse off the arrow.
            for (int i = 1; i <= 5; i++)
                Step(grab + (end - grab) * (i / 5f));

            input.Held = false;
            input.Up = true;
            if (pressGrabOnRelease) input.KeyDown = KeyCode.G;
            Step(end);
            input.Up = false;
            input.KeyDown = null;

            if (pressGrabOnRelease)
            {
                Step(end);
                Step(end);
            }
            else
            {
                // Switching to face mode clears the single-vertex selection; the edit must already be committed.
                tool.SetMode(SelectMode.Face);
                Step(end);
            }

            Float3 committed = model.Mesh.Vertices[0].Point;
            Assert.True(committed.X > startPos.X + 0.5f, $"Vertex jumped back after release: {startPos} -> {committed}");

            Undo.PerformUndo();
            Assert.True(Float3.Distance(startPos, model.Mesh.Vertices[0].Point) < 1e-3f, $"Undo did not restore vertex: {model.Mesh.Vertices[0].Point}");
        }
        finally
        {
            tool.Leave();
            TransformHandles.Forget("model_move");
            if (ModelEditingMode.IsEditing) ModelEditingMode.Exit();
            Selection.Clear();
            Input.PopHandler();
            SceneTools.GridSnap = prevGridSnap;
            Undo.Clear();
            camera.GameObject.Dispose();
        }
    }

    [Fact]
    public void EdgeModeArrowKeepsHoverOverEdgeWhenSlidingOntoArrow()
        => AssertEdgeModeArrowDragsEdge(coldHover: false);

    [Fact]
    public void EdgeModeArrowWinsOverEdgeOnColdHover()
        => AssertEdgeModeArrowDragsEdge(coldHover: true);

    private void AssertEdgeModeArrowDragsEdge(bool coldHover)
    {
        bool prevGridSnap = SceneTools.GridSnap;
        var input = new TransformHandlesSnapTests.MouseAndKeys();
        var handles = new HandleContext();
        var ctx = new SceneToolContext(handles);
        var tool = new ModelMeshTool();
        Camera camera = CreateCamera(new Float3(4f, 3f, -8f), new Float3(0f, 1f, 1f));
        ModelObject model = OpenBoxModel();

        GeometryData.Edge? edge = model.Mesh.Edges.FirstOrDefault(e =>
        {
            Float3 a = e.Vert1.Point, b = e.Vert2.Point;
            return MathF.Abs(a.Y - 1f) < 0.01f && MathF.Abs(b.Y - 1f) < 0.01f
                && MathF.Abs(a.Z - 1f) < 0.01f && MathF.Abs(b.Z - 1f) < 0.01f;
        });
        Assert.NotNull(edge);
        int v1Index = edge.Vert1.Index, v2Index = edge.Vert2.Index;
        Float3 start1 = edge.Vert1.Point, start2 = edge.Vert2.Point;
        Float3 centre = (start1 + start2) * 0.5f;

        Selection.Select(model.GameObject);
        Undo.Clear();
        SceneTools.GridSnap = false;
        Input.PushHandler(input);
        try
        {
            ctx.Begin(EditorSceneManager.EditedWorld, camera);
            ctx.CurrentTool = tool;
            tool.Gizmo = ModelMeshTool.EditGizmo.Move;

            void Step(Float2 mouse)
            {
                handles.BeginFrame(camera, s_viewport, mouse, true);
                tool.OnSceneInput(ctx);
            }

            // First tick enters model edit mode and populates _selection.
            Step(Float2.Zero);
            tool.SetMode(SelectMode.Edge);

            FieldInfo? selectionField = typeof(ModelMeshTool).GetField("_selection", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(selectionField);
            var selections = selectionField.GetValue(tool) as Dictionary<ModelObject, ElementSelection>;
            Assert.NotNull(selections);
            selections[model].Clear();
            selections[model].Edges.Add(edge);
            Selecting.Normalize(selections[model], SelectMode.Edge);

            handles.BeginFrame(camera, s_viewport, Float2.Zero, true);
            Float2? origin = handles.WorldToScreen(centre);
            Float2? xTip = handles.WorldToScreen(centre + Float3.UnitX);
            Assert.True(origin.HasValue && xTip.HasValue);
            Float2 xUnit = xTip.Value - origin.Value;
            Float2 dir = xUnit / Float2.Length(xUnit);
            ControlID moveId = handles.GetControlID("model_move");
            Float2 onEdge = origin.Value + xUnit * 0.5f;
            Float2 end = onEdge + xUnit * 1.5f;

            if (!coldHover)
            {
                // Acquire hover on the X arrow past the edge endpoint, then slide onto the half nearer the camera.
                Float2 tip = origin.Value + dir * (Float2.Length(xUnit) + 18f);
                Step(tip);
                Step(tip);
                Assert.True(handles.IsActive(moveId), "X arrow was not hovered past the edge endpoint.");

                for (int i = 1; i <= 5; i++)
                    Step(tip + (onEdge - tip) * (i / 5f));
            }

            Step(onEdge);
            Step(onEdge);

            input.Down = input.Held = true;
            Step(onEdge);
            input.Down = false;

            for (int i = 1; i <= 5; i++)
                Step(onEdge + (end - onEdge) * (i / 5f));

            input.Held = false;
            input.Up = true;
            Step(end);
            input.Up = false;
            Step(end);

            Float3 moved1 = model.Mesh.Vertices[v1Index].Point;
            Float3 moved2 = model.Mesh.Vertices[v2Index].Point;
            Assert.True(moved1.X > start1.X + 0.5f && moved2.X > start2.X + 0.5f,
                $"Dragging the X arrow in Edge mode did not move the edge: ({start1}, {start2}) -> ({moved1}, {moved2})");

            Undo.PerformUndo();
            Assert.True(Float3.Distance(start1, model.Mesh.Vertices[v1Index].Point) < 1e-3f
                && Float3.Distance(start2, model.Mesh.Vertices[v2Index].Point) < 1e-3f,
                "Undo did not restore the moved edge.");
        }
        finally
        {
            tool.Leave();
            TransformHandles.Forget("model_move");
            if (ModelEditingMode.IsEditing) ModelEditingMode.Exit();
            Selection.Clear();
            Input.PopHandler();
            SceneTools.GridSnap = prevGridSnap;
            Undo.Clear();
            camera.GameObject.Dispose();
        }
    }

    [Fact]
    public void CsgVertexMoveCommitsOnReleaseWhileStillHoveringArrowAndSupportsUndo()
        => AssertCsgVertexRelease(pressGrabOnRelease: false);

    [Fact]
    public void GrabShortcutOnReleaseFrameDoesNotCrashCsgTool()
        => AssertCsgVertexRelease(pressGrabOnRelease: true);

    private static void AssertCsgVertexRelease(bool pressGrabOnRelease)
    {
        bool prevGridSnap = SceneTools.GridSnap;
        CSGMode prevCsgMode = CSGEditMode.Current;
        var input = new TransformHandlesSnapTests.MouseAndKeys();
        var handles = new HandleContext { PanelFocused = pressGrabOnRelease };
        var ctx = new SceneToolContext(handles);
        var tool = new CSGMeshTool();
        Camera camera = CreateCamera(new Float3(0f, 0f, -10f), Float3.Zero);

        var modelGo = new GameObject("CSGModel");
        modelGo.MoveTo(EditorSceneManager.EditedWorld);
        modelGo.AddComponent<CSGModel>();
        var brushGo = new GameObject("Brush");
        brushGo.SetParent(modelGo, worldPositionStays: false);
        CSGBrush brush = brushGo.AddComponent<CSGBrush>();
        brush.ResetToBox(new Float3(2f));
        Float3 startPos = brush.ControlMesh.Points[0];

        if (pressGrabOnRelease) ModelShortcuts.Register();
        Selection.Select(brushGo);
        CSGEditMode.Current = CSGMode.Edit;
        Undo.Clear();
        SceneTools.GridSnap = false;
        Input.PushHandler(input);
        try
        {
            ctx.Begin(EditorSceneManager.EditedWorld, camera);
            ctx.CurrentTool = tool;
            tool.SetMode(SelectMode.Vertex);

            void Step(Float2 mouse)
            {
                handles.BeginFrame(camera, s_viewport, mouse, true);
                tool.OnSceneInput(ctx);
            }

            // Initialize target mesh before seeding the selected vertex.
            Step(Float2.Zero);

            FieldInfo? verticesField = typeof(CSGMeshTool).GetField("_vertices", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(verticesField);
            var vertices = verticesField.GetValue(tool) as HashSet<int>;
            Assert.NotNull(vertices);
            vertices.Clear();
            vertices.Add(0);

            handles.BeginFrame(camera, s_viewport, Float2.Zero, true);
            Float2? origin = handles.WorldToScreen(startPos);
            Float2? xTip = handles.WorldToScreen(startPos + Float3.UnitX);
            Assert.True(origin.HasValue && xTip.HasValue);
            Float2 xUnit = xTip.Value - origin.Value;
            Float2 grab = origin.Value + xUnit / Float2.Length(xUnit) * 40f;
            Float2 end = grab + xUnit * 1.5f;

            Step(grab);
            input.Down = input.Held = true;
            Step(grab);
            input.Down = false;

            for (int i = 1; i <= 5; i++)
                Step(grab + (end - grab) * (i / 5f));

            input.Held = false;
            input.Up = true;
            if (pressGrabOnRelease) input.KeyDown = KeyCode.G;
            Step(end);
            input.Up = false;
            input.KeyDown = null;

            if (pressGrabOnRelease)
            {
                Step(end);
                Step(end);
            }
            else
            {
                // Switching to face mode after release must keep the committed move and undo step.
                tool.SetMode(SelectMode.Face);
                Step(end);
            }

            Float3 committed = brush.ControlMesh.Points[0];
            Assert.True(committed.X > startPos.X + 0.5f, $"CSG vertex jumped back after release: {startPos} -> {committed}");
            Assert.False(tool.Busy, "CSG tool stayed busy after releasing the mouse.");

            Undo.PerformUndo();
            Assert.True(Float3.Distance(startPos, brush.ControlMesh.Points[0]) < 1e-3f, $"Undo did not restore CSG vertex: {brush.ControlMesh.Points[0]}");
        }
        finally
        {
            tool.OnDeactivated();
            TransformHandles.Forget("csg_mesh_move");
            CSGEditMode.Current = prevCsgMode;
            Selection.Clear();
            Input.PopHandler();
            SceneTools.GridSnap = prevGridSnap;
            Undo.Clear();
            camera.GameObject.Dispose();
            modelGo.Dispose();
        }
    }

    private static Camera CreateCamera(Float3 position, Float3 target)
    {
        Camera camera = new GameObject("GizmoCommitTestCamera").AddComponent<Camera>();
        camera.GameObject.Transform.Position = position;
        camera.GameObject.Transform.LookAt(target, Float3.UnitY);
        camera.Aspect = 800f / 600f;
        camera.ResetProjectionMatrix();
        return camera;
    }
}
