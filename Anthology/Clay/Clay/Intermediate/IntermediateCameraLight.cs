// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>Mutable counterpart of <see cref="Camera"/>.</summary>
public sealed class IntermediateCamera
{
    /// <summary>Camera name, or <c>null</c> when the source did not name it.</summary>
    public string? Name { get; set; }

    /// <summary>Which projection the camera uses, and so which of the parameters below apply.</summary>
    public CameraProjection Projection { get; set; } = CameraProjection.Perspective;

    /// <summary>Vertical field of view in radians. Perspective only.</summary>
    public float VerticalFovRadians { get; set; }

    /// <summary>
    /// Width divided by height, or <c>null</c> to take the aspect of whatever the camera renders into.
    /// Perspective only.
    /// </summary>
    public float? AspectRatio { get; set; }

    /// <summary>Half the width of the view volume. Orthographic only.</summary>
    public float OrthographicHalfWidth { get; set; }

    /// <summary>Half the height of the view volume. Orthographic only.</summary>
    public float OrthographicHalfHeight { get; set; }

    /// <summary>Distance to the near clipping plane.</summary>
    public float NearPlane { get; set; } = 0.01f;

    /// <summary>Distance to the far clipping plane, or <c>null</c> for an infinite projection.</summary>
    public float? FarPlane { get; set; }
}

/// <summary>Mutable counterpart of <see cref="Light"/>.</summary>
public sealed class IntermediateLight
{
    /// <summary>Light name, or <c>null</c> when the source did not name it.</summary>
    public string? Name { get; set; }

    /// <summary>Which kind of light this is.</summary>
    public LightType Type { get; set; } = LightType.Point;

    /// <summary>Linear RGB colour. Alpha is unused.</summary>
    public Color Color { get; set; } = new(1f, 1f, 1f, 1f);

    /// <summary>Brightness in lux (directional) or candela (point and spot).</summary>
    public float Intensity { get; set; } = 1f;

    /// <summary>Distance at which the light stops contributing, or <c>null</c> for unlimited. Point and spot only.</summary>
    public float? Range { get; set; }

    /// <summary>Angle in radians from the cone axis where falloff begins. Spot only.</summary>
    public float InnerConeAngleRadians { get; set; }

    /// <summary>Angle in radians from the cone axis where the light reaches zero. Spot only.</summary>
    public float OuterConeAngleRadians { get; set; } = MathF.PI / 4f;
}
