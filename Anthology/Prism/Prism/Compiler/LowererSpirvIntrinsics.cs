using Prowl.Prism.Glsl;
using Prowl.Prism.SpirV;

namespace Prowl.Prism.Compiler;

// GL_EXT_spirv_intrinsics: functions that are a raw instruction, types that are a raw type instruction,
// raw decorations, storage classes and execution modes, and the module requirements they carry.
public sealed partial class Lowerer
{
    bool _spirvIntrinsics;
    IReadOnlyDictionary<string, SpirvTypeSpec> _spirvTypeSpecs = new Dictionary<string, SpirvTypeSpec>();
    readonly Dictionary<string, IReadOnlyList<SpirvDecoration>> _spirvDecorated = [];
    readonly Dictionary<string, IReadOnlyList<SpirvDecoration>[]> _structMemberSpirv = [];

    void BeginSpirvIntrinsics(TranslationUnit unit, HashSet<string> extensions)
    {
        _spirvIntrinsics = extensions.Contains("GL_EXT_spirv_intrinsics");
        _spirvTypeSpecs = unit.SpirvTypes;
        _spirvDecorated.Clear();
        _structMemberSpirv.Clear();
        foreach (string e in unit.SpirvExtensions) _m.AddExtension(e);
        foreach (int c in unit.SpirvCapabilities) _m.AddCapability((Capability)c);
    }

    // A spirv_type parameter must fold to a front-end constant; a specialization constant is only known later.
    void ValidateSpirvTypes()
    {
        foreach (SpirvTypeSpec spec in _spirvTypeSpecs.Values)
            foreach (Expr e in spec.Params.OfType<Expr>())
                if (e is not Literal && (UsesSpecConstant(e) || EvalConst(e) is not CScalar))
                    throw new GlslParseException("'spirv_type' : expected a non-specialization constant", e.Line);
    }

    uint SpirvSpvType(SpirvType t)
    {
        SpirvTypeSpec spec = _spirvTypeSpecs[t.Name];
        var operands = new List<uint>();
        foreach (object p in spec.Params)
        {
            if (p is TypeRef tr) operands.Add(SpvType(ResolveTypeRef(tr)));
            else if (p is Literal lit) operands.AddRange(SpirvLiteralWords(lit));
            else operands.Add(Materialize(EvalConst((Expr)p)!).Id);
        }
        return _m.TypeGeneric((Op)spec.Op, [.. operands]);
    }

