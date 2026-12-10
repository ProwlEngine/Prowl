using System;
using System.Collections.Generic;

namespace Prowl.Graphite;

public sealed partial class FrameGraph
{
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;
    private readonly PassContext _context = new();

    /// <summary>Runs every pass in the order added, ends the frame and presents swapchain targets written this frame.</summary>
    public ExecutionTask Execute(params IProfiler[] profilers)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Building != null || _groupStack.Count != 0)
            throw new InvalidOperationException("Execute was called with a pass or a group still open.");

        try
        {
            CullPasses();
            GraphLayout layout = BuildLayout();
            return Device.ExecuteFrame(layout, _context, _execution, profilers);
        }
        finally
        {
            ResetFrame();
        }
    }

    private GraphLayout BuildLayout()
    {
        ulong hash = FnvOffset;
        foreach (GroupInfo group in _groups)
        {
            hash = Mix(hash, group.Name);
            hash = Mix(hash, group.ParentIndex);
        }

        for (int i = 0; i < _passCount; i++)
        {
            FramePass pass = _passes[i];
            hash = Mix(hash, pass.Name);
            hash = Mix(hash, pass.Group);
            hash = Mix(hash, pass.Culled ? 1 : 0);
            foreach (ResourceAccess access in pass.Accesses)
            {
                hash = Mix(hash, access.Id._value);
                hash = Mix(hash, access.IsTexture ? 1 : 0);
                hash = Mix(hash, access.IsOutput ? 1 : 0);
                hash = Mix(hash, (int)access.TextureUsage);
                hash = Mix(hash, access.DepthUsage is TextureState depth ? (int)depth + 1 : 0);
                hash = Mix(hash, (int)access.BufferUsage);
            }
        }

        _executions++;
        ForgetUnusedLayouts();
        if (_layouts.TryGetValue(hash, out (GraphLayout Layout, long _) known))
        {
            _layouts[hash] = (known.Layout, _executions);
            return _layout = known.Layout;
        }

        GroupInfo[] groups = _groups.ToArray();
        PassLayout[] passes = new PassLayout[_passCount];
        for (int i = 0; i < _passCount; i++)
        {
            FramePass pass = _passes[i];
            PassResourceAccess[] accesses = new PassResourceAccess[pass.Accesses.Count];
            for (int a = 0; a < accesses.Length; a++)
            {
                ResourceAccess access = pass.Accesses[a];
                accesses[a] = new PassResourceAccess(
                    access.Id,
                    access.IsTexture ? GraphResourceKind.Texture : GraphResourceKind.Buffer,
                    access.IsOutput,
                    access.TextureUsage,
                    access.DepthUsage,
                    access.BufferUsage);
            }
            passes[i] = new PassLayout(pass.Name, pass.Group, accesses, pass.Culled);
        }

        ResourceLayout[] resources = new ResourceLayout[_resourceCount];
        for (int i = 0; i < _resourceCount; i++)
        {
            FrameResource resource = _resources[i];
            resources[i] = new ResourceLayout(resource.Id, resource.Kind, resource.Lifetime, resource.Imported, resource.Scope);
        }

        _layout = new GraphLayout(hash, groups, passes, resources);
        _layouts[hash] = (_layout, _executions);
        return _layout;
    }

    // Layouts no frame used for a while, such as those of views since closed
    private void ForgetUnusedLayouts()
    {
        const int Unused = 600;
        _staleLayouts.Clear();
        foreach ((ulong hash, (GraphLayout _, long used)) in _layouts)
        {
            if (_executions - used > Unused)
                _staleLayouts.Add(hash);
        }
        foreach (ulong hash in _staleLayouts)
            _layouts.Remove(hash);
    }

    // Walks back from the last pass: one runs when it has side effects or writes what a pass after it that runs uses
    private void CullPasses()
    {
        if (_used.Length < _resourceCount)
            _used = new bool[Math.Max(_resourceCount, _used.Length * 2)];
        else
            Array.Clear(_used, 0, _resourceCount);

        for (int i = _passCount - 1; i >= 0; i--)
        {
            FramePass pass = _passes[i];
            pass.Culled = !pass.SideEffects && !WritesUsed(pass);
            if (pass.Culled)
                continue;
            foreach (ResourceAccess access in pass.Accesses)
                _used[access.Resource] = true;
        }
    }

    // A pass's writes matter when one is kept past the frame or used later, or when it declares none to judge by
    private bool WritesUsed(FramePass pass)
    {
        bool writes = false;
        foreach (ResourceAccess access in pass.Accesses)
        {
            if (!access.IsOutput)
                continue;
            writes = true;
            FrameResource resource = _resources[access.Resource];
            if (_used[access.Resource] || (resource.Imported ? resource.KeepsWrites : resource.IsRetained))
                return true;
        }
        return !writes;
    }

    private static ulong Mix(ulong hash, int value)
    {
        hash = (hash ^ (uint)value) * FnvPrime;
        return (hash ^ (hash >> 29)) * FnvPrime;
    }

    private static ulong Mix(ulong hash, string text)
    {
        foreach (char c in text)
            hash = (hash ^ c) * FnvPrime;
        return Mix(hash, text.Length);
    }
}
