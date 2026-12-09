using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Graphite;

/// <summary>
/// Named shader resources/uniforms for a draw. Last applied wins.
/// <para>
/// Not thread-safe.
/// </para>
/// </summary>
public sealed partial class PropertySet
{
    private readonly Dictionary<PropertyID, PropertyEntry> _entries;
    private Stack<PropertyEntry>? _pool;

    private uint _version;
    private System.Collections.Generic.List<PackedBlock>? _packed;


    /// <summary>
    /// Empty, 0 capacity.
    /// </summary>
    public PropertySet() : this(0)
    {
    }


    /// <summary>Empty, with given entry capacity.</summary>
    /// <param name="initialEntryCapacity">Initial dict capacity.</param>
    public PropertySet(int initialEntryCapacity)
    {
        _entries = [with(initialEntryCapacity)];
    }


    internal uint Version => _version;


    /// <summary>Entry count.</summary>
    public int EntryCount => _entries.Count;


    internal Dictionary<PropertyID, PropertyEntry> Entries => _entries;


    internal PackedBlock? FindPacked(UniformBlockLayout layout)
    {
        if (_packed == null)
            return null;

        for (int i = 0; i < _packed.Count; i++)
        {
            if (ReferenceEquals(_packed[i].Layout, layout))
                return _packed[i];
        }
        return null;
    }


    internal PackedBlock AddPacked(UniformBlockLayout layout)
    {
        PackedBlock packed = new(layout);
        (_packed ??= []).Add(packed);
        return packed;
    }


    /// <summary>Sets float uniform.</summary>
    public void SetFloat(PropertyID name, float v) => WriteUniform(name, v, UniformScalarType.Float1);
    /// <summary>Sets float2 uniform.</summary>
    public void SetFloat2(PropertyID name, Float2 v) => WriteUniform(name, v, UniformScalarType.Float2);
    /// <summary>Sets float3 uniform.</summary>
    public void SetFloat3(PropertyID name, Float3 v) => WriteUniform(name, v, UniformScalarType.Float3);
    /// <summary>Sets float4 uniform.</summary>
    public void SetFloat4(PropertyID name, Float4 v) => WriteUniform(name, v, UniformScalarType.Float4);

    /// <summary>Sets int uniform.</summary>
    public void SetInt(PropertyID name, int v) => WriteUniform(name, v, UniformScalarType.Int1);
    /// <summary>Sets int2 uniform.</summary>
    public void SetInt2(PropertyID name, Int2 v) => WriteUniform(name, v, UniformScalarType.Int2);
    /// <summary>Sets int3 uniform.</summary>
    public void SetInt3(PropertyID name, Int3 v) => WriteUniform(name, v, UniformScalarType.Int3);
    /// <summary>Sets int4 uniform.</summary>
    public void SetInt4(PropertyID name, Int4 v) => WriteUniform(name, v, UniformScalarType.Int4);

    /// <summary>Sets uint uniform.</summary>
    public void SetUInt(PropertyID name, uint v) => WriteUniform(name, v, UniformScalarType.UInt1);

    /// <summary>Sets a bool uniform.</summary>
    public void SetBool(PropertyID name, bool v) => WriteUniform(name, v ? 1u : 0u, UniformScalarType.UInt1);

    /// <summary>Sets float4x4 matrix uniform.</summary>
    public void SetMatrix(PropertyID name, Float4x4 v) => WriteUniform(name, v, UniformScalarType.Float4x4);

    /// <summary>Sets a uniform of any type from its bytes, laid out as the type's components in order. At most 64 bytes.</summary>
    public unsafe void SetUniform(PropertyID name, UniformScalarType type, ReadOnlySpan<byte> value)
    {
        if (value.Length > sizeof(PropertyEntry.UniformPayload))
            throw new ArgumentException($"A uniform holds at most {sizeof(PropertyEntry.UniformPayload)} bytes.", nameof(value));

        PropertyEntry.UniformPayload payload = default;
        value.CopyTo(new Span<byte>(payload.Bytes, value.Length));
        GetOrCreate(name).WriteUniform(payload, type);
        unchecked { _version++; }
    }

    /// <inheritdoc cref="SetBuffer(PropertyID, DeviceBufferRange)"/>
    public void SetBuffer(PropertyID name, DeviceBuffer buffer)
    {
        ValidationHelpers.RequireNotNull(null, buffer, nameof(buffer), nameof(SetBuffer));
        SetBuffer(name, new DeviceBufferRange(buffer, 0, buffer.SizeInBytes));
    }