    // A literal operand as its SPIR-V words: a 32-bit value, or a nul-terminated string packed four bytes per word.
    IEnumerable<uint> SpirvLiteralWords(Literal lit)
    {
        if (lit.Kind == TokenKind.StringConst)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(lit.Text + "\0");
            for (int i = 0; i < bytes.Length; i += 4)
            {
                uint word = 0;
                for (int b = 0; b < 4 && i + b < bytes.Length; b++) word |= (uint)bytes[i + b] << (8 * b);
                yield return word;
            }
            yield break;
        }
        yield return SpirvLiteralWord(EvalConst(lit) as CScalar ?? throw new GlslParseException($"'{lit.Text}' : expected a literal"));
    }

    static uint SpirvLiteralWord(CScalar c) => c.Kind switch
    {
        Scalar.Float or Scalar.Double or Scalar.Half => BitConverter.SingleToUInt32Bits((float)c.F),
        Scalar.Bool => c.I != 0 ? 1u : 0u,
        _ => unchecked((uint)c.I),
    };

    // Modes apply in mode order, each declaration of a mode in source order; the <id> forms follow the literal ones.
    void EmitSpirvExecutionModes(TranslationUnit unit, uint mainId)
    {
        var modes = unit.Declarations.OfType<SpirvExecutionModeDecl>().ToList();
        foreach (SpirvExecutionModeDecl d in modes.Where(d => !d.IsId).OrderBy(d => d.Mode))
            AtDecl(d, () => _m.AddExecutionMode(mainId, (ExecutionMode)d.Mode, [.. d.Operands.SelectMany(o => SpirvLiteralWords((Literal)o))]));
        foreach (SpirvExecutionModeDecl d in modes.Where(d => d.IsId).OrderBy(d => d.Mode))
            AtDecl(d, () => _m.AddExecutionModeId(mainId, (ExecutionMode)d.Mode, [.. d.Operands.Select(SpirvConstantId)]));
    }

    uint SpirvConstantId(Expr e)
    {
        if (UsesSpecConstant(e)) return SpecConstantExpr(e).Id;
        return Materialize(EvalConst(e) ?? throw new GlslParseException("'spirv_execution_mode_id' : expected a constant expression", e.Line)).Id;
    }

    void RecordSpirvDecorations(string name, Qualifiers q)
    {
        if (q.SpirvDecorations.Count > 0) _spirvDecorated[name] = q.SpirvDecorations;
    }

    void ApplyRecordedSpirvDecorations(string name, uint id)
    {
        if (_spirvDecorated.Remove(name, out IReadOnlyList<SpirvDecoration>? decorations)) ApplySpirvDecorations(id, decorations, null);
    }

    // The plain decorations come first, then the <id> ones, then the strings, each kind in decoration order.
    void ApplySpirvDecorations(uint target, IReadOnlyList<SpirvDecoration> decorations, int? member)
    {
        foreach (SpirvDecorationKind kind in (SpirvDecorationKind[])[SpirvDecorationKind.Literal, SpirvDecorationKind.Id, SpirvDecorationKind.String])
            foreach (SpirvDecoration d in decorations.Where(d => d.Kind == kind).OrderBy(d => d.Decoration))
            {
                var decoration = (Decoration)d.Decoration;
                switch (kind)
                {
                    case SpirvDecorationKind.Literal:
                        uint[] words = [.. d.Operands.SelectMany(o => SpirvLiteralWords((Literal)o))];
                        if (member is int m) _m.MemberDecorate(target, m, decoration, words);
                        else _m.Decorate(target, decoration, words);
                        break;
                    case SpirvDecorationKind.Id:
                        if (member is not null) throw new GlslParseException("member cannot have a spirv_decorate_id qualifier");
                        _m.DecorateId(target, decoration, [.. d.Operands.Select(SpirvDecorationOperandId)]);
                        break;
                    default:
                        IEnumerable<string> strings = d.Operands.Select(o => ((Literal)o).Text);
                        if (member is int sm) _m.MemberDecorateString(target, sm, decoration, strings);
                        else _m.DecorateString(target, decoration, strings);
                        break;
                }
            }
    }

    uint SpirvDecorationOperandId(Expr e)
    {
        if (UsesSpecConstant(e)) return SpecConstantExpr(e).Id;
        if (EvalConst(e) is CVal c) return Materialize(c).Id;
        if (e is Ident id && ResolveGlobal(id.Name) is Global g) return g.VarId;
        throw new GlslParseException("'spirv_decorate_id' : only allow constants or variables which are not elements of a composite", e.Line);
    }

    static void RejectDuplicateSpirvDecorations(Qualifiers q, int line)
    {
        foreach (var dup in q.SpirvDecorations.GroupBy(d => (d.Kind, d.Decoration)).Where(g => g.Count() > 1))
            throw new GlslParseException($"'spirv_decorate' : too many SPIR-V decorate qualifiers (decoration={dup.Key.Decoration})", line);
    }

    void RegisterSpirvFunction(FunctionProto f)
    {
        UseDefaultPrecision(f);
        var pars = f.Parameters.Select(p =>
        {
            GlslType type = ApplyArrayDims(ResolveTypeRef(p.Type), p.Array);
            if (p.Qualifiers.Has("spirv_literal") && type is not ScalarType { Kind: Scalar.Float or Scalar.Int or Scalar.UInt or Scalar.Bool })
                throw new GlslParseException($"'{Types.Name(type)}' : cannot use spirv_literal qualifier", f.Line);
            return new FnParam(p.Name ?? "", type, IsIn: true, IsOut: false, Quals: p.Qualifiers);
        }).ToList();
        GlslType returnType = ResolveTypeRef(f.ReturnType);
        var info = new UserFunction(returnType, pars) { Spirv = f.Spirv };
        if (!_userFunctions.TryGetValue(f.Name, out List<UserFunction>? list)) _userFunctions[f.Name] = list = [];
        if (!list.Any(o => o.Spirv is not null && o.Params.Select(p => p.Type).SequenceEqual(pars.Select(p => p.Type))))
            list.Add(info);
    }

    // The arguments evaluate in order: a spirv_by_reference argument as its pointer, a spirv_literal one as a
    // literal operand (no constant instruction), the rest as values converted to the parameter type.
    Value LowerSpirvCall(Call call, UserFunction fn)
    {
        SpirvInstruction inst = fn.Spirv!;
        var operands = new List<uint>();
        for (int i = 0; i < fn.Params.Count; i++)
        {
            FnParam p = fn.Params[i];
            Expr arg = call.Args[i];
            if (p.Quals?.Has("spirv_literal") == true)
            {
                if (UsesSpecConstant(arg) || EvalConst(arg) is not CScalar c)
                    throw new GlslParseException("'spirv_literal' : Non front-end constant expressions cannot be passed for 'spirv_literal' parameters.");
                bool fromFloat = c.Kind is Scalar.Float or Scalar.Double or Scalar.Half;
                operands.Add(((ScalarType)p.Type).Kind switch
                {
                    Scalar.Float => BitConverter.SingleToUInt32Bits(fromFloat ? (float)c.F : c.I),
                    Scalar.Bool => (fromFloat ? c.F != 0 : c.I != 0) ? 1u : 0u,
                    _ => unchecked((uint)(fromFloat ? (long)c.F : c.I)),
                });
            }
            else if (p.Quals?.Has("spirv_by_reference") == true)
                operands.Add(Collapse(BuildAccess(arg), lValueOnly: true));
            else
                operands.Add(LowerArgAs(arg, p.Type, $"'{call.Name}'").Id);
        }
        bool isVoid = fn.ReturnType is ScalarType { Kind: Scalar.Void };
        if (inst.Set.Length == 0)
            return isVoid ? VoidOp((Op)inst.Id, [.. operands]) : new Value(Emit((Op)inst.Id, SpvType(fn.ReturnType), [.. operands]), fn.ReturnType, false);
        uint set = _m.ImportExtInstSet(inst.Set);
        uint id = Emit(Op.ExtInst, SpvType(fn.ReturnType), [set, (uint)inst.Id, .. operands]);
        return isVoid ? new Value(0, Types.Void, false) : new Value(id, fn.ReturnType, false);
    }
}
