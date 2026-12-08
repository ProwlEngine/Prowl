using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;


namespace Prowl.Graphite;


internal enum PropertyEntryKind : byte
{
    Uniform,
    Buffer,
    Texture,
    Sampler,
}


internal sealed class PropertyEntry
{
    public PropertyEntryKind Kind;
    public UniformScalarType UniformType;


    public unsafe struct UniformPayload
    {
        // inline 64 bytes (a float4x4) to dodge a heap alloc per entry. you aren't binding a million of these.
        public fixed byte Bytes[64];

        public ref T As<T>() where T : unmanaged
            => ref Unsafe.As<byte, T>(ref Bytes[0]);
    }

    public UniformPayload Uniform;

    /// <summary>Bumped on every write; lets binders skip repacking or re-resolving unchanged entries.</summary>
    public uint Version;

    public DeviceBufferRange? Buffer;
    public Texture? Texture;
    public TextureView? TextureView;
    public Sampler? Sampler;


    public void WriteUniform<T>(T value, UniformScalarType type) where T : unmanaged
    {
        Kind = PropertyEntryKind.Uniform;
        UniformType = type;
        Uniform.As<T>() = value;
        unchecked { Version++; }
    }


    public void SetBuffer(DeviceBufferRange buffer)
    {
        Kind = PropertyEntryKind.Buffer;
        Buffer = buffer;
        Texture = null;
        TextureView = null;
        Sampler = null;
        unchecked { Version++; }
    }


    public void SetTexture(Texture? texture, TextureView? view, Sampler? sampler)
    {
        Kind = PropertyEntryKind.Texture;
        Texture = texture;
        TextureView = view;
        Sampler = sampler;
        Buffer = null;
        unchecked { Version++; }
    }


    public void SetSampler(Sampler sampler)
    {
        Kind = PropertyEntryKind.Sampler;
        Sampler = sampler;
        Texture = null;
        TextureView = null;
        Buffer = null;
        unchecked { Version++; }
    }


    public void CopyResourceFrom(PropertyEntry other)
    {
        Kind = other.Kind;
        Buffer = other.Buffer;
        Texture = other.Texture;
        TextureView = other.TextureView;
        Sampler = other.Sampler;
        unchecked { Version++; }
    }


    public void Reset()
    {
        Buffer = null;
        Texture = null;
        TextureView = null;
        Sampler = null;
        Uniform = default;
    }
}
