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

    private static void Near(Float3 expected, Float3 actual) => Assert.True(Float3.Distance(expected, actual) < 1e-4f, $"{expected} != {actual}");
}
