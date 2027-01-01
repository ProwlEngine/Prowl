// This file is part of the Prowl Game Engine.
// Translated to C# from SPIRV-Cross (https://github.com/KhronosGroup/SPIRV-Cross), spirv_cross_parsed_ir.cpp.
// Copyright 2018-2021 Arm Limited
// Used under the MIT option of SPIRV-Cross's Apache-2.0 OR MIT license. See THIRD-PARTY-NOTICES.md in the project root.

namespace Prowl.Prism.Cross;

public partial class ParsedIR
{
    /// <summary>Counts an active iteration over a typed id list until disposed.</summary>
    public sealed class LoopLock : IDisposable
    {
        ParsedIR? _ir;
        readonly bool _hard;

        public LoopLock(ParsedIR ir, bool hard)
        {
            _ir = ir;
            _hard = hard;
            if (hard)
                ir.LoopIterationDepthHard++;
            else
                ir.LoopIterationDepthSoft++;
        }

        public void Dispose()
        {
            if (_ir == null)
                return;
            if (_hard)
                _ir.LoopIterationDepthHard--;
            else
                _ir.LoopIterationDepthSoft--;
            _ir = null;
        }
    }

    public LoopLock CreateLoopHardLock() => new(this, true);

    public LoopLock CreateLoopSoftLock() => new(this, false);

    public static void SanitizeUnderscores(ref string str)
    {
        var sb = new System.Text.StringBuilder(str.Length);
        bool sawUnderscore = false;
        foreach (char c in str)
        {
            bool isUnderscore = c == '_';
            if (sawUnderscore && isUnderscore)
                continue;
            sb.Append(c);
            sawUnderscore = isUnderscore;
        }
        str = sb.ToString();
    }
}

public partial class SPIRConstant
{
    public partial class ConstantVector
    {
        public ConstantVector() { }
    }

    public float ScalarBf16(uint col = 0, uint row = 0) => BitConverter.UInt32BitsToSingle((uint)ScalarU16(col, row) << 16);
}

public partial class Compiler
{
    internal bool TypesAreLogicallyEquivalent(SPIRType a, SPIRType b)
    {
        if (!TypeHeadersMatch(a, b))
            return false;
        for (int i = 0; i < a.MemberTypes.Count; i++)
            if (!TypesAreLogicallyEquivalent(Get<SPIRType>(a.MemberTypes[i]), Get<SPIRType>(b.MemberTypes[i])))
                return false;
        return true;
    }

    internal static bool TypeHeadersMatch(SPIRType a, SPIRType b)
    {
        if (a.Basetype != b.Basetype || a.Width != b.Width || a.Vecsize != b.Vecsize || a.Columns != b.Columns)
            return false;
        if (a.Array.Count != b.Array.Count)
            return false;
        for (int i = 0; i < a.Array.Count; i++)
            if (a.Array[i] != b.Array[i])
                return false;
        if (a.Basetype == SPIRType.BaseType.Image || a.Basetype == SPIRType.BaseType.SampledImage)
        {
            var x = a.Image;
            var y = b.Image;
            if (x.Type != y.Type || x.Dim != y.Dim || x.Depth != y.Depth || x.Arrayed != y.Arrayed || x.Ms != y.Ms ||
                x.Sampled != y.Sampled || x.Format != y.Format || x.Access != y.Access)
                return false;
        }
        return a.MemberTypes.Count == b.MemberTypes.Count;
    }
}

public partial class Parser
{
    internal bool TypesAreLogicallyEquivalent(SPIRType a, SPIRType b) => TypesAreLogicallyEquivalent(a, b, new HashSet<ulong>());

    internal bool TypesAreLogicallyEquivalent(SPIRType a, SPIRType b, HashSet<ulong> visited)
    {
        if (!Compiler.TypeHeadersMatch(a, b))
            return false;
        if (!visited.Add(((ulong)a.Self << 32) | b.Self))
            return true;
        for (int i = 0; i < a.MemberTypes.Count; i++)
            if (!TypesAreLogicallyEquivalent(Get<SPIRType>(a.MemberTypes[i]), Get<SPIRType>(b.MemberTypes[i]), visited))
                return false;
        return true;
    }
}

public partial class CompilerGLSL
{
    internal string ToPrettyExpressionIfIntConstant(uint id, Ptr<GlslConstantNameMapping> mappingStart, Ptr<GlslConstantNameMapping> mappingEnd, bool registerExpressionRead = true)
    {
        var c = MaybeGet<SPIRConstant>(id);
        if (c != null && !c.Specialization)
        {
            uint value = c.Scalar();
            for (var p = mappingStart; p != mappingEnd; p++)
                if (p.Value.Value == value)
                    return p.Value.Alias;
        }
        return CrossFunctions.Join("int(", ToExpression(id, registerExpressionRead), ")");
    }

    internal static void StripEnclosedExpression(ref string expr)
    {
        if (expr.Length < 2 || expr[0] != '(' || expr[^1] != ')')
            return;
        uint parenCount = 0;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '(')
                parenCount++;
            else if (c == ')')
            {
                parenCount--;
                if (parenCount == 0 && i != expr.Length - 1)
                    return;
            }
        }
        expr = expr.Substring(1, expr.Length - 2);
    }

    internal Instruction? GetNextInstructionInBlock(Instruction instr)
    {
        var ops = CurrentEmittingBlock.Ops;
        int offset = ops.IndexOf(instr);
        if (offset >= 0 && offset + 1 < ops.Count)
            return ops[offset + 1];
        return null;
    }
}

public partial class CompilerGLSL
{
    internal void Init()
    {
        if (Ir.Sources.Count != 0 && Ir.Sources[0].Known)
        {
            Options.Es = Ir.Sources[0].Es;
            Options.Version = Ir.Sources[0].Version;
        }
        CurrentLocaleRadixCharacter = '.';
    }
}

internal static partial class CrossFunctions
{
    internal static void ForEachCooperativeMatrixOperand(SPIRType type, Action<uint, uint, string> func)
    {
        func(type.Ext.Cooperative.ScopeId, (uint)Scope.Subgroup, "MSL cooperative matrices only support Subgroup scope.");
        func(type.Ext.Cooperative.RowsId, 8, "MSL cooperative matrices only support 8x8 dimensions.");
        func(type.Ext.Cooperative.ColumnsId, 8, "MSL cooperative matrices only support 8x8 dimensions.");
    }
}
