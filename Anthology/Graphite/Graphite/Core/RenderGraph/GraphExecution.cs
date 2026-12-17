using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Prowl.Graphite;

internal sealed partial class GraphExecution
{
    private readonly Dictionary<Texture, TextureState> _textureStates = [];
    private readonly Dictionary<Texture, TextureState> _allowedScratch = [];
    // Live views over _textureStates; valid only while no barriers commit (within one pass's recording).
    private readonly GraphTextureStates _sharedReadStates;
    private readonly GraphTextureStates _sharedPassStates;
    private GraphTextureStates? _stateSnapshot;
    private GraphTextureStates? _passStates;
    private uint _passStatesVersion;
    private readonly Dictionary<DeviceBuffer, BufferSync> _bufferSyncs = [];
    private readonly List<TextureBarrier> _barriers = [];
    private readonly HashSet<Texture> _enteredTransients = [];
    private readonly HashSet<Texture> _discardedTextures = [];
    private RenderTexture?[] _textures = [];
    private RenderTextureDescription[] _descriptions = [];

    // Transient textures whose last pass has run, by description, for later transients of the frame to take
    private readonly Dictionary<RenderTextureDescription, Stack<RenderTexture>> _reusable = [];
    private int[] _lastUse = [];
    private DeviceBuffer?[] _buffers = [];
    private BufferAccess _pendingBufferSrc;
    private BufferAccess _pendingBufferDst;
    private ExecutionTask? _task;

    private static long s_nextCommandBufferRentalId;
    private static readonly ConditionalWeakTable<Framebuffer, List<RenderTexture>> s_targetWrappers = new();

    public GraphExecution(FrameGraph graph)
    {
        Device = graph.Device;
        Graph = graph;
        _sharedReadStates = new GraphTextureStates(_textureStates, null, reusable: false);
        _sharedPassStates = new GraphTextureStates(_textureStates, _allowedScratch, reusable: true);
    }

    public GraphicsDevice Device { get; }

    public ExecutionTask Task => _task ?? throw new InvalidOperationException("GraphExecution is not active.");

    public FrameGraph Graph { get; }

    public PassBindings Bindings { get; } = new();

    public bool Validate { get; private set; }

    public void Begin(ExecutionTask task)
    {
        _task = task;
        Validate = Device.ValidationEnabled;
        int count = Graph.ResourceCount;
        if (_textures.Length < count)
        {
            _textures = new RenderTexture?[count];
            _buffers = new DeviceBuffer?[count];
            _descriptions = new RenderTextureDescription[count];
            _lastUse = new int[count];
        }
    }

    /// <summary>Clears per-execution state while keeping pooled collection capacities for the next frame.</summary>
    public void End()
    {
        _textureStates.Clear();
        _allowedScratch.Clear();
        _sharedPassStates.Reset();
        _stateSnapshot = null;
        _passStates = null;
        _passStatesVersion = 0;
        _bufferSyncs.Clear();
        _barriers.Clear();
        _enteredTransients.Clear();
        _discardedTextures.Clear();
        _openGroups.Clear();
        _chain.Clear();
        _captures = null;
        Bindings.Clear();
        int count = Math.Min(Graph.ResourceCount, _textures.Length);
        Array.Clear(_textures, 0, count);
        Array.Clear(_buffers, 0, count);
        foreach (Stack<RenderTexture> free in _reusable.Values)
            free.Clear();
        _pendingBufferSrc = BufferAccess.None;
        _pendingBufferDst = BufferAccess.None;
        _task = null;
    }

    public void Prepare()
    {
        Graph.Store.Sweep(Task.Id);
        for (int i = 0; i < Graph.ResourceCount; i++)
        {
            FrameResource resource = Graph.ResourceAt(i);
            if (resource.IsRetained)
            {
                if (resource.IsTexture)
                    _textures[i] = resource.TextureRings!.Resolve(Device, resource.Scope, Task.Id, 0, Allocation(resource));
                else
                    _buffers[i] = resource.BufferRings!.Resolve(Device, resource.Scope, Task.Id, 0, resource.Buffer.ToBufferDescription());
            }
            else if (resource.Imported)
            {
                if (resource.IsTarget)
                    _textures[i] = ResolveTarget(resource);
                else if (resource.IsTexture)
                    _textures[i] = resource.ImportedTexture;
                else
                    _buffers[i] = resource.ImportedBuffer;
            }

            if (Validate)
                Know(i);
        }

        if (Graph.Store.HasResizes)
        {
            CommandBuffer cb = BeginCommandBuffer("Graph Resizes", null);
            Graph.Store.RecordResizes(cb);
            EndCommandBuffer(cb);
        }
    }

