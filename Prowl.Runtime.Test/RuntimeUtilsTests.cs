// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>A type saved under another name, for the former name tests.</summary>
[Prowl.Echo.FormerlySerializedAs("Prowl.Runtime.Test.RuntimeUtilsOldName")]
public sealed class RuntimeUtilsRenamed { }

/// <summary>
/// Runs <see cref="RuntimeUtilsTests"/> on its own. Its tests count assembly searches, which any assembly loaded by
/// a test running alongside would reset, and swap <see cref="RuntimeUtils.AssemblySource"/>, which every other test
/// resolving a type would see.
/// </summary>
[CollectionDefinition(nameof(RuntimeUtilsTests), DisableParallelization = true)]
public sealed class RuntimeUtilsCollection { }

[MovedFrom("Prowl.Runtime")]
internal sealed class MovedProbe;

/// <summary>Tests for <see cref="RuntimeUtils.ResolveType"/> assembly-qualified name binding.</summary>
[Collection(nameof(RuntimeUtilsTests))]
public class RuntimeUtilsTests
{
    private static readonly string s_testAssembly = typeof(RuntimeUtilsTests).Assembly.GetName().Name!;

    /// <summary>
    /// An asset entry records its type's name when it is imported, so a class renamed since must still resolve.
    /// </summary>
    [Fact]
    public void ResolveType_FormerName_ResolvesToRenamedType()
    {
        Assert.Equal(typeof(RuntimeUtilsRenamed), RuntimeUtils.ResolveType($"Prowl.Runtime.Test.RuntimeUtilsOldName, {s_testAssembly}"));
    }

    /// <summary>The former name only binds inside the assembly the name records.</summary>
    [Fact]
    public void ResolveType_FormerNameInAnotherAssembly_ReturnsNull()
    {
        Assert.Null(RuntimeUtils.ResolveType("Prowl.Runtime.Test.RuntimeUtilsOldName, Prowl.Runtime"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveType_NullOrBlank_ReturnsNull(string? name)
    {
        Assert.Null(RuntimeUtils.ResolveType(name!));
    }

    [Fact]
    public void ResolveType_DefaultContextType_RoundTrips()
    {
        Assert.Equal(typeof(RuntimeUtils), RuntimeUtils.ResolveType(typeof(RuntimeUtils).AssemblyQualifiedName!));
        Assert.Equal(typeof(int), RuntimeUtils.ResolveType(typeof(int).AssemblyQualifiedName!));
        Assert.Equal(typeof(List<string>), RuntimeUtils.ResolveType(typeof(List<string>).AssemblyQualifiedName!));
    }

    [Fact]
    public void ResolveType_WithoutAssemblyQualifier_ResolvesByFullName()
    {
        Assert.Equal(typeof(int), RuntimeUtils.ResolveType("System.Int32"));
        Assert.Equal(typeof(RuntimeUtils), RuntimeUtils.ResolveType("Prowl.Runtime.RuntimeUtils"));
    }

    // These names reach the editor from a persisted asset database, so a corrupt or truncated entry
    // must degrade to "unresolved" rather than throw out of a property getter inside a draw loop.
    [Theory]
    [InlineData("Foo,")]                                                                    // empty assembly name
    [InlineData("Foo, ==")]                                                                 // invalid assembly name
    [InlineData("Prowl.Runtime.RuntimeUtils[")]                                             // truncated
    [InlineData("Ns.T, Missing.Asm, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null")] // assembly not loaded
    public void ResolveType_MalformedOrUnloadable_ReturnsNullWithoutThrowing(string name)
    {
        Assert.Null(RuntimeUtils.ResolveType(name));
    }

    // Must not degrade into a loose simple-name search: the assembly recorded in the name is honored,
    // so two assemblies declaring the same type name can never be confused for one another.
    [Fact]
    public void ResolveType_TypeNameQualifiedWithWrongAssembly_ReturnsNull()
    {
        string wrong = $"Prowl.Runtime.RuntimeUtils, {typeof(int).Assembly.GetName().Name}";
        Assert.Null(RuntimeUtils.ResolveType(wrong));
    }

    // The reason ResolveType exists: user scripts (and their EngineObject/asset types) live in a
    // separate, collectible load context, which Type.GetType is not permitted to bind into. A dynamic
    // assembly stands in for that context here - it is reachable by reflection but not by Type.GetType.
    [Fact]
    public void ResolveType_TypeOutsideDefaultContext_ResolvesWhereTypeGetTypeCannot()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        Type outOfContext = DefineOutOfContextType();
        string aqn = outOfContext.AssemblyQualifiedName!;

        Assert.Null(Type.GetType(aqn, throwOnError: false));
        Assert.Same(outOfContext, RuntimeUtils.ResolveType(aqn));
    }

    // Generic arguments and array element types carry their own assembly qualifiers, so they have to
    // be bound out-of-context too - a naive "split on the first comma" never gets this right.
    [Fact]
    public void ResolveType_GenericArgumentAndArrayOfOutOfContextType_Resolve()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        Type outOfContext = DefineOutOfContextType();

        Type list = typeof(List<>).MakeGenericType(outOfContext);
        Type resolvedList = RuntimeUtils.ResolveType(list.AssemblyQualifiedName!)!;
        Assert.NotNull(resolvedList);
        Assert.Same(outOfContext, resolvedList.GetGenericArguments()[0]);

        Type array = outOfContext.MakeArrayType();
        Type resolvedArray = RuntimeUtils.ResolveType(array.AssemblyQualifiedName!)!;
        Assert.NotNull(resolvedArray);
        Assert.Same(outOfContext, resolvedArray.GetElementType());
    }

    // Saved preferences name closed generics like List<UserType>. FindType used to split that at a comma inside
    // the brackets, miss, and then search the types of every loaded assembly, which is slow with packages loaded.
    [Fact]
    public void FindType_GenericOfOutOfContextType_ResolvesWithoutSearchingTypes()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        Type outOfContext = DefineOutOfContextType();
        Type list = typeof(List<>).MakeGenericType(outOfContext);

        Assert.Same(list, RuntimeUtils.FindType(list.AssemblyQualifiedName!));
    }