    /// <summary>
    /// Binds buffer to slot as is. On a uniform block it never receives loose uniforms.
    /// </summary>
    public void SetBuffer(PropertyID name, DeviceBufferRange range)
    {
        ValidationHelpers.RequireNotNull(null, range.Buffer, nameof(range), nameof(SetBuffer));
        GetOrCreate(name).SetBuffer(range);
        unchecked { _version++; }
    }


    /// <inheritdoc cref="SetUniformBuffer(PropertyID, DeviceBufferRange)"/>
    public void SetUniformBuffer(PropertyID name, DeviceBuffer buffer, uint offset = 0)
    {
        ValidationHelpers.RequireNotNull(null, buffer, nameof(buffer), nameof(SetUniformBuffer));
        SetUniformBuffer(name, new DeviceBufferRange(buffer, offset, buffer.SizeInBytes - offset));
    }

    /// <summary>
    /// Binds a caller-owned buffer range to a uniform block as is. Loose uniforms never write into it.
    /// </summary>
    public void SetUniformBuffer(PropertyID name, DeviceBufferRange range)
    {
        ValidationHelpers.RequireNotNull(null, range.Buffer, nameof(range), nameof(SetUniformBuffer));
        GetOrCreate(name).SetBuffer(range);
        unchecked { _version++; }
    }


    /// <inheritdoc cref="SetTexture(PropertyID, TextureView, Sampler)"/>
    public void SetTexture(PropertyID name, Texture texture, Sampler? sampler = null)
    {
        ValidationHelpers.RequireNotNull(null, texture, nameof(texture), nameof(SetTexture));
        GetOrCreate(name).SetTexture(texture, null, sampler);
        unchecked { _version++; }
    }

    /// <summary>
    /// Binds texture to slot with optional sampler. Null sampler = default linear.
    /// </summary>
    public void SetTexture(PropertyID name, TextureView view, Sampler? sampler = null)
    {
        ValidationHelpers.RequireNotNull(null, view, nameof(view), nameof(SetTexture));
        GetOrCreate(name).SetTexture(null, view, sampler);
        unchecked { _version++; }
    }

    /// <summary>
    /// Binds sampler to slot, independent of texture.
    /// </summary>
    public void SetSampler(PropertyID name, Sampler sampler)
    {
        ValidationHelpers.RequireNotNull(null, sampler, nameof(sampler), nameof(SetSampler));
        GetOrCreate(name).SetSampler(sampler);
        unchecked { _version++; }
    }


    /// <summary>
    /// Clears everything.
    /// </summary>
    public void Clear()
    {
        if (_entries.Count > 0)
        {
            _pool ??= new Stack<PropertyEntry>(_entries.Count);
            foreach (PropertyEntry entry in _entries.Values)
            {
                entry.Reset();
                _pool.Push(entry);
            }
            _entries.Clear();
        }
        unchecked { _version++; }
    }


    internal void MergeFrom(PropertySet other, List<PropertyID> changedKeys, HashSet<PropertyID> defaultKeys)
    {
        foreach (KeyValuePair<PropertyID, PropertyEntry> kv in other.Entries)
        {
            if (kv.Value.Kind == PropertyEntryKind.Uniform)
                continue;

            GetOrCreate(kv.Key).CopyResourceFrom(kv.Value);
            changedKeys.Add(kv.Key);
            defaultKeys.Remove(kv.Key);
        }

        unchecked { _version++; }
    }


    internal void MergeDefaults(PropertySet defaults, List<PropertyID> changedKeys, HashSet<PropertyID> defaultKeys)
    {
        foreach (KeyValuePair<PropertyID, PropertyEntry> kv in defaults.Entries)
        {
            if (kv.Value.Kind == PropertyEntryKind.Uniform)
                continue;

            if (_entries.ContainsKey(kv.Key) && !defaultKeys.Contains(kv.Key))
                continue;

            GetOrCreate(kv.Key).CopyResourceFrom(kv.Value);
            changedKeys.Add(kv.Key);
            defaultKeys.Add(kv.Key);
        }

        unchecked { _version++; }
    }


    private void WriteUniform<T>(PropertyID key, T value, UniformScalarType type) where T : unmanaged
    {
        GetOrCreate(key).WriteUniform(value, type);
        unchecked { _version++; }
    }


    private PropertyEntry GetOrCreate(PropertyID key)
    {
        if (!_entries.TryGetValue(key, out PropertyEntry? entry))
        {
            if (_pool == null || !_pool.TryPop(out entry))
                entry = new PropertyEntry();
            _entries[key] = entry;
        }
        return entry;
    }
}