    private void Know(int index)
    {
        if (_textures[index] is { } texture)
            Bindings.Know(texture);
        else if (_buffers[index] is { } buffer)
            Bindings.Known.Add(buffer.ResourceId);
    }

    private static RenderTexture ResolveTarget(FrameResource resource)
    {
        Framebuffer target = resource.TargetFramebuffer!;
        if (resource.TargetDepth is PixelFormat depthFormat)
            target.OwningSwapchain?.RequireDepth(depthFormat);
        if (resource.TargetDepth != null && target.DepthTarget == null)
            throw new InvalidOperationException($"Target '{resource.Name}' was imported with a depth format, but its framebuffer has no depth attachment.");
        List<RenderTexture> cache = s_targetWrappers.GetValue(target, static fb => new List<RenderTexture>(fb.OwningSwapchain != null ? 4 : 1));
        IReadOnlyList<FramebufferAttachment> colors = target.ColorTargets;
        Texture? depth = target.DepthTarget?.Target;
        lock (cache)
        {
            for (int i = cache.Count - 1; i >= 0; i--)
            {
                RenderTexture candidate = cache[i];
                if (candidate.IsDisposed
                    || !ReferenceEquals(candidate.DepthTexture, depth)
                    || candidate.Desc.Width != target.Width
                    || candidate.Desc.Height != target.Height
                    || candidate.Desc.ArrayLayers != target.ViewCount
                    || candidate.ColorTextures.Length != colors.Count
                    || depth is { IsDisposed: true })
                {
                    cache.RemoveAt(i);
                    continue;
                }

                bool match = true;
                for (int c = 0; c < colors.Count; c++)
                {
                    Texture expected = colors[c].Target;
                    Texture cached = candidate.ColorTextures[c];
                    if (cached.IsDisposed)
                    {
                        cache.RemoveAt(i);
                        match = false;
                        break;
                    }
                    if (!ReferenceEquals(cached, expected))
                        match = false;
                }
                if (match)
                    return candidate;
            }

            int limit = target.OwningSwapchain != null ? 4 : 1;
            while (cache.Count >= limit)
                cache.RemoveAt(0);
            RenderTexture created = new(target);
            cache.Add(created);
            return created;
        }
    }

    private static RenderTextureDescription Allocation(FrameResource resource)
    {
        GraphTextureDesc desc = resource.Texture;
        PixelFormat[] colors = desc.ColorFormats ?? Array.Empty<PixelFormat>();
        if (desc.EnableDepth && desc.DepthFormat is PixelFormat depthFormat)
            return new RenderTextureDescription((uint)desc.Width, (uint)desc.Height, colors, depthFormat, desc.SampleCount, resource.Storage) { ArrayLayers = desc.ArrayLayers, MipLevels = desc.MipLevels, Cube = desc.Cube };

        return new RenderTextureDescription((uint)desc.Width, (uint)desc.Height, colors, desc.EnableDepth, desc.SampleCount, resource.Storage) { ArrayLayers = desc.ArrayLayers, MipLevels = desc.MipLevels, Cube = desc.Cube };
    }

    public RenderTexture TextureAt(int index)
    {
        if (_textures[index] is { } existing)
            return existing;

        FrameResource resource = Graph.ResourceAt(index);
        if (!resource.IsTexture)
            throw new InvalidOperationException($"Resource '{resource.Name}' is not a texture.");

        RenderTextureDescription description = Allocation(resource);
        _descriptions[index] = description;
        RenderTexture rented = _reusable.TryGetValue(description, out Stack<RenderTexture>? free) && free.Count > 0
            ? free.Pop()
            : Device.RentGraphTransientRenderTexture(Task, description);
        _textures[index] = rented;
        if (Validate)
            Bindings.Know(rented);
        return rented;
    }

    public DeviceBuffer BufferAt(int index)
    {
        if (_buffers[index] is { } existing)
            return existing;

        FrameResource resource = Graph.ResourceAt(index);
        if (resource.IsTexture)
            throw new InvalidOperationException($"Resource '{resource.Name}' is not a buffer.");

        DeviceBuffer rented = Device.RentTransientBuffer(Task, resource.Buffer.ToBufferDescription());
        _buffers[index] = rented;
        if (Validate)
            Bindings.Known.Add(rented.ResourceId);
        return rented;
    }

