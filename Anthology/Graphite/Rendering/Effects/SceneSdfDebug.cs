using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>What <see cref="SceneSdfDebug"/> shows of the scene SDF each pixel's ray hits.</summary>
public enum SceneSdfDebugMode
{
    /// <summary>The field's normal at the hit.</summary>
    Normals,

    /// <summary>The base colour of the sub mesh hit, its map at its smallest mip, shaded by the face hit.</summary>
    Albedo,

    /// <summary>A colour per renderable, magenta where a voxel holds none.</summary>
    Instances,

    /// <summary>How many steps the trace took, red to yellow up to 128.</summary>
    Steps,

    /// <summary>Bands of how far the hit is, each twice as far as the last.</summary>
    Distance,

    /// <summary>A colour per cascade the hit landed in.</summary>
    Cascades,
}

/// <summary>
/// Shows the world's scene SDF in place of the view's image, sphere traced from the camera. Pixels whose ray misses
/// show the image darkened. Draws the image unchanged while the world has no scene SDF, see
/// <see cref="RenderWorld.SetSceneSdf"/>.
/// </summary>
public sealed class SceneSdfDebug : LibraryEffect
{
    private static readonly PropertyID s_viewToAnchor = "_ViewToAnchor", s_mode = "_Mode";

    private sealed class State
    {
        public SceneSdfInputs? Inputs;
    }

    private readonly FullscreenProgram _program, _passThrough;
    private readonly PropertySet _properties = new();
    private SceneSdfDebugMode _mode;

    public SceneSdfDebug(Renderer renderer) : base(renderer, RenderSlot.DisplayPost)
    {
        _program = Program("SceneSdfDebug", lit: true);
        _passThrough = renderer.CreateFullscreenProgram("void main() { outColor = Graphite_SampleSource(vUV); }", "SceneSdfDebug pass through");
        Order = 1000;
    }

    public SceneSdfDebugMode Mode { get; set; }

    public override void Extract() => _mode = Mode;

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.GetViewState<State>().Inputs = builder.ReadSceneSdf();
        builder.DrawsRenderables();
        builder.WriteColor();
    }

    public override void Render(FeatureContext context)
    {
        if (context.GetViewState<State>().Inputs is not { } inputs)
        {
            context.Fullscreen(_passThrough);
            return;
        }
        Double3 toAnchor = context.View.Position - inputs.Anchor;
        SceneSdfBindings.Bind(_properties, inputs, context.LinearClamp, context.PointClamp);
        _properties.SetFloat4(s_viewToAnchor, new Float4((float)toAnchor.X, (float)toAnchor.Y, (float)toAnchor.Z, 0f));
        _properties.SetInt(s_mode, (int)_mode);
        context.Fullscreen(_program, _properties);
    }
}
