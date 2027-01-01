using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>
/// Four wide trees over a world's renderables for culling: one over the static ones, built with the binned search, and one
/// over the rest, built in Morton order. Each is built by the first cull after something in it changed. A static renderable that
/// moves is culled as moving from then on. A node wholly inside the frustum gives everything under it without testing.
/// </summary>
internal sealed class RenderableTree(RenderWorld.RenderSide world, Func<int, bool>? include = null)
{
    private const int LeafSize = 4;
    private const byte None = 0, Static = 1, Moving = 2;

    private sealed class Tree(bool morton)
    {
        public readonly bool Morton = morton;
        public readonly List<int> Members = [];
        public readonly LightTreeBuilder Builder = new();
        public int[] Leaves = [];
        public Double3 Origin;
        public bool Dirty;
        private LightBounds[] _boxes = [];

        public void Build(RenderWorld.RenderSide world)
        {
            Dirty = false;
            int count = Members.Count;
            if (_boxes.Length < count)
                _boxes = new LightBounds[Math.Max(count, _boxes.Length * 2)];
            Origin = count > 0 ? world.WorldCenter[Members[0]] : default;
            for (int i = 0; i < count; i++)
            {
                int index = Members[i];
                Double3 d = world.WorldCenter[index] - Origin;
                System.Numerics.Vector3 center = new((float)d.X, (float)d.Y, (float)d.Z);
                Float3 e = world.WorldExtents[index];

                // Float rounding of the center is covered so a box never shrinks off what it holds
                System.Numerics.Vector3 pad = System.Numerics.Vector3.Abs(center) * 1e-6f + new System.Numerics.Vector3(1e-4f);
                System.Numerics.Vector3 extents = new System.Numerics.Vector3(e.X, e.Y, e.Z) + pad;
                _boxes[i] = new LightBounds { Min = center - extents, Max = center + extents };
            }
            Builder.Build(_boxes.AsSpan(0, count), LeafSize, Morton);
            ReadOnlySpan<int> order = Builder.Order;
            if (Leaves.Length < order.Length)
                Leaves = new int[Math.Max(order.Length, Leaves.Length * 2)];
            for (int i = 0; i < order.Length; i++)
                Leaves[i] = Members[order[i]];
        }
    }

    private readonly Tree _static = new(morton: false), _moving = new(morton: true);
    private byte[] _in = [];
    private int[] _slot = [];
    private bool[] _demoted = [];
    private readonly Stack<uint> _stack = new();

    public void Update(List<int> drawChanged, List<int> boundsChanged)
    {
        if (_in.Length < world.Capacity)
        {
            Array.Resize(ref _in, world.Capacity);
            Array.Resize(ref _slot, world.Capacity);
            Array.Resize(ref _demoted, world.Capacity);
        }
        foreach (int index in boundsChanged)
        {
            if (_in[index] == Static)
                _demoted[index] = true;
        }
        foreach (int index in drawChanged)
            Place(index);
        foreach (int index in boundsChanged)
        {
            Place(index);
            if (_in[index] == Moving)
                _moving.Dirty = true;
        }
    }

    private void Place(int index)
    {
        if (!world.Alive[index])
            _demoted[index] = false;
        byte want = !world.Alive[index] || include?.Invoke(index) == false ? None : (world.Flags[index] & RenderableFlags.Static) != 0 && !_demoted[index] ? Static : Moving;
        if (want == _in[index])
            return;
        if (_in[index] != None)
        {
            Tree from = _in[index] == Static ? _static : _moving;
            int last = from.Members[^1];
            from.Members[_slot[index]] = last;
            _slot[last] = _slot[index];
            from.Members.RemoveAt(from.Members.Count - 1);
            from.Dirty = true;
        }
        _in[index] = want;
        if (want == None)
            return;
        Tree to = want == Static ? _static : _moving;
        _slot[index] = to.Members.Count;
        to.Members.Add(index);
        to.Dirty = true;
    }

    /// <summary>Every renderable whose box may touch the frustum, a superset of those that do.</summary>
    public void Cull(in CullFrustum frustum, List<int> into)
    {
        into.Clear();
        Cull(_static, frustum, into);
        Cull(_moving, frustum, into);
    }

    private void Cull(Tree tree, in CullFrustum frustum, List<int> into)
    {
        if (tree.Dirty)
            tree.Build(world);
        if (tree.Builder.NodeCount == 0)
            return;
        ReadOnlySpan<LightTreeNode> nodes = tree.Builder.Nodes;
        Float3 offset = frustum.Relative(tree.Origin);
        _stack.Clear();
        _stack.Push(0);
        while (_stack.Count > 0)
        {
            ref readonly LightTreeNode node = ref nodes[(int)_stack.Pop()];
            for (int i = 0; i < 4; i++)
            {
                uint child = node.Child(i);
                if (child == LightTreeBuilder.Invalid)
                    continue;
                LightBounds box = node.Box(i);
                System.Numerics.Vector3 c = (box.Min + box.Max) * 0.5f, e = (box.Max - box.Min) * 0.5f;
                int side = frustum.Classify(new Float3(c.X + offset.X, c.Y + offset.Y, c.Z + offset.Z), new Float3(e.X, e.Y, e.Z));
                if (side == 0)
                    continue;
                if ((child & LightTreeBuilder.LeafBit) != 0)
                    AddRun(tree, child, node.Count(i), into);
                else if (side == 2)
                    AddAll(tree, nodes, child, into);
                else
                    _stack.Push(child);
            }
        }
    }

    private static void AddRun(Tree tree, uint child, uint count, List<int> into)
    {
        int first = (int)(child & ~LightTreeBuilder.LeafBit);
        into.AddRange(tree.Leaves.AsSpan(first, (int)count));
    }

    private static void AddAll(Tree tree, ReadOnlySpan<LightTreeNode> nodes, uint start, List<int> into)
    {
        ref readonly LightTreeNode node = ref nodes[(int)start];
        for (int i = 0; i < 4; i++)
        {
            uint child = node.Child(i);
            if (child == LightTreeBuilder.Invalid)
                continue;
            if ((child & LightTreeBuilder.LeafBit) != 0)
                AddRun(tree, child, node.Count(i), into);
            else
                AddAll(tree, nodes, child, into);
        }
    }
}

/// <summary>What a draw record tells the vertex shader: the chunk, the view layer block, flags and the submesh for the material lookup.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DrawRecord
{
    /// <summary>Every instance draws Object rather than the instance list's entry.</summary>
    public const uint SharedObject = 1;

    /// <summary>SubMesh holds the material slot itself rather than the submesh whose slot the object's slice holds.</summary>
    public const uint DirectSlot = 2;

    /// <summary>With SharedObject, each instance draws the object as many after Object as its instance index.</summary>
    public const uint ConsecutiveObjects = 4;

    public uint Chunk;
    public uint Object;
    public uint Flags;
    public uint SubMesh;

    public uint FirstInstance;
}

/// <summary>One multi draw indirect call: consecutive commands sharing program, page, topology and winding.</summary>
internal readonly record struct DrawCall(ushort Program, int Page, PrimitiveTopology Topology, bool Mirrored, int FirstCommand, int CommandCount);

/// <summary>
/// A material pass resolved up to its global keywords: shader pass, material variant and state override. Buckets and
/// merges compare these ids. The final program picks the global keywords per view.
/// </summary>
internal readonly record struct DrawProgram(Shader Shader, int PassIndex, ulong Variant, PassState? StateOverride, Keyword[] Keywords, bool LodFade = false)
{
    public bool Equals(DrawProgram other) => Shader == other.Shader && PassIndex == other.PassIndex && Variant == other.Variant && Equals(StateOverride, other.StateOverride) && LodFade == other.LodFade;

    public override int GetHashCode() => HashCode.Combine(Shader, PassIndex, Variant, StateOverride, LodFade);
}

/// <summary>
/// Gives every distinct draw program a dense id for bucket keys. Buckets, transparent items and the sky hold references,
/// and providers hold theirs for a frame through <see cref="Hold"/>. An id nothing references is freed at the next
/// <see cref="Sweep"/>, so a renderable moving between buckets within a frame keeps it, its compiled programs dropped
/// through <see cref="Freed"/>.
/// </summary>
internal sealed class DrawPrograms
{
    private readonly Dictionary<DrawProgram, ushort> _ids = [];
    private readonly List<DrawProgram> _programs = [];
    private readonly List<int> _references = [];
    private readonly Stack<ushort> _free = new();
    private readonly HashSet<ushort> _idle = [];
    private readonly List<ushort> _expired = [];
    private List<ushort> _held = [], _releasing = [];
    private readonly Dictionary<ushort, int> _prepassed = [];

    private readonly Dictionary<ushort, (bool Draws, bool Cutout)> _earlyDepth = [];
    private readonly Dictionary<ushort, int> _earlyEqual = [];
    private readonly Dictionary<ushort, bool> _fragmentDepth = [];
    private readonly Dictionary<ushort, bool> _nearer = [];
    private readonly Dictionary<ushort, bool> _keepsVertices = [];

    public DrawPrograms() => Freed += _ =>
    {
        _prepassed.Clear();
        _earlyDepth.Clear();
        _earlyEqual.Clear();
        _fragmentDepth.Clear();
        _nearer.Clear();
        _keepsVertices.Clear();
    };

    /// <summary>Whether a program draws its mesh's vertices where they are, through the standard vertex stage with no vertex function, so its meshlets' boxes hold them.</summary>
    public bool KeepsVertices(ushort id)
    {
        if (!_keepsVertices.TryGetValue(id, out bool keeps))
        {
            DrawProgram program = _programs[id];
            string source = program.Shader.Definition.Passes![program.PassIndex].Source;
            keeps = source.Contains("Graphite/Standard/StandardVertex.glsl", StringComparison.Ordinal)
                && !source.Contains("GRAPHITE_SURFACE_VERTEX_FUNCTION", StringComparison.Ordinal);
            _keepsVertices[id] = keeps;
        }
        return keeps;
    }

    /// <summary>Whether a program's pass sets its fragments' depth itself rather than taking its geometry's.</summary>
    public bool WritesFragmentDepth(ushort id)
    {
        if (!_fragmentDepth.TryGetValue(id, out bool writes))
        {
            DrawProgram program = _programs[id];
            writes = program.Shader.Definition.Passes![program.PassIndex].Source.Contains("gl_FragDepth", StringComparison.Ordinal);
            _fragmentDepth[id] = writes;
        }
        return writes;
    }

    /// <summary>Whether a program's pass may set its fragments nearer than its geometry. One promising depth_less never does, as depth is reversed.</summary>
    public bool DrawsNearer(ushort id)
    {
        if (!_nearer.TryGetValue(id, out bool nearer))
        {
            DrawProgram program = _programs[id];
            nearer = WritesFragmentDepth(id) && !program.Shader.Definition.Passes![program.PassIndex].Source.Contains("depth_less", StringComparison.Ordinal);
            _nearer[id] = nearer;
        }
        return nearer;
    }

    public DrawProgram this[ushort id] => _programs[id];

    /// <summary>Ids in use.</summary>
    public int Count => _ids.Count;

    /// <summary>Raised when an id is freed, before it can be handed out again.</summary>
    public event Action<ushort>? Freed;

    /// <summary>Called once when every id is in use and a new program cannot get one.</summary>
    public Action<RendererError>? Reporter { get; set; }

    /// <summary>
    /// The depth only shader opaque materials without a ShadowCaster pass of their own cast through, its passes culling
    /// back faces, front faces and none, picked by the material's Forward pass.
    /// </summary>
    public Shader? DepthCaster { get; set; }

    public void Acquire(ushort id)
    {
        _references[id]++;
        _idle.Remove(id);
    }