    /// <summary>Notes the last running pass that uses each resource, so its transient texture can be reused after it.</summary>
    public void PlanReuse()
    {
        Array.Fill(_lastUse, -1, 0, Graph.ResourceCount);
        for (int i = 0; i < Graph.PassCount; i++)
        {
            FramePass pass = Graph.PassAt(i);
            if (pass.Culled)
                continue;
            foreach (ResourceAccess access in pass.Accesses)
                _lastUse[access.Resource] = i;
        }
    }

    /// <summary>Hands the transient textures a pass used last to the passes after it.</summary>
    public void ReleaseAfter(FramePass pass, int index)
    {
        foreach (ResourceAccess access in pass.Accesses)
        {
            if (!access.IsTexture || _lastUse[access.Resource] != index || _textures[access.Resource] is not { } texture)
                continue;
            _lastUse[access.Resource] = -1;
            if (!Graph.ResourceAt(access.Resource).IsTransient)
                continue;
            RenderTextureDescription description = _descriptions[access.Resource];
            if (!_reusable.TryGetValue(description, out Stack<RenderTexture>? free))
                _reusable[description] = free = new Stack<RenderTexture>();
            free.Push(texture);
        }
    }

    public RenderTexture? HistoryTexture(int index, int framesAgo)
    {
        FrameResource resource = Graph.ResourceAt(index);
        CheckHistory(resource, framesAgo);
        RenderTextureDescription desc = Allocation(resource);
        if (!resource.TextureRings!.IsValid(resource.Scope, desc))
            return null;

        RenderTexture texture = resource.TextureRings.Resolve(Device, resource.Scope, Task.Id, framesAgo, desc);
        if (Validate)
            Bindings.Know(texture);
        return texture;
    }

    public DeviceBuffer? HistoryBuffer(int index, int framesAgo)
    {
        FrameResource resource = Graph.ResourceAt(index);
        CheckHistory(resource, framesAgo);
        BufferDescription desc = resource.Buffer.ToBufferDescription();
        if (!resource.BufferRings!.IsValid(resource.Scope, desc))
            return null;

        DeviceBuffer buffer = resource.BufferRings.Resolve(Device, resource.Scope, Task.Id, framesAgo, desc);
        if (Validate)
            Bindings.Known.Add(buffer.ResourceId);
        return buffer;
    }

    private static void CheckHistory(FrameResource resource, int framesAgo)
    {
        if (resource.Imported || resource.Lifetime.HistoryFrames == 0)
            throw new InvalidOperationException($"Resource '{resource.Name}' was not created with history.");
        if (framesAgo < 1 || framesAgo > resource.Lifetime.HistoryFrames)
            throw new ArgumentOutOfRangeException(nameof(framesAgo), $"framesAgo must be in [1, {resource.Lifetime.HistoryFrames}] for resource '{resource.Name}'.");
    }

    public bool IsHistoryValid(int index)
    {
        FrameResource resource = Graph.ResourceAt(index);
        if (!resource.IsRetained)
            return false;

        return resource.IsTexture
            ? resource.TextureRings!.IsValid(resource.Scope, Allocation(resource))
            : resource.BufferRings!.IsValid(resource.Scope, resource.Buffer.ToBufferDescription());
    }

    public int HistorySlot(int index)
    {
        FrameResource resource = Graph.ResourceAt(index);
        if (resource.Lifetime.HistoryFrames == 0 || resource.Imported)
            return -1;

        return resource.IsTexture
            ? resource.TextureRings!.CurrentSlot(resource.Scope)
            : resource.BufferRings!.CurrentSlot(resource.Scope);
    }

    public GraphTextureStates? CurrentTextureStates
    {
        get
        {
            if (_textureStates.Count == 0)
                return null;
            if (_captures != null)
                return _stateSnapshot ??= new GraphTextureStates(_textureStates);
            return _sharedReadStates;
        }
    }

