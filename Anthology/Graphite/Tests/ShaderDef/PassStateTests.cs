using System;
using System.Globalization;
using System.Reflection;

using Prowl.Graphite.ShaderDef.Compiler;

using Xunit;

namespace Prowl.Graphite.ShaderDef.Tests;

public class PassStateTests
{
    [Fact]
    public void PropertyOperand_BindsTheFieldsInPlaceOfAValue()
    {
        PassState state = ShaderParser.ParsePassState("""
            ZTest [_ZTest]
            ZWrite Off
            Blend [_Src] InverseSourceAlpha
            Stencil { Ref [_Ref] Comp Equal }
            """, out PassStateBinding[] bindings);

        Assert.Equal(
            [
                new PassStateBinding(PassStateFields.DepthTest | PassStateFields.DepthComparison, "_ZTest"),
                new PassStateBinding(PassStateFields.SourceColorFactor | PassStateFields.SourceAlphaFactor, "_Src"),
                new PassStateBinding(PassStateFields.StencilReference, "_Ref"),
            ], bindings);
        Assert.Equal(0u, (uint)(state.Set & (PassStateFields.DepthTest | PassStateFields.DepthComparison | PassStateFields.SourceColorFactor | PassStateFields.StencilReference)));
        Assert.True((state.Set & PassStateFields.DestinationColorFactor) != 0);
        Assert.Equal(BlendFactor.InverseSourceAlpha, state.Blend.DestinationColorFactor);
        Assert.True(state.Blend.BlendEnabled);
        Assert.False(state.DepthStencil.DepthWriteEnabled);
    }

    [Fact]
    public void PassBindings_SurviveParseAndCopy()
    {
        ShaderPass pass = Parse.Pass("""
            Pass
            {
                Cull [_Cull]
                GLSLPROGRAM
                ENDGLSL
            }
            """);

        Assert.Equal([new PassStateBinding(PassStateFields.CullMode, "_Cull")], pass.Bindings);
        Assert.Equal(pass.Bindings, pass.Copy().Bindings);
    }

    [Fact]
    public void FromValue_ReadsZTestZeroAsDisabledAndTheRestAsComparisons()
    {
        PassStateFields ztest = PassStateFields.DepthTest | PassStateFields.DepthComparison;

        Assert.False(PassState.FromValue(ztest, 0).DepthStencil.DepthTestEnabled);
        PassState greater = PassState.FromValue(ztest, 1 + (int)ComparisonKind.Greater);
        Assert.True(greater.DepthStencil.DepthTestEnabled);
        Assert.Equal(ComparisonKind.Greater, greater.DepthStencil.DepthComparison);
        Assert.Equal(FaceCullMode.None, PassState.FromValue(PassStateFields.CullMode, (int)FaceCullMode.None).Raster.CullMode);
        Assert.True(PassState.FromValue(PassStateFields.DepthWrite, 1).DepthStencil.DepthWriteEnabled);
        Assert.Equal(BlendFactor.DestinationAlpha, PassState.FromValue(PassStateFields.SourceColorFactor, (int)BlendFactor.DestinationAlpha).Blend.SourceColorFactor);
        Assert.Equal(ztest, PassState.FromValue(ztest, 3).Set);
    }

    [Fact]
    public void InvalidNumber_ReportsLineAndColumn()
    {
        // A hex literal is a valid Number token but not a valid float, and it sits on line 2,
        // so the diagnostic must point there rather than line 1.
        ParseException ex = Assert.Throws<ParseException>(() => Parse.State("""
            Cull Back
            Offset 0xFF 0
            """));

        Assert.Equal(2, ex.Line);
        Assert.Contains("number", ex.Message);
    }

    [Fact]
    public void Equals_IgnoresValuesOutsideTheSetMask()
    {
        PassState a = new() { Set = PassStateFields.CullMode, Raster = new() { CullMode = FaceCullMode.Front, DepthBiasEnabled = true } };
        PassState b = new() { Set = PassStateFields.CullMode, Raster = new() { CullMode = FaceCullMode.Front }, Blend = new() };

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void EveryFlag_IsCopiedByApplyAndCompared()
    {
        PassState source = new()
        {
            Raster = (RasterizerStateDescription)Fill(typeof(RasterizerStateDescription)),
            DepthStencil = (DepthStencilStateDescription)Fill(typeof(DepthStencilStateDescription)),
            Blend = (BlendAttachmentDescription)Fill(typeof(BlendAttachmentDescription)),
            AlphaToCoverage = true,
        };

        foreach (PassStateFields flag in Enum.GetValues<PassStateFields>())
        {
            if (flag == PassStateFields.None)
                continue;

            source.Set = flag;
            PassState applied = new PassState().Apply(source);
            PassState flagOnly = new() { Set = flag };

            Assert.False(flagOnly.Equals(applied), $"{flag} is not copied by Apply or not compared by Equals.");
        }
    }

    private static object Fill(Type type)
    {
        if (type == typeof(bool))
            return true;
        if (type == typeof(float))
            return 1.5f;
        if (type == typeof(byte))
            return (byte)7;
        if (type == typeof(uint))
            return 7u;
        if (type.IsEnum)
        {
            foreach (object value in Enum.GetValues(type))
            {
                if (Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0)
                    return value;
            }
        }
        if (type.IsValueType && !type.IsEnum)
        {
            object instance = Activator.CreateInstance(type)!;
            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                field.SetValue(instance, Fill(field.FieldType));
            return instance;
        }

        throw new NotSupportedException(type.Name);
    }
}