    public void Release(ushort id)
    {
        if (--_references[id] == 0)
            _idle.Add(id);
    }

    /// <summary>The program a material draws a pass type with, held until the frame after next. False when it has none.</summary>
    public bool Hold(MaterialDraw draw, PassType pass, out ushort id)
    {
        if (!TryGet(draw, pass, out id))
            return false;
        Acquire(id);
        _held.Add(id);
        return true;
    }

    /// <summary>
    /// Starts a frame: frees ids nothing referenced since the last sweep, then lets go of the holds of the frame before,
    /// which a provider drawing the same again this frame holds anew.
    /// </summary>
    public void Sweep()
    {
        foreach (ushort id in _idle)
            _expired.Add(id);
        _idle.Clear();
        foreach (ushort id in _expired)
        {
            _ids.Remove(_programs[id]);
            _programs[id] = default;
            Freed?.Invoke(id);
            _free.Push(id);
        }
        _expired.Clear();

        foreach (ushort id in _releasing)
            Release(id);
        _releasing.Clear();
        (_held, _releasing) = (_releasing, _held);
    }

    /// <summary>
    /// The program a material draws a pass type with, or false when its shader has no such pass. A transmissive draw
    /// takes its Transmission pass for Forward, and only volumes draw a BackDepth pass.
    /// </summary>
    public bool TryGet(MaterialDraw draw, PassType pass, out ushort id)
    {
        id = 0;
        if (pass == PassType.BackDepth && !draw.Volume)
            return false;
        if (pass == PassType.GBuffer && draw.Transparent)
            return false;
        if (pass == PassType.Forward && draw.Transmissive && draw.Shader.PassIndex(PassType.Transmission) >= 0)
            pass = PassType.Transmission;
        int passIndex = draw.Shader.PassIndex(pass);
        DrawProgram program;
        if (passIndex >= 0)
            program = new(draw.Shader, passIndex, draw.Shader.PassVariant(passIndex, draw.Keywords), draw.StateFor(passIndex), draw.Keywords);
        else if (pass == PassType.ShadowCaster && DepthCasterCulling(draw, out PassState? culling))
            program = new(DepthCaster!, 0, 0, culling, []);
        else
            return false;
        return Intern(program, out id);
    }

    private static readonly PassState s_depthEqual = new()
    {
        Set = PassStateFields.DepthComparison | PassStateFields.DepthWrite,
        DepthStencil = new DepthStencilStateDescription { DepthComparison = ComparisonKind.Equal, DepthWriteEnabled = false },
    };

    /// <summary>
    /// The program an opaque forward draw takes in a view whose prepass already laid its depth: testing depth equal and
    /// writing none, so the hidden and cut out pixels fail before they shade even when the surface discards. Held like
    /// <see cref="Hold"/>. False for programs that keep their own: blended, not writing depth, without a Prepass pass,
    /// or already testing equal.
    /// </summary>
    public bool HoldPrepassed(ushort id, out ushort equal)
    {
        equal = id;
        if (!_prepassed.TryGetValue(id, out int found))
        {
            found = Prepassed(id);
            _prepassed[id] = found;
        }
        if (found < 0)
            return false;
        equal = (ushort)found;
        Acquire(equal);
        _held.Add(equal);
        return true;
    }

    /// <summary>
    /// Whether a deferred view's prepass draws a GBuffer program's surface first under an <see cref="EarlyDepth"/>, and
    /// then the program that draws it testing depth equal and writing none, held like <see cref="Hold"/>.
    /// </summary>
    public bool HoldEarlyDepth(ushort id, EarlyDepth mode, out ushort equal)
    {
        equal = id;
        if (!EarlyDepthDraws(id, mode))
            return false;
        if (!_earlyEqual.TryGetValue(id, out int found))
        {
            found = DepthEqual(id);
            _earlyEqual[id] = found;
        }
        if (found < 0)
            return false;
        equal = (ushort)found;
        Acquire(equal);
        _held.Add(equal);
        return true;
    }

    /// <summary>
    /// Whether a deferred view's prepass draws the surface of a program of a shader with a GBuffer pass. False for a
    /// surface whose GBuffer pass keeps its own depth state: not writing depth, or already testing equal.
    /// </summary>
    public bool EarlyDepthDraws(ushort id, EarlyDepth mode)
    {
        if (mode == EarlyDepth.None)
            return false;
        if (!_earlyDepth.TryGetValue(id, out (bool Draws, bool Cutout) found))
        {
            found = EarlyDepthOf(id);
            _earlyDepth[id] = found;
        }
        return found.Draws && (mode == EarlyDepth.All || found.Cutout);
    }

    private (bool Draws, bool Cutout) EarlyDepthOf(ushort id)
    {
        DrawProgram program = _programs[id];
        Shader shader = program.Shader;
        int gbuffer = shader.PassIndex(PassType.GBuffer);
        if (gbuffer < 0 || shader.PassIndex(PassType.Prepass) < 0)
            return (false, false);
        PassState state = shader.Definition.Passes![gbuffer].State;
        if (program.StateOverride is { } over)
            state = over.Apply(state);
        DepthStencilStateDescription depth = state.ToDepthStencilState(DepthStencilStateDescription.DepthOnlyGreaterEqual);
        bool draws = depth.DepthWriteEnabled && depth.DepthComparison != ComparisonKind.Equal;
        return (draws, shader.PassDiscards(gbuffer, program.Keywords));
    }

    private int Prepassed(ushort id)
    {
        DrawProgram program = _programs[id];
        Shader shader = program.Shader;
        if (program.LodFade || shader.PassIndex(PassType.Prepass) < 0 || program.PassIndex != shader.PassIndex(PassType.Forward))
            return -1;
        ShaderPass pass = shader.Definition.Passes![program.PassIndex];
        PassState state = program.StateOverride is { } over ? over.Apply(pass.State) : pass.State;
        BlendAttachmentDescription blend = state.ToBlendState(BlendStateDescription.SingleOverrideBlend).AttachmentStates[0];
        bool blended = blend.BlendEnabled && !(blend.SourceColorFactor == BlendFactor.One && blend.DestinationColorFactor == BlendFactor.Zero);
        DepthStencilStateDescription depth = state.ToDepthStencilState(DepthStencilStateDescription.DepthOnlyGreaterEqual);
        if (blended || !depth.DepthWriteEnabled || depth.DepthComparison == ComparisonKind.Equal)
            return -1;
        return DepthEqual(id);
    }

    // The program with its depth test equal and no depth write, or -1 when every id is in use
    private int DepthEqual(ushort id)
    {
        DrawProgram program = _programs[id];
        return Intern(program with { StateOverride = s_depthEqual.Apply(program.StateOverride ?? new PassState()) }, out ushort equal) ? equal : -1;
    }

    /// <summary>
    /// The program a cross fading draw of a program draws with: the prepass and the GBuffer pass with their dither
    /// variant, the forward pass testing depth equal to what the prepass left, so only the level owning a pixel shades it.
    /// </summary>
    public bool TryFading(ushort id, bool prepass, out ushort fading)
    {
        DrawProgram program = _programs[id];
        DrawProgram fade = prepass ? program with { LodFade = true } : program with { StateOverride = s_depthEqual.Apply(program.StateOverride ?? new PassState()) };
        return Intern(fade, out fading);
    }

    private bool Intern(DrawProgram program, out ushort id)
    {
        if (_ids.TryGetValue(program, out id))
            return true;

        if (_free.Count > 0)
        {
            id = _free.Pop();
            _programs[id] = program;
        }
        else if (_programs.Count <= ushort.MaxValue)
        {
            id = (ushort)_programs.Count;
            _programs.Add(program);
            _references.Add(0);
        }
        else
        {
            Reporter?.Invoke(new RendererError("programs.full", "Every one of the 65536 draw program ids is in use, so new programs draw nothing."));
            Reporter = null;
            return false;
        }
        _ids[program] = id;
        return true;
    }

    private static readonly PassState s_cullFront = Material.Culling(FaceCullMode.Front), s_cullNone = Material.Culling(FaceCullMode.None);

    // Whether the depth only pass casts for a material, with the culling of its Forward pass: not when it has none, opts
    // out, blends, writes no depth or is tagged as discarding
    private bool DepthCasterCulling(MaterialDraw draw, out PassState? culling)
    {
        culling = null;
        int forward = draw.Shader.PassIndex(PassType.Forward);
        if (DepthCaster == null || forward < 0)
            return false;
        ShaderPass pass = draw.Shader.Definition.Passes![forward];
        if (ShaderDefinition.PassHasTag(pass, "Shadows", "Off") || ShaderDefinition.PassHasTag(pass, Shader.DiscardsTag, "On"))
            return false;
        PassState state = draw.StateFor(forward) is { } over ? over.Apply(pass.State) : pass.State;
        BlendAttachmentDescription blend = state.ToBlendState(BlendStateDescription.SingleOverrideBlend).AttachmentStates[0];
        bool blended = blend.BlendEnabled && !(blend.SourceColorFactor == BlendFactor.One && blend.DestinationColorFactor == BlendFactor.Zero);
        if (blended || !state.ToDepthStencilState(DepthStencilStateDescription.DepthOnlyGreaterEqual).DepthWriteEnabled)
            return false;
        culling = state.ToRasterizerState(RasterizerStateDescription.Default).CullMode switch
        {
            FaceCullMode.Front => s_cullFront,
            FaceCullMode.None => s_cullNone,
            _ => null,
        };
        return true;
    }
}

/// <summary>
/// The planes of a view's frustums, one per layer, built from each layer's camera relative view projection: the view
/// without the camera's translation, so objects are tested at their position minus the first layer's camera in double
/// precision. Something is visible when any layer sees it. Planes a reversed infinite projection makes degenerate are dropped.
/// </summary>
/// <summary>Which renderables a view culls in: all, or for a shadow's static copy and the moving casters over it, one kind.</summary>
internal enum CasterFilter : byte
{
    All,
    StaticOnly,
    MovingOnly,
}