    public void TransitionForAccesses(ReadOnlySpan<ResourceAccess> accesses)
    {
        _barriers.Clear();
        BufferAccess bufferSrc = BufferAccess.None;
        BufferAccess bufferDst = BufferAccess.None;

        for (int i = 0; i < accesses.Length; i++)
        {
            ResourceAccess access = accesses[i];
            if (access.IsTexture)
            {
                if (!access.IsOutput && IsTextureOutput(accesses, access.Resource))
                    continue;

                RenderTexture texture = TextureAt(access.Resource);
                bool transient = Graph.ResourceAt(access.Resource).IsTransient;
                foreach (Texture color in texture.ColorTextures)
                    AddTextureTransition(color, access.Entry, transient && _enteredTransients.Add(color));
                if (texture.DepthTexture != null && access.DepthState(access.Entry) is TextureState depthTarget)
                    AddTextureTransition(texture.DepthTexture, depthTarget, transient && _enteredTransients.Add(texture.DepthTexture));
            }
            else
            {
                DeviceBuffer buffer = BufferAt(access.Resource);
                AddBufferAccess(buffer, access.BufferUsage, ref bufferSrc, ref bufferDst);
            }
        }

        _pendingBufferSrc = bufferSrc;
        _pendingBufferDst = bufferDst;
    }

    private static bool IsTextureOutput(ReadOnlySpan<ResourceAccess> accesses, int resource)
    {
        foreach (ResourceAccess access in accesses)
        {
            if (access.IsTexture && access.IsOutput && access.Resource == resource)
                return true;
        }
        return false;
    }

    public void RestoreRestingStates(string scopeName)
    {
        _barriers.Clear();
        foreach ((Texture texture, TextureState state) in _textureStates)
        {
            if (!_discardedTextures.Contains(texture))
                _barriers.Add(new TextureBarrier(texture, state, null));
        }

        _textureStates.Clear();
        _discardedTextures.Clear();
        _enteredTransients.Clear();
        _stateSnapshot = null;
        _pendingBufferSrc = BufferAccess.None;
        _pendingBufferDst = BufferAccess.None;
        if (_barriers.Count == 0)
            return;

        CommandBuffer cb = BeginCommandBuffer($"{scopeName} Barriers", null);
        cb.RecordBarriers(CollectionsMarshal.AsSpan(_barriers), BufferAccess.None, BufferAccess.None);
        _barriers.Clear();
        EndCommandBuffer(cb);
    }

    private void AddTextureTransition(Texture texture, TextureState target, bool fromUndefined)
    {
        TextureState? current = null;
        if (fromUndefined)
            _discardedTextures.Add(texture);
        else if (_textureStates.TryGetValue(texture, out TextureState state))
            current = state;

        bool writes = target is TextureState.Storage or TextureState.Attachment or TextureState.TransferDst;
        if (current == target && !writes)
            return;

        _barriers.Add(new TextureBarrier(texture, current, target, fromUndefined));
    }

    private void CommitBarrierStates()
    {
        foreach (TextureBarrier barrier in _barriers)
        {
            if (barrier.After is TextureState after)
                _textureStates[barrier.Texture] = after;
            else
                _textureStates.Remove(barrier.Texture);
        }
        if (_barriers.Count > 0)
            _stateSnapshot = null;
        _barriers.Clear();
    }

    private void AddBufferAccess(DeviceBuffer buffer, BufferAccess access, ref BufferAccess src, ref BufferAccess dst)
    {
        ref BufferSync sync = ref CollectionsMarshal.GetValueRefOrAddDefault(_bufferSyncs, buffer, out bool known);
        if (!known)
            sync = new BufferSync { LastWrite = BufferAccess.AllWrites, ReadsSinceWrite = BufferAccess.AllReads };

        BufferAccess writes = access & BufferAccess.AllWrites;
        BufferAccess reads = access & BufferAccess.AllReads;
        if (writes != BufferAccess.None)
        {
            src |= sync.LastWrite | sync.ReadsSinceWrite;
            dst |= access;
            sync.LastWrite = writes;
            sync.ReadsSinceWrite = reads;
            sync.Visible = access;
            return;
        }

        if (sync.LastWrite != BufferAccess.None && (reads & ~sync.Visible) != BufferAccess.None)
        {
            src |= sync.LastWrite;
            dst |= reads;
            sync.Visible |= reads;
        }
        sync.ReadsSinceWrite |= reads;
    }

    private struct BufferSync
    {
        public BufferAccess LastWrite;
        public BufferAccess ReadsSinceWrite;
        public BufferAccess Visible;
    }

    public CommandBuffer BeginCommandBuffer(string name, PassInfo? pass, GpuTimer? timer = null)
    {
        CommandBuffer cb = BeginCommandBufferWithoutStates(name, pass, timer);
        cb.GraphStates = CurrentTextureStates;
        return cb;
    }

