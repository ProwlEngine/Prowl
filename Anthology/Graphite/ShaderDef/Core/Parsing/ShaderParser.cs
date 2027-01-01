using System;
using System.Collections.Generic;
using System.Text;

using Prowl.Crumb;
using Prowl.Vector;


namespace Prowl.Graphite.ShaderDef;


/// <summary>
/// Parses shaderdef markdown files into the core data types.
/// </summary>
public static class ShaderParser
{
    // ==================== ShaderDefinition ====================

    // Parses a property block: Properties { ... }
    static ShaderProperty[] ParsePropertiesBlock(ref Tokenizer<ShaderToken> t)
    {
        ParserUtility.ExpectKeyword(ref t, "Properties");
        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        List<ShaderProperty> properties = [];
        HashSet<string> names = [];

        while (t.Peek().Kind == ShaderToken.Identifier)
        {
            Token<ShaderToken> nameToken = t.Peek();
            ShaderProperty property = ParseProperty(ref t);

            if (!names.Add(property.Name))
                throw Exceptions.Duplicate("property", property.Name, nameToken);

            properties.Add(property);
        }

        ParserUtility.Expect(ref t, ShaderToken.CloseBrace);
        return properties.ToArray();
    }


    // The main parser for a shader markup language inspired by ShaderLab.
    // Contains a property block, a surface block or pass blocks or both, and a fallback. A surface block is kept as data
    // for the renderer to expand: Surface "Model" { ... }, or Surface "Model" Forward { ... } for one lit as it is drawn.
    static ShaderDefinition ParseShader(ref Tokenizer<ShaderToken> t)
    {
        ParserUtility.ExpectKeyword(ref t, "Shader");
        string name = ParserUtility.QuotedString(ref t);

        if (string.IsNullOrWhiteSpace(name))
            throw new ParseException("Shader must contain non-empty name", t.Line, t.Column);

        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        ShaderProperty[] properties = [];
        if (ParserUtility.PeekKeyword(ref t, "Properties"))
            properties = ParsePropertiesBlock(ref t);

        List<ShaderPass> passes = [];
        HashSet<string> passNames = [];
        ShaderSurface? surface = null;
        if (ParserUtility.PeekKeyword(ref t, "Surface"))
        {
            Token<ShaderToken> surfaceToken = t.Next();
            string model = ParserUtility.QuotedString(ref t);
            bool forward = ParserUtility.PeekKeyword(ref t, "Forward");
            if (forward)
                t.Next();
            ParserUtility.Expect(ref t, ShaderToken.OpenBrace);
            string code = t.Peek().Kind == ShaderToken.GlslProgram ? ParserUtility.Program(ref t) : "";
            string lighting = "";
            string vertex = "";
            while (true)
            {
                if (lighting.Length == 0 && ParserUtility.PeekKeyword(ref t, "Lighting"))
                    lighting = ParseSubProgram(ref t);
                else if (vertex.Length == 0 && ParserUtility.PeekKeyword(ref t, "Vertex"))
                    vertex = ParseSubProgram(ref t);
                else
                    break;
            }
            ParserUtility.ExpectClose(ref t, "Surface", "an optional GLSLPROGRAM block, then optional Lighting and Vertex blocks in either order");
            surface = new ShaderSurface(model, code, surfaceToken.Line, lighting, vertex, forward);
        }

        while (ParserUtility.PeekKeyword(ref t, "Pass"))
        {
            Token<ShaderToken> passToken = t.Peek();
            ShaderPass pass = ParsePass(ref t);

            // Pass names are optional, so only named passes are checked for collisions.
            if (pass.Name.Length > 0 && !passNames.Add(pass.Name))
                throw Exceptions.Duplicate("pass name", pass.Name, passToken);

            passes.Add(pass);
        }

        foreach (ShaderPass pass in passes)
            pass.SourceName = name;

        string fallback = "";
        if (ParserUtility.PeekKeyword(ref t, "Fallback"))
        {
            t.Next();
            fallback = ParserUtility.QuotedString(ref t);
        }

        // Checked after the closing brace, so a Pass placed after Fallback is reported as stray rather than as no passes.
        Token<ShaderToken> close = ParserUtility.ExpectClose(ref t, "Shader", "optional Properties, an optional Surface, Pass blocks, then an optional Fallback");
        if (passes.Count == 0 && surface == null)
            throw Exceptions.NoPasses(close);

        Token<ShaderToken> trailing = t.Peek();
        if (trailing.Kind != ShaderToken.EndOfFile)
            throw Exceptions.TrailingContent(ParserUtility.Text(ref t, trailing), trailing);

        return new ShaderDefinition
        {
            Name = name,
            Properties = properties,
            Passes = passes.ToArray(),
            Fallback = fallback,
            Surface = surface,
        };
    }