internal readonly struct CullFrustum
{
    private const int MaxLayers = 6;

    [InlineArray(MaxLayers * 6)]
    private struct Planes
    {
        private Float4 _first;
    }

    [InlineArray(MaxLayers)]
    private struct Counts
    {
        private int _first;
    }

    private readonly Planes _planes;
    private readonly Counts _counts;
    private readonly int _layers;

    public CullFrustum(in Float4x4 viewProjection, Double3 camera)
    {
        Camera = camera;
        _layers = 1;
        _counts[0] = AddLayer(ref _planes, 0, viewProjection, Float3.Zero, true);
    }

    /// <summary>One view, without its near plane when nearPlane is false, so a directional shadow keeps casters toward the light.</summary>
    public CullFrustum(in Float4x4 viewProjection, Double3 camera, bool nearPlane)
    {
        Camera = camera;
        _layers = 1;
        _counts[0] = AddLayer(ref _planes, 0, viewProjection, Float3.Zero, nearPlane);
    }

    public CullFrustum(in ViewLayers layers, int count, TransparencySort sort = default)
    {
        if (count < 1 || count > MaxLayers)
            throw new ArgumentOutOfRangeException(nameof(count));
        Camera = layers[0].Position;
        _layers = count;
        for (int l = 0; l < count; l++)
        {
            ViewLayer layer = layers[l];
            _counts[l] = AddLayer(ref _planes, l * 6, layer.Projection * layer.View, Relative(layer.Position), true);
        }
        Float4x4 first = layers[0].Projection * layers[0].View;
        DepthPlane = OrthographicNearPlane(first);
        Float3 forward = ViewForward(first);
        float axisLength = MathF.Sqrt(sort.Axis.X * sort.Axis.X + sort.Axis.Y * sort.Axis.Y + sort.Axis.Z * sort.Axis.Z);
        _sortAxis = sort.Mode switch
        {
            TransparencySortMode.Orthographic => forward,
            TransparencySortMode.CustomAxis when axisLength > 1e-6f => sort.Axis / axisLength,
            TransparencySortMode.Default when DepthPlane != null => forward,
            _ => null,
        };
    }

    // The direction the view looks along, the reversed Z near plane's normal
    private static Float3 ViewForward(in Float4x4 viewProjection)
    {
        Float3 normal = new(viewProjection.C0.W - viewProjection.C0.Z, viewProjection.C1.W - viewProjection.C1.Z, viewProjection.C2.W - viewProjection.C2.Z);
        float length = MathF.Sqrt(normal.X * normal.X + normal.Y * normal.Y + normal.Z * normal.Z);
        return length <= 1e-6f ? new Float3(0, 0, 1) : normal / length;
    }

    private readonly Float3? _sortAxis;

    /// <summary>How far back a transparent item centred there sorts, larger drawn first: along the sort axis, else from the camera.</summary>
    public float SortDepth(Double3 center)
    {
        Float3 c = Relative(center);
        return _sortAxis is { } axis ? c.X * axis.X + c.Y * axis.Y + c.Z * axis.Z : MathF.Sqrt(c.X * c.X + c.Y * c.Y + c.Z * c.Z);
    }

    // The reversed Z near plane of an orthographic view, null for perspective
    private static Float4? OrthographicNearPlane(in Float4x4 viewProjection)
    {
        if (viewProjection.C0.W != 0 || viewProjection.C1.W != 0 || viewProjection.C2.W != 0)
            return null;
        Float4 plane = new(viewProjection.C0.W - viewProjection.C0.Z, viewProjection.C1.W - viewProjection.C1.Z, viewProjection.C2.W - viewProjection.C2.Z, viewProjection.C3.W - viewProjection.C3.Z);
        float length = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return length <= 1e-6f ? null : plane / length;
    }

    /// <summary>Orthographic views sort by distance past this plane, relative to <see cref="Camera"/>. Null sorts by distance from the camera.</summary>
    public Float4? DepthPlane { get; }

    // A layer's planes moved from its own camera to the first layer's, offset being its camera from the first
    private static int AddLayer(ref Planes planes, int first, in Float4x4 viewProjection, Float3 offset, bool nearPlane)
    {
        Float4 row0 = new(viewProjection.C0.X, viewProjection.C1.X, viewProjection.C2.X, viewProjection.C3.X);
        Float4 row1 = new(viewProjection.C0.Y, viewProjection.C1.Y, viewProjection.C2.Y, viewProjection.C3.Y);
        Float4 row2 = new(viewProjection.C0.Z, viewProjection.C1.Z, viewProjection.C2.Z, viewProjection.C3.Z);
        Float4 row3 = new(viewProjection.C0.W, viewProjection.C1.W, viewProjection.C2.W, viewProjection.C3.W);

        int count = 0;
        Span<Float4> candidates = [row3 + row0, row3 - row0, row3 + row1, row3 - row1, row2, row3 - row2];
        if (!nearPlane)
            candidates = candidates[..5];
        foreach (Float4 plane in candidates)
        {
            float length = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
            if (length <= 1e-6f)
                continue;
            Float4 p = plane / length;
            p.W -= p.X * offset.X + p.Y * offset.Y + p.Z * offset.Z;
            planes[first + count++] = p;
        }
        return count;
    }

    /// <summary>The first layer's camera position, which positions are tested relative to.</summary>
    public Double3 Camera { get; }

    public int Layers => _layers;

    public int PlaneCount(int layer) => _counts[layer];

    /// <summary>A plane of a layer, relative to <see cref="Camera"/>, inside where its distance is positive.</summary>
    public Float4 Plane(int layer, int index) => _planes[layer * 6 + index];

    public Float3 Relative(Double3 world) => new((float)(world.X - Camera.X), (float)(world.Y - Camera.Y), (float)(world.Z - Camera.Z));

    public bool Sphere(Double3 center, float radius) => Sphere(Relative(center), radius);

    /// <summary>Whether a sphere relative to the camera meets any layer.</summary>
    public bool Sphere(Float3 c, float radius)
    {
        for (int l = 0; l < _layers; l++)
        {
            bool inside = true;
            for (int i = 0; i < _counts[l] && inside; i++)
            {
                Float4 p = _planes[l * 6 + i];
                inside = p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W >= -radius;
            }
            if (inside)
                return true;
        }
        return false;
    }

    /// <summary>Whether a box relative to the camera is outside every layer (0), crosses one (1) or is wholly inside one (2).</summary>
    public int Classify(Float3 center, Float3 extents)
    {
        int result = 0;
        for (int l = 0; l < _layers; l++)
        {
            int layer = 2;
            for (int i = 0; i < _counts[l] && layer > 0; i++)
            {
                Float4 p = _planes[l * 6 + i];
                float distance = p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W;
                float radius = MathF.Abs(p.X) * extents.X + MathF.Abs(p.Y) * extents.Y + MathF.Abs(p.Z) * extents.Z;
                if (distance < -radius)
                    layer = 0;
                else if (distance < radius)
                    layer = 1;
            }
            if (layer == 2)
                return 2;
            result = Math.Max(result, layer);
        }
        return result;
    }

    public bool Box(Double3 worldCenter, Float3 extents)
    {
        Float3 center = Relative(worldCenter);
        for (int l = 0; l < _layers; l++)
        {
            bool inside = true;
            for (int i = 0; i < _counts[l] && inside; i++)
            {
                Float4 p = _planes[l * 6 + i];
                float distance = p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W;
                float radius = MathF.Abs(p.X) * extents.X + MathF.Abs(p.Y) * extents.Y + MathF.Abs(p.Z) * extents.Z;
                inside = distance >= -radius;
            }
            if (inside)
                return true;
        }
        return false;
    }
}

/// <summary>How a view culls on the GPU: the frustum, which renderables it takes and how it picks their levels.</summary>
internal readonly record struct GpuCullView(CullFrustum Frustum, uint CullingMask, CasterFilter Filter, RenderableFlags Hidden, LodView Lod, ShadowReceivers? Receivers = null);

/// <summary>
/// Where a cascade's shadow is read: inside its sphere and, for a cascade fitted every frame, the camera's view. A caster
/// whose bounds, swept the way the light travels, miss that space shades nothing through the cascade.
/// </summary>
internal readonly struct ShadowReceivers
{
    public const int MaxPlanes = 6;

    [InlineArray(MaxPlanes)]
    public struct PlaneSet
    {
        private Float4 _first;
    }

    /// <summary>The camera's planes, inside where positive, relative to the cull's camera and moved out by the margin. None for a cascade kept between fits.</summary>
    public readonly PlaneSet Planes;
    public readonly int PlaneCount;

    /// <summary>The sphere relative to the cull's camera, its radius widened by the margin.</summary>
    public readonly Float3 Center;
    public readonly float Radius;

    /// <summary>The way the light travels.</summary>
    public readonly Float3 Direction;

    /// <summary>The space for a sphere and, given one, a camera, widened by margin for the filter and bias reaching past a receiver.</summary>
    public ShadowReceivers(in CullFrustum cull, Double3 center, float radius, Float3 direction, in CullFrustum? camera, float margin)
    {
        Center = cull.Relative(center);
        Radius = radius + margin;
        float length = MathF.Sqrt(direction.X * direction.X + direction.Y * direction.Y + direction.Z * direction.Z);
        Direction = length > 1e-6f ? direction / length : new Float3(0, -1, 0);
        if (camera is { Layers: 1 } view)
        {
            Float3 offset = view.Relative(cull.Camera);
            PlaneCount = view.PlaneCount(0);
            for (int i = 0; i < PlaneCount; i++)
            {
                Float4 p = view.Plane(0, i);
                p.W += p.X * offset.X + p.Y * offset.Y + p.Z * offset.Z + margin;
                Planes[i] = p;
            }
        }
    }

    /// <summary>Whether a caster's sphere relative to the cull's camera, swept along the light, reaches the space.</summary>
    public bool Reaches(Float3 c, float radius)
    {
        Float3 toSphere = Center - c;
        float along = toSphere.X * Direction.X + toSphere.Y * Direction.Y + toSphere.Z * Direction.Z;
        if (along + radius < -Radius)
            return false;
        Float3 across = toSphere - Direction * along;
        float reach = Radius + radius;
        if (across.X * across.X + across.Y * across.Y + across.Z * across.Z > reach * reach)
            return false;

        // Behind a camera plane the light never carries it across
        for (int i = 0; i < PlaneCount; i++)
        {
            Float4 p = Planes[i];
            if (p.X * Direction.X + p.Y * Direction.Y + p.Z * Direction.Z <= 0 && p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W < -radius)
                return false;
        }
        return true;
    }
}

/// <summary>
/// The commands of a list the GPU cull fills: one for each bucket of the pass in order, then, when the view fades, a fade
/// command for each that can fade, in the same order, their counts and instances left for the GPU to write. Each
/// command's record starts its instances within the segment's Words, with room for every renderable of its bucket.
/// </summary>
internal sealed class GpuSegment
{
    public int Pass;
    public int FirstCommand;
    public int CommandCount;

    /// <summary>
    /// A bucket's command in the segment by its GPU id, the top bit set when it has a fade command, all ones for none. A
    /// fading segment's map is twice as long: the second half holds each bucket's fade command, at its GPU id past the first.
    /// </summary>
    public uint[] Map = [];
    public int MapLength;
    public bool Fades;
    public uint Words;
    public GpuCullView View;
}

/// <summary>What one pass of one view draws this frame: the instance list, the indirect commands, their draw records and the calls over them.</summary>
internal sealed class DrawList
{
    /// <summary>The copies of the view's scene its renderables read this frame.</summary>
    public SceneCopies Copies;

    /// <summary>The bits of an instance word holding its object, the rest carrying a cross fade.</summary>
    public const uint ObjectMask = 0xFFFFFF;

    public uint[] Instances = new uint[256];
    public int InstanceCount;
    public IndirectDrawIndexedArguments[] Commands = new IndirectDrawIndexedArguments[64];
    public DrawRecord[] Records = new DrawRecord[64];
    public int CommandCount;
    public readonly List<DrawCall> Calls = [];

    /// <summary>The commands the GPU cull fills, after those the CPU wrote, or null.</summary>
    public GpuSegment? Gpu;
    private readonly GpuSegment _gpu = new();

    public void Clear()
    {
        InstanceCount = 0;
        CommandCount = 0;
        Calls.Clear();
        Gpu = null;
    }

    public GpuSegment StartGpu()
    {
        Gpu = _gpu;
        return _gpu;
    }

    /// <summary>Adds another list's commands, records and calls after this one's.</summary>
    public void Append(DrawList other)
    {
        int first = CommandCount, count = other.CommandCount;
        if (Commands.Length < first + count)
        {
            int length = Math.Max(first + count, Commands.Length * 2);
            Array.Resize(ref Commands, length);
            Array.Resize(ref Records, length);
        }
        Array.Copy(other.Commands, 0, Commands, first, count);
        Array.Copy(other.Records, 0, Records, first, count);
        CommandCount += count;
        if (first > 0)
        {
            foreach (ref IndirectDrawIndexedArguments command in Commands.AsSpan(first, count))
                command.FirstInstance += (uint)first;
        }
        foreach (DrawCall call in other.Calls)
        {
            if (Calls.Count > 0 && Calls[^1] is var last && last with { FirstCommand = 0, CommandCount = 0 } == call with { FirstCommand = 0, CommandCount = 0 }
                && last.FirstCommand + last.CommandCount == first + call.FirstCommand)
                Calls[^1] = last with { CommandCount = last.CommandCount + call.CommandCount };
            else
                Calls.Add(call with { FirstCommand = first + call.FirstCommand });
        }
    }