    private CommandBuffer BeginCommandBufferWithoutStates(string name, PassInfo? pass, GpuTimer? timer)
    {
        CommandBuffer cb = Device.RentGraphCommandBuffer(Task);

        cb.Execution = Task;
        cb.Pass = pass;
        cb.Timer = timer;
        cb.Bindings = null;
        cb.PassSink = null;
        cb.SinkTicks = 0;
        cb.ResetStats();
        cb.RentalId = (ulong)System.Threading.Interlocked.Increment(ref s_nextCommandBufferRentalId);
        cb.Name = name;

        cb.Begin();
        cb.GraphStates = null;
        return cb;
    }

    public CommandBuffer BeginPassCommandBuffer(string passName, PassInfo? pass, ReadOnlySpan<ResourceAccess> accesses, GpuTimer? timer = null)
    {
        CommandBuffer cb = BeginCommandBufferWithoutStates(passName, pass, timer);
        if (Task.Profilers.CommandStream is { } profiler && cb.Pass is { } info && profiler.BeginPassCommands(in info) is { } sink)
            cb.PassSink = new TimedPassCommandSink(sink, cb);

        if (_barriers.Count > 0 || _pendingBufferSrc != BufferAccess.None)
        {
            uint emitted = cb.RecordBarriers(CollectionsMarshal.AsSpan(_barriers), _pendingBufferSrc, _pendingBufferDst);
            cb.AddBarrierStats(emitted);
            _pendingBufferSrc = BufferAccess.None;
            _pendingBufferDst = BufferAccess.None;
            CommitBarrierStates();
        }

        cb.GraphStates = PassTextureStates(accesses);
        _passStates = cb.GraphStates;
        _passStatesVersion = cb.GraphStates?.Version ?? 0;
        return cb;
    }

    private GraphTextureStates? PassTextureStates(ReadOnlySpan<ResourceAccess> accesses)
    {
        bool captureActive = _captures != null;
        Dictionary<Texture, TextureState>? allowed = null;
        if (HasSeveralStates(accesses))
        {
            if (!captureActive)
            {
                _allowedScratch.Clear();
                allowed = _allowedScratch;
            }
            foreach (ResourceAccess access in accesses)
            {
                if (!access.IsTexture)
                    continue;

                RenderTexture texture = TextureAt(access.Resource);
                foreach (Texture color in texture.ColorTextures)
                    Allow(ref allowed, color, access.TextureUsage);
                if (texture.DepthTexture != null && access.DepthAllowed != 0)
                    Allow(ref allowed, texture.DepthTexture, access.DepthAllowed);
            }
        }

        if (allowed == null)
            return CurrentTextureStates;

        foreach ((Texture texture, TextureState states) in allowed)
        {
            if ((states & (states - 1)) == 0)
                allowed.Remove(texture);
        }

        if (allowed.Count == 0)
            return CurrentTextureStates;

        if (!captureActive)
        {
            _sharedPassStates.Reset();
            return _sharedPassStates;
        }

        return new GraphTextureStates(_textureStates, allowed);
    }

    private static bool HasSeveralStates(ReadOnlySpan<ResourceAccess> accesses)
    {
        for (int i = 0; i < accesses.Length; i++)
        {
            ResourceAccess access = accesses[i];
            if (!access.IsTexture)
                continue;
            if (access.TextureUsage != access.Entry || (access.DepthAllowed & (access.DepthAllowed - 1)) != 0)
                return true;
            for (int j = 0; j < i; j++)
            {
                if (accesses[j].IsTexture && accesses[j].Resource == access.Resource && accesses[j].TextureUsage != access.TextureUsage)
                    return true;
            }
        }
        return false;
    }

    private static void Allow(ref Dictionary<Texture, TextureState>? allowed, Texture texture, TextureState states)
    {
        allowed ??= [];
        allowed[texture] = allowed.TryGetValue(texture, out TextureState existing) ? existing | states : states;
    }

    public void AdoptPassStates(CommandBuffer cmd)
    {
        GraphTextureStates? final = cmd.GraphStates;
        GraphTextureStates? begun = _passStates;
        _passStates = null;
        if (final == null || (ReferenceEquals(final, begun) && final.Version == _passStatesVersion))
            return;

        final.CopyTo(_textureStates);
        _stateSnapshot = null;
    }

    public void EndCommandBuffer(CommandBuffer cmd)
    {
        if (cmd.PassSink is { } sink)
        {
            cmd.PassSink = null;
            sink.End();
        }

        cmd.Bindings = null;
        Task.SubmitRecorded(cmd);
    }

    public void EndCommandBufferAhead(CommandBuffer cmd, CommandBuffer before)
    {
        cmd.Bindings = null;
        Task.SubmitRecordedAhead(cmd, before);
    }
}