    // A named block of a Surface block holding one program, such as Lighting { GLSLPROGRAM ... ENDGLSL }
    static string ParseSubProgram(ref Tokenizer<ShaderToken> t)
    {
        t.Next();
        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);
        string code = ParserUtility.Program(ref t);
        ParserUtility.Expect(ref t, ShaderToken.CloseBrace);
        return code;
    }


    /// <summary>
    /// Parses a full .shaderdef file.
    /// </summary>
    public static ShaderDefinition Parse(string source)
    {
        Tokenizer<ShaderToken> tokenizer = ShaderTokenizer.Create(source);
        return ParseShader(ref tokenizer);
    }


    /// <summary>Whether a document is a ShadingModel rather than a Shader, by the keyword it opens with.</summary>
    public static bool IsShadingModel(string source)
    {
        Tokenizer<ShaderToken> t = ShaderTokenizer.Create(source);
        return ParserUtility.PeekKeyword(ref t, "ShadingModel");
    }


    /// <summary>
    /// Parses a ShadingModel document: its name, then in any order Properties, Base "Model", Define "NAME" lines,
    /// ForwardOnly, LightWraps, and the Pack, Unpack and Lighting blocks, each one program.
    /// </summary>
    public static ShadingModelDefinition ParseShadingModel(string source)
    {
        Tokenizer<ShaderToken> t = ShaderTokenizer.Create(source);
        ParserUtility.ExpectKeyword(ref t, "ShadingModel");
        string name = ParserUtility.QuotedString(ref t);
        if (string.IsNullOrWhiteSpace(name))
            throw new ParseException("ShadingModel must contain non-empty name", t.Line, t.Column);
        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        ShaderProperty[] properties = [];
        string? baseModel = null;
        List<string> defines = [];
        bool forwardOnly = false, lightWraps = false;
        string pack = "", unpack = "", lighting = "";
        while (true)
        {
            if (properties.Length == 0 && ParserUtility.PeekKeyword(ref t, "Properties"))
                properties = ParsePropertiesBlock(ref t);
            else if (baseModel == null && ParserUtility.PeekKeyword(ref t, "Base"))
            {
                t.Next();
                baseModel = ParserUtility.QuotedString(ref t);
            }
            else if (ParserUtility.PeekKeyword(ref t, "Define"))
            {
                t.Next();
                defines.Add(ParserUtility.QuotedString(ref t));
            }
            else if (!forwardOnly && ParserUtility.PeekKeyword(ref t, "ForwardOnly"))
            {
                t.Next();
                forwardOnly = true;
            }
            else if (!lightWraps && ParserUtility.PeekKeyword(ref t, "LightWraps"))
            {
                t.Next();
                lightWraps = true;
            }
            else if (pack.Length == 0 && ParserUtility.PeekKeyword(ref t, "Pack"))
                pack = ParseSubProgram(ref t);
            else if (unpack.Length == 0 && ParserUtility.PeekKeyword(ref t, "Unpack"))
                unpack = ParseSubProgram(ref t);
            else if (lighting.Length == 0 && ParserUtility.PeekKeyword(ref t, "Lighting"))
                lighting = ParseSubProgram(ref t);
            else
                break;
        }
        ParserUtility.Expect(ref t, ShaderToken.CloseBrace);

        Token<ShaderToken> trailing = t.Peek();
        if (trailing.Kind != ShaderToken.EndOfFile)
            throw Exceptions.TrailingContent(ParserUtility.Text(ref t, trailing), trailing);
        if (string.IsNullOrWhiteSpace(baseModel))
            throw new ParseException($"ShadingModel {name} names no Base model", t.Line, t.Column);
        return new ShadingModelDefinition(name, baseModel, properties, [.. defines], forwardOnly, pack, unpack, lighting) { LightWraps = lightWraps };
    }


    // ==================== ShaderPass ====================

    static string ParsePassName(ref Tokenizer<ShaderToken> t)
    {
        ParserUtility.ExpectKeyword(ref t, "Name");
        return ParserUtility.QuotedString(ref t);
    }


    static Dictionary<string, string> ParsePassTags(ref Tokenizer<ShaderToken> t)
    {
        ParserUtility.ExpectKeyword(ref t, "Tags");
        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        Dictionary<string, string> tags = [];

        while (t.Peek().Kind == ShaderToken.String)
        {
            Token<ShaderToken> keyToken = t.Peek();
            string key = ParserUtility.QuotedString(ref t);

            if (tags.ContainsKey(key))
                throw Exceptions.Duplicate("tag key", key, keyToken);

            ParserUtility.Expect(ref t, ShaderToken.Equals);
            string value = ParserUtility.QuotedString(ref t);
            tags[key] = value;
        }

        // An identifier followed by '=' is an unquoted key; any other is a missing closing brace, left to Expect.
        Token<ShaderToken> afterTags = t.Peek();
        if (afterTags.Kind == ShaderToken.Identifier)
        {
            Tokenizer<ShaderToken> next = t;
            next.Next();
            if (next.Peek().Kind == ShaderToken.Equals)
                throw Exceptions.UnquotedTagKey(ParserUtility.Text(ref t, afterTags), afterTags);
        }

        ParserUtility.Expect(ref t, ShaderToken.CloseBrace);
        return tags;
    }


    /// <summary>
    /// Parses a pass block.
    /// </summary>
    public static ShaderPass ParsePass(string source)
    {
        Tokenizer<ShaderToken> t = ShaderTokenizer.Create(source);
        return ParsePass(ref t);
    }


    const string PassLayout = "an optional Name, optional Tags, render state, then one GLSLPROGRAM block";


    internal static ShaderPass ParsePass(ref Tokenizer<ShaderToken> t)
    {
        ParserUtility.ExpectKeyword(ref t, "Pass");

        // Optional pass index.
        if (t.Peek().Kind is ShaderToken.Number or ShaderToken.Minus)
            ParserUtility.Integer(ref t);

        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        string name = "";
        if (ParserUtility.PeekKeyword(ref t, "Name"))
            name = ParsePassName(ref t);

        Dictionary<string, string>? tags = null;
        if (ParserUtility.PeekKeyword(ref t, "Tags"))
            tags = ParsePassTags(ref t);

        PassState state = ParsePassState(ref t, out PassStateBinding[] bindings);

        // State parsing stops at the first identifier it doesn't recognize. A program block is a
        // block token, not an identifier, so a leftover identifier here is a misplaced or misspelled command,
        // and a leftover string is a quoted one such as "Name" "Forward".
        Token<ShaderToken> afterState = t.Peek();
        if (ParserUtility.IsKeyword(ref t, afterState, "Name") || ParserUtility.IsKeyword(ref t, afterState, "Tags"))
            throw Exceptions.Misplaced("a render command or GLSLPROGRAM block", ParserUtility.Text(ref t, afterState), "Pass", PassLayout, afterState);
        if (afterState.Kind == ShaderToken.Identifier)
            throw Exceptions.UnknownCommand(ParserUtility.Text(ref t, afterState), afterState);
        if (afterState.Kind == ShaderToken.String)
            throw Exceptions.QuotedCommand(ParserUtility.Text(ref t, afterState), afterState);

        string source = ParserUtility.Program(ref t, out int sourceLine);

        ParserUtility.ExpectClose(ref t, "Pass", PassLayout);

        return new ShaderPass
        {
            Name = name,
            Tags = tags,
            State = state,
            Bindings = bindings,
            Source = source,
            SourceLine = sourceLine
        };
    }


    // ==================== PassState ====================

    static readonly Dictionary<string, bool> s_onStateMap = new()
    {
        { "On", true },
        { "Off", false }
    };


    static readonly Dictionary<string, FaceCullMode> s_faceCullModeMap = new()
    {
        { "Back", FaceCullMode.Back },
        { "Front", FaceCullMode.Front },
        { "Off", FaceCullMode.None }
    };


    static ColorWriteMask ParseMask(ref Tokenizer<ShaderToken> t, Token<ShaderToken> maskToken)
    {
        ColorWriteMask result = 0;

        foreach (char c in t.Slice(maskToken))
        {
            result |= c switch
            {
                'R' => ColorWriteMask.Red,
                'G' => ColorWriteMask.Green,
                'B' => ColorWriteMask.Blue,
                'A' => ColorWriteMask.Alpha,
                _ => throw new ParseException($"Invalid channel {c}. Expected any of [R, G, B, A]", maskToken.Line, maskToken.Column)
            };
        }

        return result;
    }


    // Consumes and parses a single stencil command if the identifier names one.
    // Returns false (without consuming) for any unrecognized identifier, e.g. the closing brace.
    static bool TryParseStencilCommand(ref Tokenizer<ShaderToken> t, string name, List<PassStateBinding> bindings, out PassState state)
    {
        switch (name)
        {
            case "Ref":
                t.Next();
                state = new() { Set = PassStateFields.StencilReference, DepthStencil = new() { StencilReference = (uint)Integer(ref t, bindings, PassStateFields.StencilReference) } };
                return true;

            case "ReadMask":
                t.Next();
                state = new() { Set = PassStateFields.StencilReadMask, DepthStencil = new() { StencilReadMask = (byte)(uint)Integer(ref t, bindings, PassStateFields.StencilReadMask) } };
                return true;

            case "WriteMask":
                t.Next();
                state = new() { Set = PassStateFields.StencilWriteMask, DepthStencil = new() { StencilWriteMask = (byte)(uint)Integer(ref t, bindings, PassStateFields.StencilWriteMask) } };
                return true;

            case "Comp":
                t.Next();
                ComparisonKind comp = Keyword<ComparisonKind>(ref t, bindings, PassStateFields.StencilFrontComparison | PassStateFields.StencilBackComparison);
                state = StencilFaces(PassStateFields.StencilFrontComparison | PassStateFields.StencilBackComparison, new() { Comparison = comp }, new() { Comparison = comp });
                return true;
            case "CompBack":
                t.Next();
                state = StencilFaces(PassStateFields.StencilBackComparison, back: new() { Comparison = Keyword<ComparisonKind>(ref t, bindings, PassStateFields.StencilBackComparison) });
                return true;
            case "CompFront":
                t.Next();
                state = StencilFaces(PassStateFields.StencilFrontComparison, front: new() { Comparison = Keyword<ComparisonKind>(ref t, bindings, PassStateFields.StencilFrontComparison) });
                return true;

            case "Pass":
                t.Next();
                StencilOperation pass = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontPass | PassStateFields.StencilBackPass);
                state = StencilFaces(PassStateFields.StencilFrontPass | PassStateFields.StencilBackPass, new() { Pass = pass }, new() { Pass = pass });
                return true;
            case "PassBack":
                t.Next();
                state = StencilFaces(PassStateFields.StencilBackPass, back: new() { Pass = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilBackPass) });
                return true;
            case "PassFront":
                t.Next();
                state = StencilFaces(PassStateFields.StencilFrontPass, front: new() { Pass = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontPass) });
                return true;

            case "Fail":
                t.Next();
                StencilOperation fail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontFail | PassStateFields.StencilBackFail);
                state = StencilFaces(PassStateFields.StencilFrontFail | PassStateFields.StencilBackFail, new() { Fail = fail }, new() { Fail = fail });
                return true;
            case "FailBack":
                t.Next();
                state = StencilFaces(PassStateFields.StencilBackFail, back: new() { Fail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilBackFail) });
                return true;
            case "FailFront":
                t.Next();
                state = StencilFaces(PassStateFields.StencilFrontFail, front: new() { Fail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontFail) });
                return true;

            case "ZFail":
                t.Next();
                StencilOperation zfail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontDepthFail | PassStateFields.StencilBackDepthFail);
                state = StencilFaces(PassStateFields.StencilFrontDepthFail | PassStateFields.StencilBackDepthFail, new() { DepthFail = zfail }, new() { DepthFail = zfail });
                return true;
            case "ZFailBack":
                t.Next();
                state = StencilFaces(PassStateFields.StencilBackDepthFail, back: new() { DepthFail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilBackDepthFail) });
                return true;
            case "ZFailFront":
                t.Next();
                state = StencilFaces(PassStateFields.StencilFrontDepthFail, front: new() { DepthFail = Keyword<StencilOperation>(ref t, bindings, PassStateFields.StencilFrontDepthFail) });
                return true;

            default:
                state = default!;
                return false;
        }
    }


    static PassState StencilFaces(PassStateFields set, StencilBehaviorDescription front = default, StencilBehaviorDescription back = default)
        => new() { Set = set, DepthStencil = new() { StencilFront = front, StencilBack = back } };


    static PassState ParseStencil(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings)
    {
        ParserUtility.Expect(ref t, ShaderToken.OpenBrace);

        List<PassState> states = [];

        while (t.Peek().Kind == ShaderToken.Identifier)
        {
            string name = t.Slice(t.Peek()).ToString();
            if (!TryParseStencilCommand(ref t, name, bindings, out PassState state))
                break;
            states.Add(state);
        }

        // The loop only stops on an identifier when it names no stencil command; a stencil block
        // otherwise ends at its closing brace, so a leftover identifier is a misspelled command.
        Token<ShaderToken> after = t.Peek();
        if (after.Kind == ShaderToken.Identifier)
            throw Exceptions.UnknownCommand(ParserUtility.Text(ref t, after), after);

        ParserUtility.Expect(ref t, ShaderToken.CloseBrace);
        states.Add(new() { Set = PassStateFields.StencilTest, DepthStencil = new() { StencilTestEnabled = true } });
        // Earlier entries win, so these only fill masks the block left unset
        states.Add(new() { Set = PassStateFields.StencilReadMask | PassStateFields.StencilWriteMask, DepthStencil = new() { StencilReadMask = 255, StencilWriteMask = 255 } });
        return FromSeveral(states);
    }


    // Consumes and parses a single render-state command if the identifier names one.
    // Returns false (without consuming) for any unrecognized identifier, which terminates the
    // command loop, e.g. on reaching the GLSLPROGRAM block.
    static bool TryParseRenderCommand(ref Tokenizer<ShaderToken> t, string name, List<PassStateBinding> bindings, out PassState state)
    {
        switch (name)
        {
            case "AlphaToMask":
                t.Next();
                state = new() { Set = PassStateFields.AlphaToCoverage, AlphaToCoverage = Keyword(ref t, bindings, PassStateFields.AlphaToCoverage, s_onStateMap) };
                return true;

            case "BlendOp":
                t.Next();
                BlendFunction blendop = Keyword<BlendFunction>(ref t, bindings, PassStateFields.ColorFunction | PassStateFields.AlphaFunction);
                state = new() { Set = PassStateFields.ColorFunction | PassStateFields.AlphaFunction, Blend = new() { ColorFunction = blendop, AlphaFunction = blendop } };
                return true;

            case "Cull":
                t.Next();
                state = new() { Set = PassStateFields.CullMode, Raster = new() { CullMode = Keyword(ref t, bindings, PassStateFields.CullMode, s_faceCullModeMap) } };
                return true;

            case "ZClip":
                t.Next();
                state = new() { Set = PassStateFields.DepthClip, Raster = new() { DepthClipEnabled = Keyword(ref t, bindings, PassStateFields.DepthClip, s_onStateMap) } };
                return true;

            case "ZTest":
                t.Next();
                if (Bind(ref t, bindings, PassStateFields.DepthTest | PassStateFields.DepthComparison))
                    state = new();
                else if (ParserUtility.PeekKeyword(ref t, "Disabled"))
                {
                    t.Next();
                    state = new() { Set = PassStateFields.DepthTest, DepthStencil = new() { DepthTestEnabled = false } };
                }
                else
                {
                    state = new()
                    {
                        Set = PassStateFields.DepthTest | PassStateFields.DepthComparison,
                        DepthStencil = new() { DepthTestEnabled = true, DepthComparison = ParserUtility.Keywords<ComparisonKind>(ref t) }
                    };
                }
                return true;

            case "ZWrite":
                t.Next();
                state = new() { Set = PassStateFields.DepthWrite, DepthStencil = new() { DepthWriteEnabled = Keyword(ref t, bindings, PassStateFields.DepthWrite, s_onStateMap) } };
                return true;

            case "ColorMask":
                t.Next();
                if (Bind(ref t, bindings, PassStateFields.ColorWriteMask))
                {
                    state = new();
                    return true;
                }
                Token<ShaderToken> mask = ParserUtility.Expect(ref t, ShaderToken.Identifier);
                state = new() { Set = PassStateFields.ColorWriteMask, Blend = new() { ColorWriteMask = ParseMask(ref t, mask) } };
                return true;

            case "Offset":
                t.Next();
                float factor = Number(ref t, bindings, PassStateFields.DepthBiasSlope);
                float units = Number(ref t, bindings, PassStateFields.DepthBiasConstant);
                state = new()
                {
                    Set = PassStateFields.DepthBias | PassStateFields.DepthBiasSlope | PassStateFields.DepthBiasConstant,
                    Raster = new() { DepthBiasEnabled = true, DepthBiasSlopeFactor = factor, DepthBiasConstantFactor = units }
                };
                return true;

            case "Blend":
                t.Next();
                BlendFactor src = Keyword<BlendFactor>(ref t, bindings, PassStateFields.SourceColorFactor | PassStateFields.SourceAlphaFactor);
                BlendFactor dst = Keyword<BlendFactor>(ref t, bindings, PassStateFields.DestinationColorFactor | PassStateFields.DestinationAlphaFactor);
                state = new()
                {
                    Set = PassStateFields.BlendEnabled | PassStateFields.SourceColorFactor | PassStateFields.SourceAlphaFactor
                        | PassStateFields.DestinationColorFactor | PassStateFields.DestinationAlphaFactor,
                    Blend = new()
                    {
                        BlendEnabled = true,
                        SourceColorFactor = src,
                        SourceAlphaFactor = src,
                        DestinationColorFactor = dst,
                        DestinationAlphaFactor = dst
                    }
                };
                return true;

            case "BlendRGB":
                t.Next();
                BlendFactor srcRgb = Keyword<BlendFactor>(ref t, bindings, PassStateFields.SourceColorFactor);
                BlendFactor dstRgb = Keyword<BlendFactor>(ref t, bindings, PassStateFields.DestinationColorFactor);
                state = new()
                {
                    Set = PassStateFields.BlendEnabled | PassStateFields.SourceColorFactor | PassStateFields.DestinationColorFactor,
                    Blend = new() { BlendEnabled = true, SourceColorFactor = srcRgb, DestinationColorFactor = dstRgb }
                };
                return true;

            case "BlendAlpha":
                t.Next();
                BlendFactor srcA = Keyword<BlendFactor>(ref t, bindings, PassStateFields.SourceAlphaFactor);
                BlendFactor dstA = Keyword<BlendFactor>(ref t, bindings, PassStateFields.DestinationAlphaFactor);
                state = new()
                {
                    Set = PassStateFields.BlendEnabled | PassStateFields.SourceAlphaFactor | PassStateFields.DestinationAlphaFactor,
                    Blend = new() { BlendEnabled = true, SourceAlphaFactor = srcA, DestinationAlphaFactor = dstA }
                };
                return true;

            case "Stencil":
                t.Next();
                state = ParseStencil(ref t, bindings);
                return true;

            default:
                state = default!;
                return false;
        }
    }


    static PassState FromSeveral(List<PassState> others)
    {
        if (others.Count == 0)
            return new();

        PassState value = others[0];

        for (int i = 1; i < others.Count; i++)
            value = value.Apply(others[i]);

        return value;
    }


    /// <summary>
    /// Parses pass state: unordered blend, depth, stencil, raster commands. Operands written as [Property] are left unset.
    /// </summary>
    public static PassState ParsePassState(string source) => ParsePassState(source, out _);


    /// <summary>
    /// Parses pass state, with the operands written as [Property] as bindings in place of values.
    /// </summary>
    public static PassState ParsePassState(string source, out PassStateBinding[] bindings)
    {
        Tokenizer<ShaderToken> t = ShaderTokenizer.Create(source);
        return ParsePassState(ref t, out bindings);
    }


    internal static PassState ParsePassState(ref Tokenizer<ShaderToken> t, out PassStateBinding[] bindings)
    {
        List<PassState> states = [];
        List<PassStateBinding> bound = [];

        while (t.Peek().Kind == ShaderToken.Identifier)
        {
            string name = t.Slice(t.Peek()).ToString();
            if (!TryParseRenderCommand(ref t, name, bound, out PassState state))
                break;
            states.Add(state);
        }

        PassState result = FromSeveral(states);
        foreach (PassStateBinding binding in bound)
            result.Set &= ~binding.Fields;
        bindings = [.. bound];
        return result;
    }


    // An operand written as [Property] binds fields to the material's value of the property and reads as default
    static bool Bind(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings, PassStateFields fields)
    {
        if (!t.TryConsume(ShaderToken.OpenBracket))
            return false;
        Token<ShaderToken> property = ParserUtility.Expect(ref t, ShaderToken.Identifier);
        ParserUtility.Expect(ref t, ShaderToken.CloseBracket);
        bindings.Add(new PassStateBinding(fields, t.Slice(property).ToString()));
        return true;
    }


    static T Keyword<T>(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings, PassStateFields fields) where T : struct, Enum
        => Bind(ref t, bindings, fields) ? default : ParserUtility.Keywords<T>(ref t);


    static T Keyword<T>(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings, PassStateFields fields, Dictionary<string, T> values) where T : struct
        => Bind(ref t, bindings, fields) ? default : ParserUtility.Keywords(ref t, values);


    static int Integer(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings, PassStateFields fields)
        => Bind(ref t, bindings, fields) ? 0 : ParserUtility.Integer(ref t);


    static float Number(ref Tokenizer<ShaderToken> t, List<PassStateBinding> bindings, PassStateFields fields)
        => Bind(ref t, bindings, fields) ? 0f : ParserUtility.Float(ref t);


    // ==================== ShaderProperty ====================

    // Rejects a value whose leading token can't begin the property's type, so a mismatch reports
    // the expected shape rather than a generic "expected number/(" from the underlying parser.
    static void ValidateValueShape(ref Tokenizer<ShaderToken> t, ShaderPropertyType type)
    {
        Token<ShaderToken> value = t.Peek();

        (bool ok, string expected) = type switch
        {
            ShaderPropertyType.Float or
            ShaderPropertyType.Integer =>
                (value.Kind is ShaderToken.Number or ShaderToken.Minus, "a scalar number"),

            ShaderPropertyType.Bool =>
                (value.Kind == ShaderToken.Identifier, "true or false"),

            ShaderPropertyType.Color or
            ShaderPropertyType.Vector =>
                (value.Kind == ShaderToken.OpenParen, "a 4-component vector like (x, y, z, w)"),

            ShaderPropertyType.Vector2 =>
                (value.Kind == ShaderToken.OpenParen, "a 2-component vector like (x, y)"),

            ShaderPropertyType.Vector3 =>
                (value.Kind == ShaderToken.OpenParen, "a 3-component vector like (x, y, z)"),

            ShaderPropertyType.Matrix =>
                (value.Kind == ShaderToken.OpenParen, "a 4x4 matrix like ((..)(..)(..)(..))"),

            _ => (value.Kind == ShaderToken.String, "a texture name like \"name\" {}")
        };

        if (!ok)
            throw Exceptions.PropertyValue(type.ToString(), expected, ParserUtility.Found(ref t, value), value);
    }


    static readonly Dictionary<string, bool> s_boolValueMap = new()
    {
        { "true", true },
        { "false", false }
    };


    static object PropertyValue(ref Tokenizer<ShaderToken> t, ShaderPropertyType type)
    {
        ValidateValueShape(ref t, type);

        return type switch
        {
            ShaderPropertyType.Float => ParserUtility.Float(ref t),
            ShaderPropertyType.Integer => (float)ParserUtility.Integer(ref t),
            ShaderPropertyType.Bool => ParserUtility.Keywords(ref t, s_boolValueMap) ? 1f : 0f,
            ShaderPropertyType.Color or
            ShaderPropertyType.Vector => ParserUtility.Vector(ref t),
            ShaderPropertyType.Vector2 => ParserUtility.Vector(ref t, 2),
            ShaderPropertyType.Vector3 => ParserUtility.Vector(ref t, 3),
            ShaderPropertyType.Matrix => ParserUtility.Matrix(ref t),
            ShaderPropertyType.Texture2D or
            ShaderPropertyType.Texture2DArray or
            ShaderPropertyType.Texture3D or
            ShaderPropertyType.TextureCubemap or
            ShaderPropertyType.TextureCubemapArray => ParserUtility.Texture(ref t),

            _ => throw new NotSupportedException($"Unsupported type {type}")
        };
    }


    // Parses [Attribute] [Attribute(args)] after a property, keeping each as source text without the brackets.
    static string[] Attributes(ref Tokenizer<ShaderToken> t)
    {
        List<string> attributes = [];
        while (t.TryConsume(ShaderToken.OpenBracket))
        {
            Token<ShaderToken> nameToken = ParserUtility.Expect(ref t, ShaderToken.Identifier, "attribute name");
            StringBuilder text = new(t.Slice(nameToken).ToString());
            if (t.TryConsume(ShaderToken.OpenParen))
            {
                text.Append('(');
                bool first = true;
                while (!t.TryConsume(ShaderToken.CloseParen))
                {
                    if (!first)
                        ParserUtility.Expect(ref t, ShaderToken.Comma);
                    text.Append(first ? "" : ", ");
                    if (t.TryConsume(ShaderToken.Minus))
                        text.Append('-');
                    Token<ShaderToken> argument = t.Peek();
                    if (argument.Kind is not (ShaderToken.Number or ShaderToken.Identifier or ShaderToken.String))
                        throw new ParseException($"Expected an attribute argument, found {ParserUtility.Found(ref t, argument)}", argument.Line, argument.Column);
                    t.Next();
                    text.Append(t.Slice(argument));
                    first = false;
                }
                text.Append(')');
            }
            ParserUtility.Expect(ref t, ShaderToken.CloseBracket);
            attributes.Add(text.ToString());
        }

        return attributes.ToArray();
    }


    /// <summary>
    /// Parses one property: Name("Display Name", Type) = Value [Attribute]
    /// </summary>
    public static ShaderProperty ParseProperty(string source)
    {
        Tokenizer<ShaderToken> t = ShaderTokenizer.Create(source);
        return ParseProperty(ref t);
    }


    internal static ShaderProperty ParseProperty(ref Tokenizer<ShaderToken> t)
    {
        Token<ShaderToken> nameToken = ParserUtility.Expect(ref t, ShaderToken.Identifier, "property name");
        string name = t.Slice(nameToken).ToString();

        ParserUtility.Expect(ref t, ShaderToken.OpenParen);
        string display = ParserUtility.QuotedString(ref t);
        ParserUtility.Expect(ref t, ShaderToken.Comma);
        ShaderPropertyType type = ParserUtility.Keywords<ShaderPropertyType>(ref t);
        ParserUtility.Expect(ref t, ShaderToken.CloseParen);

        object? value = null;
        if (t.TryConsume(ShaderToken.Equals))
            value = PropertyValue(ref t, type);

        return new ShaderProperty
        {
            Name = name,
            DisplayName = display,
            PropertyType = type,

            Value = value switch
            {
                float f => new Float4(f, 0, 0, 0),
                Float4 v => v,
                _ => Float4.Zero
            },

            MatrixValue = value is Float4x4 m ? m : Float4x4.Zero,

            TextureValue = value as string ?? "",

            HasDefault = value != null,

            Attributes = Attributes(ref t),
        };
    }
}