    public void AddInstance(uint objectIndex)
    {
        if (InstanceCount == Instances.Length)
            Array.Resize(ref Instances, Instances.Length * 2);
        Instances[InstanceCount++] = objectIndex;
    }

    public void AddCommand(in IndirectDrawIndexedArguments command, in DrawRecord record)
    {
        if (CommandCount == Commands.Length)
        {
            Array.Resize(ref Commands, Commands.Length * 2);
            Array.Resize(ref Records, Records.Length * 2);
        }
        Commands[CommandCount] = command with { FirstInstance = (uint)CommandCount };
        Records[CommandCount] = record with { FirstInstance = command.FirstInstance };
        CommandCount++;
    }

    /// <summary>Draws one more instance with the last command, whose instances end where the list ends.</summary>
    public void ExtendLast() => Commands[CommandCount - 1].InstanceCount++;

    /// <summary>Adds a command to the last call when program, page, topology and winding all match, else starts a call.</summary>
    public void Merge(ushort program, int page, PrimitiveTopology topology, bool mirrored)
    {
        int command = CommandCount - 1;
        if (Calls.Count > 0)
        {
            DrawCall last = Calls[^1];
            if (last.Program == program && last.Page == page && last.Topology == topology && last.Mirrored == mirrored && last.FirstCommand + last.CommandCount == command)
            {
                Calls[^1] = last with { CommandCount = last.CommandCount + 1 };
                return;
            }
        }
        Calls.Add(new DrawCall(program, page, topology, mirrored, command, 1));
    }
}

/// <summary>
/// The persistent draw buckets of one world. A bucket is one indirect command: a mesh chunk drawn by one program, for
/// the objects that use it. Buckets change only when renderables, their meshes, materials or flags change, never when
/// objects move. Per view, culling and a compaction turn them into a <see cref="DrawList"/> per pass. Transparent
/// submeshes are items instead, sorted per view back to front.
/// </summary>
internal sealed class BucketSet
{
    /// <summary>
    /// Pass types drawn from buckets: the built in three, opaque only, then any a feature asked for, drawn for every
    /// material with that pass. Transparent forward items are sorted per object.
    /// </summary>
    private readonly List<PassType> _passes = [PassType.Prepass, PassType.Forward, PassType.ShadowCaster];
    private const int BuiltInPasses = 3;

    internal readonly record struct BucketId(int Pass, ushort Program, int Queue, int Page, PrimitiveTopology Topology, bool Mirrored, uint Chunk, Material? Own);

    private readonly record struct Membership(Bucket Bucket, int Pass, byte Level, bool Fades);

    // A run of an object's memberships of one pass and level, so a build reads only those it draws
    private readonly record struct MemberRange(int Pass, byte Level, int Start, int Count);

    internal readonly record struct ChunkRef(uint Chunk, int ChunkInMesh, uint FirstIndex, uint IndexCount);

    /// <summary>One submesh of one object drawn on its own rather than through a bucket, with its chunks: a world transparent, or a provider's item for one view.</summary>
    internal sealed class ItemDraw
    {
        public bool Provided;
        public float Depth;
        public TransparentOrder Sort;
        public uint MaterialSlot;
        public bool Shared;
        public bool Consecutive;
        public uint InstanceCount;
        public int FirstCommand;
        public required int Pass;
        public required int Object;
        public required ushort Program;

        /// <summary>The program drawing the back faces before Program draws the front ones, -1 when Program draws both, see <see cref="MaterialDraw.Sides"/>.</summary>
        public int BackProgram = -1;
        public required int Page;
        public required PrimitiveTopology Topology;
        public required bool Mirrored;
        public required int Queue;
        public required uint SubMesh;
        public required ChunkRef[] Chunks;
        public int Position;

        /// <summary>The level of detail of its object it draws.</summary>
        public int Level;

        /// <summary>The material its level draws with in place of the renderable's, or null.</summary>
        public Material? Own;
    }

    internal sealed class Bucket
    {
        public required BucketId Id;
        public required int Queue;
        public required int MeshId;
        public required uint ChunkInMesh;
        public required uint FirstIndex;
        public required uint IndexCount;
        public required uint SubMesh;
        public required bool MultiChunk;

        /// <summary>The material its level draws with in place of the renderable's, whose slot its commands carry, or null.</summary>
        public Material? Own;
        public ulong Key;

        /// <summary>The memberships in it, a renderable having one for each of its levels that draws through it.</summary>
        public int Count;

        /// <summary>How many of them are of renderables with several levels, the only ones that cross fade.</summary>
        public int Fadeable;

        /// <summary>The objects a sparse build found in it.</summary>
        public int BuildStamp;
        public int[] Found = [];
        public int FoundCount;

        /// <summary>The instance words of the cross fading objects a build found, and the program they draw with, -1 when they cannot fade.</summary>
        public uint[] Fading = [];
        public int FadingCount;
        public int FadeProgram = -1;
        public bool FadeResolved;

        /// <summary>A dense id the GPU cull's shapes name the bucket by.</summary>
        public int GpuId;
        public int Pass => Id.Pass;
        public ushort Program => Id.Program;
        public int Page => Id.Page;
        public PrimitiveTopology Topology => Id.Topology;
        public bool Mirrored => Id.Mirrored;
        public uint Chunk => Id.Chunk;
    }

    /// <summary>What a pass needs of a bucket to order and draw it, kept side by side as a pass may have a great many.</summary>
    private struct OrderedBucket(Bucket bucket)
    {
        public readonly Bucket Bucket = bucket;
        public ulong Key = bucket.Key;
        public readonly uint Chunk = bucket.Chunk, FirstIndex = bucket.FirstIndex, IndexCount = bucket.IndexCount, SubMesh = bucket.SubMesh;
        public readonly int GpuId = bucket.GpuId, Page = bucket.Page;
        public int Count = bucket.Count, Fadeable = bucket.Fadeable;
        public readonly ushort Program = bucket.Program;
        public readonly PrimitiveTopology Topology = bucket.Topology;
        public readonly bool Mirrored = bucket.Mirrored, HasOwn = bucket.Own != null;
    }

    /// <summary>A pass's buckets by key, and what changed since they were last put in order.</summary>
    private sealed class PassOrder
    {
        public List<OrderedBucket> Sorted = [];
        public List<OrderedBucket> Merged = [];
        public readonly List<Bucket> Added = [];
        public bool Dirty;
        public bool KeysChanged;
        private int _roomForAdded = 256;

        /// <summary>Takes a new bucket. Passes nothing draws are never put in order, so emptied buckets leave here as well.</summary>
        public void Add(Bucket bucket)
        {
            if (Added.Count >= _roomForAdded)
            {
                Added.RemoveAll(static b => b.Count == 0);
                _roomForAdded = Math.Max(256, Added.Count * 2);
            }
            Added.Add(bucket);
            Dirty = true;
        }
    }

    /// <summary>The commands the GPU cull fills for a pass, the same for every view drawing it alike until a bucket changes.</summary>
    private sealed class Segment
    {
        public readonly DrawList List = new();
        public readonly List<(int Command, Material Own)> OwnMaterials = [];
        public uint[] Map = [];
        public int MapLength;
        public uint Words;
        public int Version = -1;
    }

    private readonly Dictionary<(int Pass, EarlyDepth? Lit, bool Fades), Segment> _segments = [];

    // Counts up whenever a bucket gains or loses a renderable or changes its place
    private int _version;

    private readonly RenderWorld.RenderSide _world;
    private readonly DrawPrograms _programs;
    private readonly Dictionary<BucketId, Bucket> _buckets = [];
    private readonly List<PassOrder> _orders = [new(), new(), new()];
    private List<Membership>[] _members = [];
    private MemberRange[]?[] _ranges = [];
    private readonly Dictionary<Material, HashSet<int>> _materialUsers = [];
    private List<Material>?[] _objectMaterials = [];
    private readonly Dictionary<int, int> _queueRanks = [];
    private readonly Dictionary<int, int> _queueUse = [];
    private readonly HashSet<int> _unionQueues = [];
    private readonly Dictionary<int, int> _unionRanks = [];
    private bool _ranksDirty;
    private readonly HashSet<int> _rebuild = [];
    private readonly List<(ulong Key, int Bucket, ushort Program, int FirstInstance, int Count)> _prepass = [];
    private readonly List<ItemDraw> _transparent = [];
    private List<ItemDraw>?[] _transparentOf = [];
    private readonly List<SortEntry> _sorted = [];
    private readonly List<ulong> _sortLevels = [];
    private Comparison<SortEntry>? _compareSort;
    private Comparison<Bucket>? _comparePlace;
    private bool[] _visible = [];
    private byte[] _level = [];
    private byte[] _from = [];
    private byte[] _fade = [];
    private const byte NoLevel = byte.MaxValue;
    private readonly List<int> _visibleList = [];
    private readonly List<int> _candidates = [];
    private readonly List<Bucket> _touched = [];
    private int _buildStamp;
    private readonly RenderableTree _tree;

    // Renderables the GPU culls stay out of this tree, which the CPU culls the rest by
    private readonly RenderableTree _cpuTree;
    private bool[] _onGpu = [];
    private readonly List<int> _rebuilt = [];
    private GpuCullView? _gpuView;
    private ShadowReceivers? _receivers;
    private int _gpuIds;

    // Each bucket's place in its pass's order by GPU id, -1 until it is put in order
    private int[] _placeOf = [];
    private readonly Stack<int> _freeGpuIds = new();
    private Shape?[] _shapeOf = [];
    private readonly Dictionary<uint[], Shape> _shapes = [with(new WordsComparer())];
    private readonly RangeAllocator _shapeSpace = new(1u << 28);
    private int[] _chunkStamp = [];
    private int[] _chunkStart = [];
    private bool[] _chunkVisible = new bool[256];
    private int _chunkCount;
    private int _cullStamp;

    public BucketSet(RenderWorld.RenderSide world, DrawPrograms programs, bool gpuCulling = false)
    {
        _world = world;
        _programs = programs;
        _tree = new RenderableTree(world);
        GpuCulling = gpuCulling;
        _cpuTree = new RenderableTree(world, index => index >= _onGpu.Length || !_onGpu[index]);
    }

    /// <summary>
    /// Whether views cull on the GPU the renderables it can draw, those neither deforming nor transparent anywhere, the
    /// CPU culling the rest as before. Their commands come out of <see cref="Build"/> as a <see cref="GpuSegment"/>.
    /// </summary>
    public bool GpuCulling { get; }

    /// <summary>Whether this frame's views cull on the GPU, off for frames whose command streams tools record, which name what each draw draws.</summary>
    public bool UseGpu { get; set; } = true;

    public int BucketCount => _buckets.Count;

    public int TransparentCount => _transparent.Count;

    /// <summary>The index of a pass type's buckets, bucketing every renderable for it the first time it is asked for. Render thread.</summary>
    public int Pass(PassType type)
    {
        int pass = _passes.IndexOf(type);
        if (pass >= 0)
            return pass;

        pass = _passes.Count;
        _passes.Add(type);
        _orders.Add(new PassOrder());
        _rebuilt.Clear();
        for (int index = 0; index < _world.Capacity; index++)
        {
            if (!_world.Alive[index])
                continue;
            for (int level = 0; level < _world.LevelCount(index); level++)
            {
                if (_world.LevelPlacement(index, level) is not { } placement)
                    continue;
                AddToPass(index, pass, placement, level);
                if ((_world.Flags[index] & RenderableFlags.ShadowsOnly) == 0)
                    AddTransparent(index, placement, _world.Mirrored[index], pass, level);
            }
            Group(index);
            if (!GpuCulling)
                continue;
            ReleaseShape(index);
            AssignShape(index);
            _rebuilt.Add(index);
        }
        if (GpuCulling)
            _cpuTree.Update(_rebuilt, []);
        RefreshRanks();
        return pass;
    }

