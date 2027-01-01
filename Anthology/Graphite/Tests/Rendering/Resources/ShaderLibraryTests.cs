using System;
using System.Linq;

using Prowl.Graphite.ShaderDef;

using Xunit;

namespace Prowl.Graphite.Rendering.Tests;

public class ShaderLibraryTests
{
    [Fact]
    public void Register_AddsShaderSource_ButNotBinaryData()
    {
        ShaderLibrary.Register(typeof(Renderer).Assembly);

        Assert.NotNull(ShaderLibrary.Get($"{ShaderLibrary.Prefix}Fallback.shader"));
        Assert.Null(ShaderLibrary.Get($"{ShaderLibrary.Prefix}Data/Dfg.bin"));
        Assert.DoesNotContain(ShaderLibrary.Names, name => name.EndsWith(".bin", StringComparison.Ordinal));
    }

    [Fact]
    public void BinaryData_IsStillEmbedded_ForLibraryDataToRead()
    {
        // The library leaves these out because LibraryData reads them as bytes, so they have to stay in the assembly.
        Assert.Contains($"{ShaderLibrary.Prefix}Data/Dfg.bin", typeof(Renderer).Assembly.GetManifestResourceNames());
    }
}