    // A hot reload leaves the outgoing script assembly loaded under the same simple name as the incoming one,
    // and the domain lists it first. Resolving a component's persisted $type has to reach the current build,
    // or the scene comes back running the code the user just replaced.
    [Fact]
    public void FindType_TwoBuildsOfOneAssembly_ResolvesAgainstTheLiveOne()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        Type stale = DefineNamedType("HotReloadDuplicate", "Comp");
        Type live = DefineNamedType("HotReloadDuplicate", "Comp");
        Assert.NotSame(stale, live);

        Func<IEnumerable<Assembly>> previous = RuntimeUtils.AssemblySource;
        try
        {
            // Live first, exactly as the editor orders it. The stale build is still enumerable.
            RuntimeUtils.AssemblySource = () => new[] { live.Assembly, stale.Assembly };
            Assert.Same(live, RuntimeUtils.FindType("Comp, HotReloadDuplicate"));

            // Load order alone must not decide it, which is the bug: the domain would hand back the stale one.
            RuntimeUtils.AssemblySource = () => new[] { stale.Assembly, live.Assembly };
            Assert.Same(stale, RuntimeUtils.FindType("Comp, HotReloadDuplicate"));
        }
        finally
        {
            RuntimeUtils.AssemblySource = previous;
        }
    }

    /// <summary>
    /// A name that can't resolve is remembered, so asking again doesn't search every loaded assembly.
    /// </summary>
    [Fact]
    public void ResolveType_Miss_IsRememberedUntilSomethingChanges()
    {
        Func<IEnumerable<Assembly>> previous = RuntimeUtils.AssemblySource;
        int searches = 0;
        try
        {
            RuntimeUtils.AssemblySource = () => { searches++; return previous(); };
            string name = $"Nowhere.Missing{Guid.NewGuid():N}, Prowl.Runtime";

            // A first miss can load what the lookup itself uses (the attribute type former names are read with),
            // and any load forgets the misses. Miss once on another name so this test's own lookups load nothing.
            Assert.Null(RuntimeUtils.ResolveType($"Nowhere.WarmUp{Guid.NewGuid():N}, Prowl.Runtime"));

            Assert.Null(RuntimeUtils.ResolveType(name));
            int afterFirst = searches;
            Assert.True(afterFirst > 0);

            Assert.Null(RuntimeUtils.ResolveType(name));
            Assert.Equal(afterFirst, searches);
        }
        finally
        {
            RuntimeUtils.AssemblySource = previous;
        }
    }

    /// <summary>
    /// A miss may only mean the assembly hadn't loaded yet, which is how the editor starts up, so loading any
    /// assembly forgets the misses.
    /// </summary>
    [Fact]
    public void ResolveType_Miss_IsForgottenWhenAnAssemblyLoads()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        string assemblyName = $"LateLoaded{Guid.NewGuid():N}";
        string name = $"Late, {assemblyName}";
        Assert.Null(RuntimeUtils.ResolveType(name));

        Type late = DefineNamedType(assemblyName, "Late");
        Assert.Same(late, RuntimeUtils.ResolveType(name));
    }

    /// <summary>
    /// The editor narrows the assembly source to the live builds, and a name it missed may be in the new source.
    /// </summary>
    [Fact]
    public void ResolveType_Miss_IsForgottenWhenTheAssemblySourceChanges()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return;

        Type type = DefineNamedType($"Hidden{Guid.NewGuid():N}", "Hidden");
        string name = type.AssemblyQualifiedName!;

        Func<IEnumerable<Assembly>> previous = RuntimeUtils.AssemblySource;
        try
        {
            RuntimeUtils.AssemblySource = () => previous().Where(a => a != type.Assembly);
            Assert.Null(RuntimeUtils.ResolveType(name));

            RuntimeUtils.AssemblySource = previous;
            Assert.Same(type, RuntimeUtils.ResolveType(name));
        }
        finally
        {
            RuntimeUtils.AssemblySource = previous;
        }
    }

    [Fact]
    public void ResolveType_MovedType_ResolvesByItsOldAssembly()
        => Assert.Equal(typeof(MovedProbe), RuntimeUtils.ResolveType($"{typeof(MovedProbe).FullName}, Prowl.Runtime"));

    private static Type DefineNamedType(string assemblyName, string typeName)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule(assemblyName);
        return module.DefineType(typeName, TypeAttributes.Public).CreateType()!;
    }

    private static Type? s_outOfContextType;

    private static Type DefineOutOfContextType()
    {
        // Cached: an assembly name can only be defined once per process.
        if (s_outOfContextType != null)
            return s_outOfContextType;

        AssemblyBuilder asm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Prowl.Runtime.Test.OutOfContext"), AssemblyBuilderAccess.Run);
        ModuleBuilder module = asm.DefineDynamicModule("Main");
        TypeBuilder type = module.DefineType("Prowl.Runtime.Test.OutOfContextAsset", TypeAttributes.Public | TypeAttributes.Class);

        return s_outOfContextType = type.CreateType();
    }
}