    /// <summary>A copy of a pass's buckets in the order they draw.</summary>
    public IReadOnlyList<Bucket> Ordered(int pass)
    {
        Order(pass);
        List<Bucket> ordered = [];
        foreach (ref readonly OrderedBucket bucket in CollectionsMarshal.AsSpan(_orders[pass].Sorted))
            ordered.Add(bucket.Bucket);
        return ordered;
    }

    /// <summary>
    /// Rebuilds the buckets of renderables whose draws changed, and of every renderable using a material whose draws
    /// changed, and moves changed renderables in the culling trees. Render thread.
    /// </summary>
    public void Update(List<int> drawChanged, List<int> boundsChanged, IReadOnlyList<Material> changedMaterials)
    {
        _tree.Update(drawChanged, boundsChanged);
        _rebuild.Clear();
        foreach (int index in drawChanged)
            _rebuild.Add(index);
        foreach (Material material in changedMaterials)
        {
            if (_materialUsers.TryGetValue(material, out HashSet<int>? users))
                _rebuild.UnionWith(users);
        }

        foreach (int index in _rebuild)
        {
            RemoveObject(index);
            if (index < _world.Capacity && _world.Alive[index])
                AddObject(index);
        }
        if (GpuCulling)
        {
            _rebuilt.Clear();
            _rebuilt.AddRange(_rebuild);
            _cpuTree.Update(_rebuilt, boundsChanged);
        }

        RefreshRanks();
    }

    private void RefreshRanks()
    {
        if (!_ranksDirty)
            return;
        RankQueues();
        foreach (Bucket bucket in _buckets.Values)
            bucket.Key = Key(bucket);
        foreach (PassOrder order in _orders)
            order.KeysChanged = order.Dirty = true;
        _version++;
        _ranksDirty = false;
    }

    /// <summary>
    /// Fills the draw list of a pass from the last <see cref="Cull(in CullFrustum, uint, CasterFilter, RenderableFlags)"/>: visible objects, then their chunk box when the mesh
    /// has several chunks. Empty commands are left out. Prepass commands are sorted near to far by their nearest visible
    /// instance.
    /// </summary>
    public void Build(int pass, in CullFrustum frustum, DrawList list, ProvidedItems? provided = null, EarlyDepth? lit = null)
    {
        list.Clear();
        Order(pass);
        bool prepass = pass == 0;
        _prepass.Clear();

        // The visible objects' buckets of this pass, in the pass's order, each with its objects in index order. The
        // prepass, forward and GBuffer passes draw both levels of a cross fading object, the others its incoming level alone
        bool fades = Fades(pass);
        _buildStamp++;
        _touched.Clear();
        foreach (int index in _visibleList)
        {
            if (index >= _ranges.Length || _ranges[index] is not { } ranges)
                continue;
            ReadOnlySpan<Membership> members = CollectionsMarshal.AsSpan(_members[index]);
            bool fading = fades && _from[index] != NoLevel;
            foreach (MemberRange range in ranges)
            {
                if (range.Pass != pass)
                    continue;
                bool outgoing = fading && range.Level == _from[index];
                if (range.Level != _level[index] && !outgoing)
                    continue;
                for (int m = range.Start; m < range.Start + range.Count; m++)
                    Find(members[m].Bucket, index, fading, outgoing);
            }
        }
        _touched.Sort(_comparePlace ??= (a, c) => PlaceOf(a).CompareTo(PlaceOf(c)));

        for (int b = 0; b < _touched.Count; b++)
        {
            Bucket bucket = _touched[b];
            if (LeftToGBuffer(pass, bucket.Program, lit))
                continue;
            int first = list.InstanceCount;
            float nearest = float.MaxValue;
            for (int i = 0; i < bucket.FoundCount; i++)
            {
                int index = bucket.Found[i];
                if (bucket.MultiChunk && !ChunkVisible(frustum, index, (int)bucket.ChunkInMesh))
                    continue;
                list.AddInstance((uint)index);
                if (prepass)
                    nearest = MathF.Min(nearest, Distance(frustum, index));
            }
            Add(list, bucket, b, bucket.Program, first, nearest, prepass);

            // An outgoing level's chunks are not the ones the view tested, so each of them draws
            first = list.InstanceCount;
            nearest = float.MaxValue;
            for (int i = 0; i < bucket.FadingCount; i++)
            {
                uint word = bucket.Fading[i];
                int index = (int)(word & DrawList.ObjectMask);
                if (bucket.MultiChunk && word >> 31 == 0 && !ChunkVisible(frustum, index, (int)bucket.ChunkInMesh))
                    continue;
                list.AddInstance(word);
                if (prepass)
                    nearest = MathF.Min(nearest, Distance(frustum, index));
            }
            if (bucket.FadingCount > 0)
                Add(list, bucket, b, (ushort)bucket.FadeProgram, first, nearest, prepass);
        }

        if (prepass)
        {
            _prepass.Sort((a, c) => a.Key.CompareTo(c.Key));
            foreach ((_, int b, ushort program, int first, int count) in _prepass)
                Emit(list, _touched[b], program, first, count);
        }
        if (_gpuView is { } view)
            AppendGpu(pass, list, view, lit);
        if (provided != null)
        {
            foreach (ItemDraw item in provided.Opaque)
            {
                if (LeftToGBuffer(pass, item.Program, lit))
                {
                    item.FirstCommand = -1;
                    continue;
                }
                item.FirstCommand = list.CommandCount;
                EmitProvided(list, item);
            }
        }
        if (pass >= BuiltInPasses)
            AppendTransparent(frustum, list, pass, provided?.Sorted);
    }

    private bool Fades(int pass) => pass < 2 || _passes[pass] == PassType.GBuffer;

    // In a view that lights its GBuffer, lit being its early depth, a surface the GBuffer holds leaves the forward
    // pass, and the prepass too unless the view draws it there first
    private bool LeftToGBuffer(int pass, ushort program, EarlyDepth? lit)
    {
        if (lit is not { } early || pass > 1 || _programs[program].Shader.PassIndex(PassType.GBuffer) < 0)
            return false;
        return pass == 1 || !_programs.EarlyDepthDraws(program, early);
    }

    private void AppendGpu(int pass, DrawList list, in GpuCullView view, EarlyDepth? lit)
    {
        bool fades = Fades(pass) && view.Lod.FadeSeconds > 0 && view.Lod.State != null;
        if (!_segments.TryGetValue((pass, lit, fades), out Segment? built))
            _segments[(pass, lit, fades)] = built = new Segment();
        if (built.Version != _version)
            BuildSegment(built, pass, lit, fades);
        foreach ((int command, Material own) in built.OwnMaterials)
            built.List.Records[command].SubMesh = own.Slot;

        GpuSegment segment = list.StartGpu();
        segment.Pass = pass;
        segment.FirstCommand = list.CommandCount;
        segment.CommandCount = built.List.CommandCount;
        segment.Fades = fades;
        segment.View = view;
        segment.Map = built.Map;
        segment.MapLength = built.MapLength;
        segment.Words = built.Words;
        list.Append(built.List);
    }

    // A command for every bucket of the pass with no instances, then a fade command for each that can fade when the view
    // fades, which the GPU cull fills
    private void BuildSegment(Segment segment, int pass, EarlyDepth? lit, bool fades)
    {
        Order(pass);
        DrawList list = segment.List;
        list.Clear();
        segment.OwnMaterials.Clear();
        // A fading list's map has a second half, the fade command of each bucket that has one
        segment.MapLength = fades ? _gpuIds * 2 : _gpuIds;
        if (segment.Map.Length < segment.MapLength)
            segment.Map = new uint[Math.Max(segment.MapLength, segment.Map.Length * 2)];
        Array.Fill(segment.Map, uint.MaxValue, 0, segment.MapLength);

        // Every bucket's command, then the fade commands after them, each run in program order so neighbours of one
        // program share a call. Interleaved, a fade command between every two would split every call in two. A command's
        // instances start where the ones before it end, each given room for all its bucket's renderables, so the GPU
        // needs no pass to count them first.
        int words = 0, program = -1;
        bool left = false;
        foreach (ref readonly OrderedBucket bucket in CollectionsMarshal.AsSpan(_orders[pass].Sorted))
        {
            if (bucket.Program != program)
                (program, left) = (bucket.Program, LeftToGBuffer(pass, bucket.Program, lit));
            if (left)
                continue;
            segment.Map[bucket.GpuId] = (uint)list.CommandCount;
            if (bucket.HasOwn)
                segment.OwnMaterials.Add((list.CommandCount, bucket.Bucket.Own!));
            list.AddCommand(
                new IndirectDrawIndexedArguments { IndexCount = bucket.IndexCount, FirstIndex = bucket.FirstIndex, FirstInstance = (uint)words },
                bucket.HasOwn ? Record(bucket.Chunk, bucket.SubMesh, bucket.Bucket.Own) : new DrawRecord { Chunk = bucket.Chunk, SubMesh = bucket.SubMesh });
            list.Merge(bucket.Program, bucket.Page, bucket.Topology, bucket.Mirrored);
            words += bucket.Count;
        }
        if (fades)
        {
            foreach (ref readonly OrderedBucket ordered in CollectionsMarshal.AsSpan(_orders[pass].Sorted))
            {
                if (ordered.Fadeable == 0)
                    continue;
                Bucket bucket = ordered.Bucket;
                if (FadeProgram(bucket) < 0 || LeftToGBuffer(pass, bucket.Program, lit))
                    continue;
                segment.Map[bucket.GpuId] |= 1u << 31;
                segment.Map[_gpuIds + bucket.GpuId] = (uint)list.CommandCount;
                if (bucket.Own != null)
                    segment.OwnMaterials.Add((list.CommandCount, bucket.Own));
                Emit(list, bucket, (ushort)bucket.FadeProgram, words, 0);
                words += bucket.Fadeable;
            }
        }
        segment.Words = (uint)words;
        segment.Version = _version;
    }

    /// <summary>
    /// Fills the late part of a pass of a view that culls what is hidden: the pass's GPU commands again, with instances
    /// of their own, for the renderables its late cull finds in view.
    /// </summary>
    public void BuildLate(int pass, DrawList list, EarlyDepth? lit)
    {
        list.Clear();
        if (_gpuView is { } view)
            AppendGpu(pass, list, view, lit);
    }

    /// <summary>
    /// Fills the transparent draw list from the last <see cref="Cull(in CullFrustum, uint, CasterFilter, RenderableFlags)"/>: every visible transparent item, sorted by queue,
    /// sort bias, then back to front. Adjacent items of the same program, page, topology, winding and chunk share a command.
    /// </summary>
    public void BuildTransparent(in CullFrustum frustum, DrawList list, List<ItemDraw>? provided = null)
    {
        list.Clear();
        AppendTransparent(frustum, list, 1, provided);
    }

