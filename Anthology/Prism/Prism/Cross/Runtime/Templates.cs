// This file is part of the Prowl Game Engine.
// Translated to C# from SPIRV-Cross (https://github.com/KhronosGroup/SPIRV-Cross), spirv_cross_containers.hpp and spirv_common.hpp.
// Copyright 2019-2021 Hans-Kristian Arntzen
// Copyright 2015-2021 Arm Limited
// Used under the MIT option of SPIRV-Cross's Apache-2.0 OR MIT license. See THIRD-PARTY-NOTICES.md in the project root.

using System.Reflection;

namespace Prowl.Prism.Cross;

public sealed class ObjectPoolGroup
{
    public ObjectPool?[] Pools = new ObjectPool?[(int)Types.TypeCount];
}

public sealed class ObjectPool;

static class VariantType<T> where T : IVariant
{
    public static readonly Types Value = (Types)typeof(T).GetField("Type", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
}

/// <summary>Holds one typed IR object per id.</summary>
public sealed class Variant
{
    IVariant? _holder;
    Types _type = Types.TypeNone;
    bool _allowTypeRewrite;

    public Variant(ObjectPoolGroup? group) { }

    public void Set(IVariant? val, Types newType)
    {
        _holder = null;
        if (!_allowTypeRewrite && _type != Types.TypeNone && _type != newType)
            throw new CompilerError("Overwriting a variant with new type.");
        _holder = val;
        _type = newType;
        _allowTypeRewrite = false;
    }

    public T Get<T>() where T : IVariant
    {
        if (_holder == null)
            throw new CompilerError("nullptr");
        if (VariantType<T>.Value != _type)
            throw new CompilerError("Bad cast");
        return (T)_holder;
    }

    public new Types GetType() => _type;

    public uint GetId() => _holder != null ? _holder.Self : 0;

    public bool Empty() => _holder == null;

    public void Reset()
    {
        _holder = null;
        _type = Types.TypeNone;
    }

    public void SetAllowTypeRewrite() => _allowTypeRewrite = true;

    public void CopyFrom(Variant other)
    {
        if (ReferenceEquals(this, other))
            return;
        _holder = other._holder != null ? (IVariant)other._holder.CloneObject() : null;
        _type = other._type;
        _allowTypeRewrite = other._allowTypeRewrite;
    }

    public void MoveFrom(Variant other)
    {
        if (ReferenceEquals(this, other))
            return;
        _holder = other._holder;
        _type = other._type;
        _allowTypeRewrite = other._allowTypeRewrite;
        other._holder = null;
        other._type = Types.TypeNone;
    }
}

internal static partial class CrossFunctions
{
    internal static T VariantGet<T>(Variant var) where T : IVariant => var.Get<T>();

    internal static T VariantSet<T>(Variant var, T value) where T : IVariant
    {
        var.Set(value, VariantType<T>.Value);
        return value;
    }
}

public partial class Bitset
{
    public void ForEachBit(Action<uint> op)
    {
        for (uint i = 0; i < 64; i++)
            if ((Lower & (1UL << (int)i)) != 0)
                op(i);
        if (Higher.Count == 0)
            return;
        var bits = new List<uint>(Higher);
        bits.Sort();
        foreach (var v in bits)
            op(v);
    }
}

public partial class ParsedIR
{
    public T Get<T>(uint id) where T : IVariant => CrossFunctions.VariantGet<T>(Ids[(int)id]);

    public void ForEachTypedId<T>(Action<uint, T> op) where T : IVariant
    {
        using var loopLock = CreateLoopHardLock();
        foreach (var id in IdsForType[(int)VariantType<T>.Value])
            if (Ids[(int)id].GetType() == VariantType<T>.Value)
                op(id, Get<T>(id));
    }

    public void ResetAllOfType<T>() where T : IVariant => ResetAllOfType(VariantType<T>.Value);
}

public partial class Parser
{
    internal T Set<T>(uint id, T value) where T : IVariant
    {
        Ir.AddTypedId(VariantType<T>.Value, id);
        var v = CrossFunctions.VariantSet(Ir.Ids[(int)id], value);
        v.Self = id;
        return v;
    }

    internal T Get<T>(uint id) where T : IVariant
    {
        if (id >= Ir.Ids.Count)
            throw new CompilerError("ID is out of range.");
        return CrossFunctions.VariantGet<T>(Ir.Ids[(int)id]);
    }

    internal T? MaybeGet<T>(uint id) where T : IVariant
    {
        if (id >= Ir.Ids.Count)
            return null;
        if (Ir.Ids[(int)id].GetType() == VariantType<T>.Value)
            return Get<T>(id);
        return null;
    }
}

public partial class Compiler
{
    internal void SetInitializers<T>(T value)
    {
    }

    internal T Set<T>(uint id, T value) where T : IVariant
    {
        Ir.AddTypedId(VariantType<T>.Value, id);
        var v = CrossFunctions.VariantSet(Ir.Ids[(int)id], value);
        v.Self = id;
        if (v is SPIRExpression e)
            SetInitializers(e);
        return v;
    }

    internal T Get<T>(uint id) where T : IVariant => CrossFunctions.VariantGet<T>(Ir.Ids[(int)id]);

    internal T? MaybeGet<T>(uint id) where T : IVariant
    {
        if (id >= Ir.Ids.Count)
            return null;
        if (Ir.Ids[(int)id].GetType() == VariantType<T>.Value)
            return Get<T>(id);
        return null;
    }

    public partial class OpcodeHandler
    {
        internal T Get<T>(uint id) where T : IVariant => Compiler.Get<T>(id);

        internal T Set<T>(uint id, T value) where T : IVariant => Compiler.Set(id, value);
    }
}

public partial class CFG
{
    public void WalkFrom(HashSet<uint> seenBlocks, uint block, Func<uint, bool> op)
    {
        if (seenBlocks.Contains(block))
            return;
        seenBlocks.Add(block);
        if (op(block))
            foreach (var b in GetSucceedingEdges(block))
                WalkFrom(seenBlocks, b, op);
    }
}

public partial class CompilerGLSL
{
    internal void StatementInner(params object?[] parts)
    {
        foreach (var p in parts)
        {
            Buffer.Append(p);
            StatementCount++;
        }
    }

    internal void Statement(params object?[] parts)
    {
        if (IsForcingRecompilation())
        {
            StatementCount++;
            return;
        }
        if (RedirectStatement != null)
        {
            RedirectStatement.Add(CrossFunctions.Join(parts));
            StatementCount++;
        }
        else
        {
            for (uint i = 0; i < Indent; i++)
                Buffer.Append("    ");
            StatementInner(parts);
            Buffer.Append('\n');
        }
    }

    internal void StatementNoIndent(params object?[] parts)
    {
        var oldIndent = Indent;
        Indent = 0;
        Statement(parts);
        Indent = oldIndent;
    }
}
