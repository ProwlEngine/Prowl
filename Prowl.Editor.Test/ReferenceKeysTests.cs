// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

// Dependents are only recompiled when the API key of what they reference changes, so a key that misses a change ships stale code.
public class ReferenceKeysTests
{
    private const string Base = "public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 2) { return x; } }";

    [Theory]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 2) { return x * 40 + 1; } }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 2) { return H(x); } private int H(int y) => y; }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 2) { System.Func<int> f = () => x; return f(); } }")]
    public void BodyOnlyChange_KeepsKey(string changed) => Assert.Equal(Key(Base), Key(changed));

    [Theory]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public long M(int x = 2) { return x; } }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 3; public int M(int x = 2) { return x; } }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 5) { return x; } }")]
    [InlineData("public struct S { private int _a; private object _b; } public class C { public const int K = 1; public int M(int x = 2) { return x; } }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int x = 2) { return x; } public void N() { } }")]
    [InlineData("public struct S { private int _a; } public class C { public const int K = 1; public int M(int y = 2) { return y; } }")]
    public void VisibleChange_ChangesKey(string changed) => Assert.NotEqual(Key(Base), Key(changed));

    private static string Key(string source)
    {
        CSharpCompilation compilation = CSharpCompilation.Create("Keyed", [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        using var stream = new MemoryStream();
        Assert.True(compilation.Emit(stream).Success);
        return ReferenceKeys.Api(stream.ToArray())!;
    }
}