    // The visible transparent items of a pass, back to front, after what the list holds, providers' items among them
    private void AppendTransparent(in CullFrustum frustum, DrawList list, int pass, List<ItemDraw>? provided = null)
    {
        _sorted.Clear();
        _sortLevels.Clear();
        Dictionary<int, int> ranks = RanksWith(provided);
        foreach (ItemDraw item in _transparent)
        {
            if (item.Pass == pass && _visible[item.Object] && item.Level == _level[item.Object])
                _sorted.Add(SortEntryOf(item, _world.Sort[item.Object], ranks.GetValueOrDefault(item.Queue), frustum.SortDepth(_world.WorldCenter[item.Object]), frustum));
        }
        if (provided != null)
        {
            foreach (ItemDraw item in provided)
                _sorted.Add(SortEntryOf(item, item.Sort, ranks.GetValueOrDefault(item.Queue), item.Depth, frustum));
        }
        _sorted.Sort(_compareSort ??= CompareSort);

        DrawCommandRef previous = new(0, -1, default, false, 0, -1);
        foreach (SortEntry entry in _sorted)
        {
            ItemDraw item = entry.Item;
            if (item.Provided)
            {
                item.FirstCommand = list.CommandCount;
                EmitProvided(list, item);
                previous = new(0, -1, default, false, 0, -1);
                continue;
            }
            bool multiChunk = item.Chunks.Length > 1;
            for (int side = item.BackProgram >= 0 ? 0 : 1; side < 2; side++)
            {
                ushort program = side == 0 ? (ushort)item.BackProgram : item.Program;
                foreach (ChunkRef chunk in item.Chunks)
                {
                    if (multiChunk && !ChunkVisible(frustum, item.Object, chunk.ChunkInMesh))
                        continue;

                    DrawCommandRef current = new(program, item.Page, item.Topology, item.Mirrored, chunk.Chunk, list.CommandCount);
                    list.AddInstance((uint)item.Object);
                    if (list.CommandCount > 0 && previous == current with { Command = previous.Command } && previous.Command == list.CommandCount - 1)
                    {
                        list.ExtendLast();
                        continue;
                    }

                    list.AddCommand(
                        new IndirectDrawIndexedArguments { IndexCount = chunk.IndexCount, InstanceCount = 1, FirstIndex = chunk.FirstIndex, FirstInstance = (uint)(list.InstanceCount - 1) },
                        Record(chunk.Chunk, item.SubMesh, item.Own));
                    list.Merge(program, item.Page, item.Topology, item.Mirrored);
                    previous = current;
                }
            }
        }
    }

    private readonly record struct DrawCommandRef(ushort Program, int Page, PrimitiveTopology Topology, bool Mirrored, uint Chunk, int Command);

    // The world's queue ranks, or ranks over its queues and providers' when a provider draws in a queue the world does not use
    private Dictionary<int, int> RanksWith(List<ItemDraw>? provided)
    {
        if (provided == null)
            return _queueRanks;
        bool missing = false;
        foreach (ItemDraw item in provided)
            missing |= !_queueRanks.ContainsKey(item.Queue);
        if (!missing)
            return _queueRanks;
        _unionQueues.Clear();
        _unionQueues.UnionWith(_queueRanks.Keys);
        foreach (ItemDraw item in provided)
            _unionQueues.Add(item.Queue);
        Rank(_unionQueues, _unionRanks);
        return _unionRanks;
    }

    private readonly record struct SortEntry(int Start, int Levels, ulong Tie, ItemDraw Item);

    // Two words a level, outermost group first and the item's own last: order then queue rank, then depth back to front then group id
    private SortEntry SortEntryOf(ItemDraw item, in TransparentOrder order, int rank, float depth, in CullFrustum frustum)
    {
        int start = _sortLevels.Count;
        foreach (SortGroupLevel group in order.Groups ?? [])
            AddSortLevel(group.Order, rank, frustum.SortDepth(group.Anchor), group.Id);
        AddSortLevel(order.Order, rank, depth, 0);
        return new SortEntry(start, (_sortLevels.Count - start) / 2, (ulong)item.Program << 32 | (uint)item.Object, item);
    }

    private void AddSortLevel(int order, int rank, float depth, uint id)
    {
        _sortLevels.Add((ulong)((uint)order ^ 0x80000000u) << 32 | (uint)rank);
        _sortLevels.Add(BackToFront(depth) << 32 | id);
    }

    // Larger depths first, negative ones after every positive one
    private static ulong BackToFront(float depth)
    {
        uint bits = BitConverter.SingleToUInt32Bits(depth);
        return ~((bits & 0x80000000u) != 0 ? ~bits : bits | 0x80000000u);
    }

