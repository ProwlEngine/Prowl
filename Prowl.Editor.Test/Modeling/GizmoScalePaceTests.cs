// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test.Modeling;

public class GizmoScalePaceTests
{
    // The smallest scale the gizmo gives, with the handle dragged onto its centre
    private const float Floor = 1e-4f;

    [Theory]
    [InlineData(0.1f)]
    [InlineData(1f)]
    public void ScalingToTheFloorAndBackStaysBoundedAndRestoresTheScale(float pace)
    {
        Float3 shrunk = ModelMeshTool.PacedRatio(new Float3(1f, 1f, Floor), pace);
        Near(new Float3(1f, 1f, MathF.Pow(Floor, pace)), shrunk);

        Near(Float3.One, shrunk * ModelMeshTool.PacedRatio(new Float3(1f, 1f, 1f / Floor), pace));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    public void ARatioThatIsNotPositiveStillGivesAPositiveScale(float ratio)
    {
        float scale = ModelMeshTool.PacedRatio(new Float3(1f, 1f, ratio), 0.1f).Z;
        Assert.True(scale > 0f && float.IsFinite(scale), $"Got {scale}");
    }

    [Fact]
    public void EnablingSnapAfterShiftSlowedRotationLandsOnExactStep()
    {
        Quaternion raw = Quaternion.Identity;
        Quaternion applied = Quaternion.Identity;
        Quaternion free40 = Quaternion.AxisAngle(Float3.UnitY, 40f * MathF.PI / 180f);
        Quaternion snap30 = Quaternion.AxisAngle(Float3.UnitY, 30f * MathF.PI / 180f);
        Quaternion snap60 = Quaternion.AxisAngle(Float3.UnitY, 60f * MathF.PI / 180f);

        applied = ModelMeshTool.StepGizmoRotation(ref raw, free40, applied, 0.1f, false);
        AssertNearAngle(4f, applied);

        applied = ModelMeshTool.StepGizmoRotation(ref raw, snap30, applied, 0.1f, true);
        AssertNearAngle(30f, applied);

        applied = ModelMeshTool.StepGizmoRotation(ref raw, snap60, applied, 0.1f, true);
        AssertNearAngle(60f, applied);
    }

    [Fact]
    public void EnablingSnapWhenRawRotationAlreadyMatchesStepReconciles()
    {
        Quaternion raw = Quaternion.Identity;
        Quaternion applied = Quaternion.Identity;
        Quaternion snap30 = Quaternion.AxisAngle(Float3.UnitY, 30f * MathF.PI / 180f);

        applied = ModelMeshTool.StepGizmoRotation(ref raw, snap30, applied, 0.1f, false);
        AssertNearAngle(3f, applied);

        applied = ModelMeshTool.StepGizmoRotation(ref raw, snap30, applied, 0.1f, true);
        AssertNearAngle(30f, applied);
    }

    [Fact]
    public void EnablingSnapAfterShiftSlowedScaleLandsOnExactStep()
    {
        Float3 raw = Float3.One;
        Float3 applied = Float3.One;

        applied = ModelMeshTool.StepGizmoScale(ref raw, new Float3(1.8f, 1f, 1f), applied, 0.1f, false);
        Assert.True(MathF.Abs(applied.X - MathF.Pow(1.8f, 0.1f)) < 1e-4f, $"Got {applied.X}");

        applied = ModelMeshTool.StepGizmoScale(ref raw, new Float3(2f, 1f, 1f), applied, 0.1f, true);
        Near(new Float3(2f, 1f, 1f), applied);
    }

    private static void AssertNearAngle(float expectedDegrees, Quaternion actual)
    {
        Quaternion norm = Quaternion.Normalize(actual);
        if (norm.W < 0f) norm = new Quaternion(-norm.X, -norm.Y, -norm.Z, -norm.W);
        float degrees = MathF.Acos(Math.Clamp(norm.W, -1f, 1f)) * 2f * 180f / MathF.PI;
        Assert.True(MathF.Abs(expectedDegrees - degrees) < 1e-3f, $"Expected {expectedDegrees}°, got {degrees}°");
        Assert.True(norm.Y > 0f, $"Rotation axis is inverted: {norm}");
    }

    private static void Near(Float3 expected, Float3 actual) => Assert.True(Float3.Distance(expected, actual) < 1e-4f, $"{expected} != {actual}");
}