    private int CompareSort(SortEntry a, SortEntry b)
    {
        ReadOnlySpan<ulong> levels = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sortLevels);
        int words = Math.Min(a.Levels, b.Levels) * 2;
        for (int i = 0; i < words; i++)
        {
            int c = levels[a.Start + i].CompareTo(levels[b.Start + i]);
            if (c != 0)
                return c;
        }
        int depth = a.Levels.CompareTo(b.Levels);
        return depth != 0 ? depth : a.Tie.CompareTo(b.Tie);
    }

    /// <summary>A provider's item into a list: a command per chunk, through its own object or shared by its instances.</summary>
    internal static void EmitProvided(DrawList list, ItemDraw item)
    {
        for (int side = item.BackProgram >= 0 ? 0 : 1; side < 2; side++)
        {
            ushort program = side == 0 ? (ushort)item.BackProgram : item.Program;
            foreach (ChunkRef chunk in item.Chunks)
                EmitProvidedChunk(list, item, chunk, program);
        }
    }

    private static void EmitProvidedChunk(DrawList list, ItemDraw item, ChunkRef chunk, ushort program)
    {
        uint flags = DrawRecord.DirectSlot | (item.Shared ? DrawRecord.SharedObject : 0) | (item.Consecutive ? DrawRecord.ConsecutiveObjects : 0);
        if (!item.Shared)
            list.AddInstance((uint)item.Object);
        list.AddCommand(
            new IndirectDrawIndexedArguments
            {
                IndexCount = chunk.IndexCount,
                InstanceCount = item.Shared ? item.InstanceCount : 1,
                FirstIndex = chunk.FirstIndex,
                FirstInstance = item.Shared ? 0 : (uint)(list.InstanceCount - 1),
            },
            new DrawRecord { Chunk = chunk.Chunk, Object = (uint)item.Object, Flags = flags, SubMesh = item.MaterialSlot });
        list.Merge(program, item.Page, item.Topology, item.Mirrored);
    }

    /// <summary>The commands an item adds to a list, before culling of its chunks.</summary>
    internal static int CommandsOf(ItemDraw item) => item.Chunks.Length * (item.BackProgram >= 0 ? 2 : 1);

    // A level with a material of its own reads that material's slot rather than the renderable's slice
    private static DrawRecord Record(uint chunk, uint subMesh, Material? own)
        => own == null ? new DrawRecord { Chunk = chunk, SubMesh = subMesh } : new DrawRecord { Chunk = chunk, SubMesh = own.Slot, Flags = DrawRecord.DirectSlot };

    // Adds an object to a bucket's objects this build, cross fading ones to its fading words
    private void Find(Bucket found, int index, bool fading, bool outgoing)
    {
        if (found.BuildStamp != _buildStamp)
        {
            found.BuildStamp = _buildStamp;
            found.FoundCount = 0;
            found.FadingCount = 0;
            _touched.Add(found);
        }
        if (fading && FadeProgram(found) >= 0)
        {
            if (found.FadingCount == found.Fading.Length)
                Array.Resize(ref found.Fading, Math.Max(4, found.Fading.Length * 2));
            found.Fading[found.FadingCount++] = (uint)index | (uint)_fade[index] << 24 | (outgoing ? 1u << 31 : 0);
            return;
        }
        if (outgoing)
            return;
        if (found.FoundCount == found.Found.Length)
            Array.Resize(ref found.Found, Math.Max(4, found.Found.Length * 2));
        found.Found[found.FoundCount++] = index;
    }

    // Emits the instances added since first, or queues them to be sorted near to far in the prepass
    private void Add(DrawList list, Bucket bucket, int b, ushort program, int first, float nearest, bool prepass)
    {
        int count = list.InstanceCount - first;
        if (count == 0)
            return;
        if (prepass)
            _prepass.Add((PrepassKey(bucket, nearest), b, program, first, count));
        else
            Emit(list, bucket, program, first, count);
    }

    private static void Emit(DrawList list, Bucket bucket, ushort program, int first, int count)
    {
        list.AddCommand(
            new IndirectDrawIndexedArguments { IndexCount = bucket.IndexCount, InstanceCount = (uint)count, FirstIndex = bucket.FirstIndex, FirstInstance = (uint)first },
            Record(bucket.Chunk, bucket.SubMesh, bucket.Own));
        list.Merge(program, bucket.Page, bucket.Topology, bucket.Mirrored);
    }

    // The program a bucket's cross fading instances draw with, made the first time one fades, -1 when its pass has none
    private int FadeProgram(Bucket bucket)
    {
        if (bucket.FadeResolved)
            return bucket.FadeProgram;
        bucket.FadeResolved = true;
        if (_programs.TryFading(bucket.Program, bucket.Pass == 0 || _passes[bucket.Pass] == PassType.GBuffer, out ushort fading))
        {
            bucket.FadeProgram = fading;
            _programs.Acquire(fading);
        }
        return bucket.FadeProgram;
    }

    /// <summary>
    /// Culls the world for one view, once for all of its passes: objects whose layer the culling mask has, not hidden,
    /// with their sphere in the frustum. Which passes an object draws in is decided by its buckets. Deforming objects it
    /// sees deform this frame.
    /// </summary>
    public void Cull(in CullFrustum frustum, uint cullingMask, CasterFilter filter = CasterFilter.All, RenderableFlags hidden = RenderableFlags.Hidden)
        => Cull(frustum, cullingMask, LodView.OwnMesh, filter, hidden);

    /// <summary>Culls as the other overload does, each renderable at the level of detail the view picks for it.</summary>
    public void Cull(in CullFrustum frustum, uint cullingMask, in LodView lod, CasterFilter filter = CasterFilter.All, RenderableFlags hidden = RenderableFlags.Hidden, ShadowReceivers? receivers = null)
    {
        bool gpu = GpuCulling && UseGpu;
        _gpuView = gpu ? new GpuCullView(frustum, cullingMask, filter, hidden, lod, receivers) : null;
        _receivers = receivers;
        CullObjects(gpu ? _cpuTree : _tree, frustum, cullingMask, lod, filter, hidden);
        _receivers = null;
        foreach (int index in _world.Deforming)
        {
            if (index < _visible.Length && _visible[index])
                _world.DeformSeen[index] = _world.DeformStamp;
        }
    }

    private void CullObjects(RenderableTree tree, in CullFrustum frustum, uint cullingMask, in LodView lod, CasterFilter filter = CasterFilter.All, RenderableFlags hidden = RenderableFlags.Hidden)
    {
        if (_visible.Length < _world.Capacity)
        {
            _visible = new bool[_world.Capacity];
            _level = new byte[_world.Capacity];
            _from = new byte[_world.Capacity];
            _fade = new byte[_world.Capacity];
            Array.Resize(ref _chunkStamp, _world.Capacity);
            Array.Resize(ref _chunkStart, _world.Capacity);
        }
        _cullStamp++;
        _chunkCount = 0;
        foreach (int index in _visibleList)
            _visible[index] = false;
        _visibleList.Clear();

        lod.State?.Begin(_world.Capacity);
        tree.Cull(frustum, _candidates);
        foreach (int index in _candidates)
        {
            if (_world.Alive[index]
                && (_world.Flags[index] & hidden) == 0
                && (filter == CasterFilter.All || _world.CachesShadow(index) == (filter == CasterFilter.StaticOnly))
                && (_world.LayerMask[index] & cullingMask) != 0
                && frustum.Sphere(_world.WorldCenter[index], _world.WorldRadius[index])
                && (_receivers is not { } receivers || receivers.Reaches(frustum.Relative(_world.WorldCenter[index]), _world.WorldRadius[index])))
            {
                int level = Level(index, lod);
                if (level < 0)
                    continue;
                _level[index] = (byte)level;
                _from[index] = Fading(index, level, lod);
                _visible[index] = true;
                _visibleList.Add(index);
            }
        }
        _visibleList.Sort();
    }

    // The level a view draws a renderable at, -1 when it is under its cull size
    private int Level(int index, in LodView lod)
    {
        int levels = _world.LevelCount(index);
        if (lod.MinSize > 0 && ScreenSize(index, lod) < lod.MinSize)
            return -1;
        if (levels == 1)
            return 0;

        lod.State?.Claim(index, _world.Generation[index]);
        int level = lod.Forced >= 0 ? lod.Forced : _world.ForcedLod[index];
        if (level < 0)
        {
            level = SizeLevel(index, lod, levels);
            if (level < 0)
                return -1;
            lod.State?.Keep(index, level);
            level = Math.Max(level + lod.Offset, lod.Finest);
        }
        level = Math.Min(level, levels - 1);
        while (level > 0 && _world.LevelPlacement(index, level) == null)
            level--;
        return level;
    }

    // The level a renderable fades out of under the view's cross fade, its progress kept in _fade
    private byte Fading(int index, int level, in LodView lod)
    {
        int levels = _world.LevelCount(index);
        if (lod.FadeSeconds <= 0 || lod.State is not { } state || levels == 1)
            return NoLevel;
        (int from, float progress) = state.Draw(index, level, lod.Now, lod.FadeSeconds);
        if (from < 0 || from >= levels || _world.LevelPlacement(index, from) == null)
            return NoLevel;
        _fade[index] = (byte)Math.Clamp((int)(progress * 127), 1, 126);
        return (byte)from;
    }

    // A level coarser than the one the view last drew waits until the size falls the hysteresis share under its own
    private int SizeLevel(int index, in LodView lod, int levels)
    {
        float size = ScreenSize(index, lod);

        int previous = lod.State?.Previous(index) ?? -1;
        if (previous < 0)
            previous = levels;
        LodSet lods = _world.Lods[index]!;
        int level = 0;
        while (level < levels)
        {
            float under = level + 1 < levels ? lods.Levels[level].ScreenSize : lods.CullScreenSize;
            if (level + 1 > previous)
                under *= 1 - lod.Hysteresis;
            if (!(size < under))
                break;
            level++;
        }
        return level == levels ? -1 : level;
    }

    // A renderable's projected diameter over the view height, its LOD bias applied
    private float ScreenSize(int index, in LodView lod)
    {
        float size = _world.WorldRadius[index] * lod.Scale * _world.LodBias[index];
        if (!lod.Orthographic)
        {
            Double3 offset = _world.WorldCenter[index] - lod.Position;
            size /= (float)Math.Max(Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y + offset.Z * offset.Z), 1e-6);
        }
        if (lod.TexelScale > 0)
            size = Math.Min(size, _world.WorldRadius[index] * lod.TexelScale * _world.LodBias[index]);
        return size;
    }

    /// <summary>The static and the moving shadow casters a frustum holds, culling the world for it.</summary>
    public (int Static, int Moving) CountCasters(in CullFrustum frustum, uint cullingMask)
    {
        CullObjects(_tree, frustum, cullingMask, LodView.OwnMesh);
        int statics = 0, moving = 0;
        int pass = _passes.IndexOf(PassType.ShadowCaster);
        foreach (int index in _visibleList)
        {
            if (!InPass(index, pass))
                continue;
            if (_world.CachesShadow(index))
                statics++;
            else
                moving++;
        }
        return (statics, moving);
    }

    private bool InPass(int index, int pass)
    {
        if (index >= _members.Length || _members[index] is not { } members)
            return false;
        foreach (Membership membership in members)
        {
            if (membership.Bucket.Pass == pass && membership.Level == 0)
                return true;
        }
        return false;
    }

    /// <summary>The renderables a change to a material can affect, whether or not a pass draws them now.</summary>
    public IReadOnlyCollection<int> UsersOf(Material material) => _materialUsers.TryGetValue(material, out HashSet<int>? users) ? users : [];

    // Every chunk of an object is tested once per view, the first time any pass asks, and the answers are shared. A
    // deformed copy's chunks are wherever its bones put them, and a bounds override says its vertices move in the
    // shader, so either is as visible as its bounds
    private bool ChunkVisible(in CullFrustum frustum, int index, int chunkInMesh)
    {
        if (_world.Deformed[index] != null || _world.BoundsOverride[index] != null)
            return true;
        if (_chunkStamp[index] != _cullStamp)
        {
            MeshChunk[] chunks = _world.LevelPlacement(index, _level[index])!.Chunks;
            if (_chunkCount + chunks.Length > _chunkVisible.Length)
                Array.Resize(ref _chunkVisible, Math.Max(_chunkCount + chunks.Length, _chunkVisible.Length * 2));
            Double4x4 transform = _world.Transform[index];
            for (int c = 0; c < chunks.Length; c++)
            {
                (Double3 center, Float3 extents) = RenderWorld.RenderSide.TransformBox(transform, chunks[c].Bounds);
                _chunkVisible[_chunkCount + c] = frustum.Box(center, extents);
            }
            _chunkStamp[index] = _cullStamp;
            _chunkStart[index] = _chunkCount;
            _chunkCount += chunks.Length;
        }
        return _chunkVisible[_chunkStart[index] + chunkInMesh];
    }

    private float Distance(in CullFrustum frustum, int index)
    {
        Float3 c = frustum.Relative(_world.WorldCenter[index]);
        if (frustum.DepthPlane is { } plane)
            return MathF.Max(0, plane.X * c.X + plane.Y * c.Y + plane.Z * c.Z + plane.W);
        return MathF.Max(0, MathF.Sqrt(c.X * c.X + c.Y * c.Y + c.Z * c.Z) - _world.WorldRadius[index]);
    }

    private void AddObject(int index)
    {
        if (_world.PlacementOf(index) == null)
            return;

        for (int level = 0; level < _world.LevelCount(index); level++)
        {
            if (_world.LevelPlacement(index, level) is not { } placement)
                continue;
            for (int pass = 0; pass < _passes.Count; pass++)
                AddToPass(index, pass, placement, level);
            if ((_world.Flags[index] & RenderableFlags.ShadowsOnly) == 0)
            {
                AddTransparent(index, placement, _world.Mirrored[index], 1, level);
                for (int pass = BuiltInPasses; pass < _passes.Count; pass++)
                    AddTransparent(index, placement, _world.Mirrored[index], pass, level);
            }
        }
        Group(index);
        if (GpuCulling)
            AssignShape(index);
    }

    // Built in passes draw opaque materials, the shadow pass every caster, transparent ones included; a feature's pass draws every material having it
    private void AddToPass(int index, int pass, MeshPlacement placement, int level)
    {
        RenderableFlags flags = _world.Flags[index];
        bool shadows = _passes[pass] == PassType.ShadowCaster;
        if (shadows ? (flags & RenderableFlags.CastShadows) == 0 : (flags & RenderableFlags.ShadowsOnly) != 0)
            return;
        if (shadows && level > 0 && !_world.Lods[index]!.Levels[level - 1].CastShadows)
            return;

        GpuMesh mesh = level == 0 ? _world.Mesh[index]! : _world.Lods[index]!.Levels[level - 1].Mesh;
        Material? own = OwnMaterial(index, level);
        bool mirrored = _world.Mirrored[index];
        for (int c = 0; c < placement.Chunks.Length; c++)
        {
            MeshChunk chunk = placement.Chunks[c];
            Material? material = own ?? _world.SliceMaterials[_world.SliceBase[index] + (uint)chunk.SubMesh];
            if (material == null)
                continue;
            // Tracked before the checks a material change can flip, so the change rebuilds renderables no pass draws yet
            Track(material, index);
            if (material.IsDisposed || material.Draw is not { } draw || (shadows ? !draw.CastShadows : draw.Transparent))
                continue;
            if (!_programs.TryGet(draw, _passes[pass], out ushort program))
                continue;

            BucketId id = new(pass, program, draw.RenderQueue, placement.Page, placement.SubMeshes[chunk.SubMesh].Topology, mirrored, placement.FirstChunk + (uint)c, own);
            if (!_buckets.TryGetValue(id, out Bucket? bucket))
            {
                bucket = new Bucket
                {
                    Id = id,
                    Queue = draw.RenderQueue,
                    MeshId = mesh.Id,
                    ChunkInMesh = (uint)c,
                    FirstIndex = placement.IndexBase + chunk.IndexStart,
                    IndexCount = chunk.IndexCount,
                    SubMesh = (uint)chunk.SubMesh,
                    MultiChunk = placement.Chunks.Length > 1,
                    Own = own,
                    GpuId = _freeGpuIds.Count > 0 ? _freeGpuIds.Pop() : _gpuIds++
                };
                _buckets[id] = bucket;
                if (bucket.GpuId >= _placeOf.Length)
                    Array.Resize(ref _placeOf, Math.Max(256, bucket.GpuId * 2));
                _placeOf[bucket.GpuId] = -1;
                _programs.Acquire(program);
                UseQueue(bucket.Queue, 1);
                bucket.Key = Key(bucket);
                _orders[pass].Add(bucket);
            }
            bool fades = _world.LevelCount(index) > 1;
            Members(index).Add(new Membership(bucket, pass, (byte)level, fades));
            Resize(bucket, 1, fades);
        }
    }

    private void Resize(Bucket bucket, int delta, bool fades)
    {
        bucket.Count += delta;
        bucket.Fadeable += fades ? delta : 0;
        if (_placeOf[bucket.GpuId] is >= 0 and int place)
        {
            ref OrderedBucket ordered = ref CollectionsMarshal.AsSpan(_orders[bucket.Pass].Sorted)[place];
            (ordered.Count, ordered.Fadeable) = (bucket.Count, bucket.Fadeable);
        }
        _version++;
    }

    private Material? OwnMaterial(int index, int level) => level == 0 ? null : _world.Lods[index]!.Levels[level - 1].Material;

    private void AddTransparent(int index, MeshPlacement placement, bool mirrored, int pass, int level)
    {
        Material? own = OwnMaterial(index, level);
        for (int s = 0; s < placement.SubMeshes.Length; s++)
        {
            Material? material = own ?? _world.SliceMaterials[_world.SliceBase[index] + (uint)s];
            if (material == null || material.IsDisposed || material.Draw is not { } draw || !draw.Transparent)
                continue;
            if (!_programs.TryGet(draw.Sides?.Front ?? draw, _passes[pass], out ushort program))
                continue;
            int back = draw.Sides is { } sides && _programs.TryGet(sides.Back, _passes[pass], out ushort backProgram) ? backProgram : -1;

            List<ChunkRef> chunks = [];
            for (int c = 0; c < placement.Chunks.Length; c++)
            {
                MeshChunk chunk = placement.Chunks[c];
                if (chunk.SubMesh == s)
                    chunks.Add(new ChunkRef(placement.FirstChunk + (uint)c, c, placement.IndexBase + chunk.IndexStart, chunk.IndexCount));
            }
            if (chunks.Count == 0)
                continue;

            ItemDraw item = new()
            {
                Pass = pass,
                Object = index,
                Program = program,
                Page = placement.Page,
                Topology = placement.SubMeshes[s].Topology,
                Mirrored = mirrored,
                Queue = draw.RenderQueue,
                SubMesh = (uint)s,
                Chunks = [.. chunks],
                Position = _transparent.Count,
                BackProgram = back,
                Level = level,
                Own = own,
            };
            _transparent.Add(item);
            _programs.Acquire(program);
            if (back >= 0)
                _programs.Acquire((ushort)back);
            UseQueue(item.Queue, 1);
            if (index >= _transparentOf.Length)
                Array.Resize(ref _transparentOf, Math.Max(index + 1, _transparentOf.Length * 2));
            (_transparentOf[index] ??= []).Add(item);
        }
    }

    private void RemoveObject(int index)
    {
        if (GpuCulling)
            ReleaseShape(index);
        if (index < _transparentOf.Length && _transparentOf[index] is { } items)
        {
            foreach (ItemDraw item in items)
            {
                ItemDraw last = _transparent[^1];
                _transparent[item.Position] = last;
                last.Position = item.Position;
                _transparent.RemoveAt(_transparent.Count - 1);
                UseQueue(item.Queue, -1);
                _programs.Release(item.Program);
                if (item.BackProgram >= 0)
                    _programs.Release((ushort)item.BackProgram);
            }
            items.Clear();
        }

        List<Membership> members = index < _members.Length && _members[index] is { } list ? list : [];
        foreach (Membership membership in members)
        {
            Bucket bucket = membership.Bucket;
            Resize(bucket, -1, membership.Fades);
            if (bucket.Count == 0)
            {
                _buckets.Remove(bucket.Id);
                _freeGpuIds.Push(bucket.GpuId);
                UseQueue(bucket.Queue, -1);
                _programs.Release(bucket.Program);
                if (bucket.FadeProgram >= 0)
                    _programs.Release((ushort)bucket.FadeProgram);
                _orders[bucket.Pass].Dirty = true;
            }
        }
        members.Clear();
        if (index < _ranges.Length)
            _ranges[index] = null;

        if (index < _objectMaterials.Length && _objectMaterials[index] is { } materials)
        {
            foreach (Material material in materials)
            {
                if (_materialUsers.TryGetValue(material, out HashSet<int>? users) && users.Remove(index) && users.Count == 0)
                    _materialUsers.Remove(material);
            }
            materials.Clear();
        }
    }

    private void Track(Material material, int index)
    {
        if (!_materialUsers.TryGetValue(material, out HashSet<int>? users))
        {
            users = [];
            _materialUsers[material] = users;
        }
        if (!users.Add(index))
            return;

        if (index >= _objectMaterials.Length)
            Array.Resize(ref _objectMaterials, Math.Max(index + 1, _objectMaterials.Length * 2));
        (_objectMaterials[index] ??= []).Add(material);
    }

    /// <summary>
    /// The memberships renderables share as the GPU cull reads them, one block of words: levels and passes, the cull
    /// size, the screen size of each level after the first, each level's nearest placed level at or under it 4 bits
    /// apiece, then a run of entries per pass and level as start and count, then the entries, each the bucket's GPU id
    /// and its chunk with the top bit when the chunk is tested on its own.
    /// </summary>
    private sealed class Shape
    {
        public required uint[] Words;
        public required RangeAllocation Range;
        public int Users;
    }

    private sealed class WordsComparer : IEqualityComparer<uint[]>
    {
        public bool Equals(uint[]? a, uint[]? b) => a.AsSpan().SequenceEqual(b);

        public int GetHashCode(uint[] words)
        {
            HashCode hash = new();
            hash.AddBytes(MemoryMarshal.AsBytes(words.AsSpan()));
            return hash.ToHashCode();
        }
    }

    // Puts a renderable the GPU can cull on its shape, else leaves it to the CPU
    private void AssignShape(int index)
    {
        if (index >= _onGpu.Length)
        {
            Array.Resize(ref _onGpu, Math.Max(index + 1, _onGpu.Length * 2));
            Array.Resize(ref _shapeOf, _onGpu.Length);
        }
        bool transparent = index < _transparentOf.Length && _transparentOf[index] is { Count: > 0 };
        if (_world.Deformed[index] != null || _world.Deforming.Contains(index) || transparent || index >= _ranges.Length || _ranges[index] is not { } ranges)
            return;

        uint[] words = ShapeWords(index, ranges);
        if (!_shapes.TryGetValue(words, out Shape? shape))
        {
            if (!_shapeSpace.TryAllocate((uint)words.Length, 1, out RangeAllocation range))
                return;
            shape = new Shape { Words = words, Range = range };
            _shapes[words] = shape;
            for (int w = 0; w < words.Length; w++)
                _world.CullShapes.Edit(range.Offset + (uint)w)[0] = words[w];
        }
        shape.Users++;
        _shapeOf[index] = shape;
        _onGpu[index] = true;
        _world.SetCullShape(index, shape.Range.Offset);
    }

    private void ReleaseShape(int index)
    {
        if (index < _onGpu.Length)
            _onGpu[index] = false;
        if (index < _world.Capacity)
            _world.SetCullShape(index, null);
        if (index >= _shapeOf.Length || _shapeOf[index] is not { } shape)
            return;
        _shapeOf[index] = null;
        if (--shape.Users > 0)
            return;
        _shapes.Remove(shape.Words);
        _shapeSpace.Free(shape.Range);
    }

    private uint[] ShapeWords(int index, MemberRange[] ranges)
    {
        int levels = _world.LevelCount(index), passes = _passes.Count;
        LodSet? lods = levels > 1 ? _world.Lods[index] : null;
        List<uint> words = [(uint)levels | (uint)passes << 8, BitConverter.SingleToUInt32Bits(lods?.CullScreenSize ?? 0)];
        for (int level = 0; level < LodSet.MaxLevels; level++)
            words.Add(BitConverter.SingleToUInt32Bits(level < levels - 1 ? lods!.Levels[level].ScreenSize : 0));
        uint placed = 0;
        for (int level = 0; level <= LodSet.MaxLevels; level++)
        {
            int at = Math.Min(level, levels - 1);
            while (at > 0 && _world.LevelPlacement(index, at) == null)
                at--;
            placed |= (uint)at << (level * 4);
        }
        words.Add(placed);

        int runs = words.Count;
        for (int i = 0; i < passes * (LodSet.MaxLevels + 1); i++)
            words.Add(0);
        bool tested = _world.Deformed[index] == null && _world.BoundsOverride[index] == null;
        ReadOnlySpan<Membership> members = CollectionsMarshal.AsSpan(_members[index]);
        int entries = 0;
        foreach (MemberRange range in ranges)
        {
            words[runs + range.Pass * (LodSet.MaxLevels + 1) + range.Level] = (uint)entries << 16 | (uint)range.Count;
            for (int m = range.Start; m < range.Start + range.Count; m++)
            {
                Bucket bucket = members[m].Bucket;
                words.Add((uint)bucket.GpuId);
                words.Add(bucket.Chunk | (bucket.MultiChunk && tested ? 1u << 31 : 0));
                entries++;
            }
        }
        return [.. words];
    }

    // Orders an object's memberships by pass then level and finds the run of each
    private void Group(int index)
    {
        if (index >= _members.Length || _members[index] is not { Count: > 0 } members)
            return;
        members.Sort(static (a, b) => a.Pass != b.Pass ? a.Pass.CompareTo(b.Pass) : a.Level.CompareTo(b.Level));
        List<MemberRange> ranges = [];
        int start = 0;
        for (int m = 1; m <= members.Count; m++)
        {
            if (m < members.Count && members[m].Pass == members[start].Pass && members[m].Level == members[start].Level)
                continue;
            ranges.Add(new MemberRange(members[start].Pass, members[start].Level, start, m - start));
            start = m;
        }
        if (index >= _ranges.Length)
            Array.Resize(ref _ranges, Math.Max(index + 1, _ranges.Length * 2));
        _ranges[index] = [.. ranges];
    }

    private List<Membership> Members(int index)
    {
        if (index >= _members.Length)
            Array.Resize(ref _members, Math.Max(index + 1, _members.Length * 2));
        return _members[index] ??= [];
    }

    private void Order(int pass)
    {
        PassOrder order = _orders[pass];
        if (!order.Dirty)
            return;

        // Buckets whose keys hold stay in order, so only the new ones are sorted, then merged in as the emptied ones drop out
        order.Added.Sort(static (a, b) => Compare(a.Key, a.Chunk, b.Key, b.Chunk));
        if (order.KeysChanged)
        {
            foreach (ref OrderedBucket bucket in CollectionsMarshal.AsSpan(order.Sorted))
                bucket.Key = bucket.Bucket.Key;
            order.Sorted.Sort(static (a, b) => Compare(a.Key, a.Chunk, b.Key, b.Chunk));
        }
        order.Merged.Clear();
        int next = 0;
        foreach (ref readonly OrderedBucket bucket in CollectionsMarshal.AsSpan(order.Sorted))
        {
            if (bucket.Count == 0)
                continue;
            for (; next < order.Added.Count && Compare(order.Added[next].Key, order.Added[next].Chunk, bucket.Key, bucket.Chunk) < 0; next++)
                Place(order.Merged, new OrderedBucket(order.Added[next]));
            Place(order.Merged, bucket);
        }
        for (; next < order.Added.Count; next++)
            Place(order.Merged, new OrderedBucket(order.Added[next]));

        (order.Sorted, order.Merged) = (order.Merged, order.Sorted);
        order.Merged.Clear();
        order.Added.Clear();
        order.Dirty = order.KeysChanged = false;
    }

    /// <summary>Where a bucket stands in its pass's order, -1 until it is put in order.</summary>
    internal int PlaceOf(Bucket bucket) => _placeOf[bucket.GpuId];

    private static int Compare(ulong keyA, uint chunkA, ulong keyB, uint chunkB) => keyA != keyB ? keyA.CompareTo(keyB) : chunkA.CompareTo(chunkB);

    private void Place(List<OrderedBucket> ordered, in OrderedBucket bucket)
    {
        if (bucket.Count == 0)
            return;
        _placeOf[bucket.GpuId] = ordered.Count;
        ordered.Add(bucket);
    }

    // A queue keeps its rank while nothing draws in it, so one that comes and goes does not reorder every bucket
    private void UseQueue(int queue, int delta)
    {
        if (!_queueUse.TryGetValue(queue, out int count))
        {
            if (_queueUse.Count >= 64)
            {
                foreach ((int idle, int uses) in _queueUse)
                {
                    if (uses == 0)
                        _queueUse.Remove(idle);
                }
            }
            _ranksDirty = true;
        }
        _queueUse[queue] = count + delta;
    }

    private void RankQueues() => Rank(_queueUse.Keys, _queueRanks);

    // Keys hold 64 ranks. Queues past the 64th share the last rank, so they keep drawing after the others.
    private static void Rank(IEnumerable<int> queues, Dictionary<int, int> ranks)
    {
        List<int> sorted = [.. queues];
        sorted.Sort();
        ranks.Clear();
        for (int i = 0; i < sorted.Count; i++)
            ranks[sorted[i]] = Math.Min(i, 63);
    }

    // [queueRank 6][program 16][topology 2, winding 1, page 5][mesh 24][spare 10]
    private ulong Key(Bucket bucket)
    {
        ulong rank = (ulong)_queueRanks.GetValueOrDefault(bucket.Queue);
        return (rank << 58) | ((ulong)bucket.Program << 42) | (((ulong)bucket.Topology & 3) << 40) | ((bucket.Mirrored ? 1ul : 0) << 39)
            | (((ulong)bucket.Page & 31) << 34) | (((ulong)bucket.MeshId & 0xFFFFFF) << 10) | (bucket.ChunkInMesh & 1023);
    }

    // [queueRank 6][program 16][topology 2, winding 1, page 5][depth 12][mesh 22]
    private ulong PrepassKey(Bucket bucket, float distance)
    {
        ulong rank = (ulong)_queueRanks.GetValueOrDefault(bucket.Queue);
        ulong depth = (ulong)Math.Min(4095, (int)(MathF.Log2(1 + distance) * 256));
        return (rank << 58) | ((ulong)bucket.Program << 42) | (((ulong)bucket.Topology & 3) << 40) | ((bucket.Mirrored ? 1ul : 0) << 39)
            | (((ulong)bucket.Page & 31) << 34) | (depth << 22) | ((ulong)bucket.MeshId & 0x3FFFFF);
    }
}
