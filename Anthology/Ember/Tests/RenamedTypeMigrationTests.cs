using System;
using System.Reflection;

using Xunit;

namespace Prowl.Ember.Tests;

/// <summary>
/// Migration of a type whose name changed between builds, which <see cref="ReloadOptions.RenamedTypes"/> maps
/// to its new name.
/// </summary>
[Trait("Category", "Build")]
public class RenamedTypeMigrationTests : MigrationTestBase
{
    private const string Holder =
        "public static class H { public static object Value; public static object Again; public static object Inner; " +
        "public static void Setup() { var v = new Old { Id = 7 }; Value = v; Again = v; Inner = new Old.Part { X = 3 }; } }";

    private const string HolderV2 =
        "public static class H { public static object Value; public static object Again; public static object Inner; public static void Setup() { } }";

    private const string OldV1 = "public class Old { public int Id; public class Part { public int X; } } ";
    private const string NewV2 = "public class New { public int Id; public int Extra; public class Part { public int X; } } ";

    /// <summary>Maps the type named Old to the one named New, as an engine would through its own rename attribute.</summary>
    private static Type? OldIsNew(Type previous, Assembly target) => previous.FullName == "Old" ? target.GetType("New") : null;

    /// <summary>A mapped type carries its field values over, and every reference to an instance still shares it.</summary>
    [Fact]
    public void Migrate_RenamedType_CarriesOverWithStateAndIdentity()
    {
        Assembly v1 = Compile(OldV1 + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(NewV2 + HolderV2);
        Migrate(v1, v2, options => options.RenamedTypes = OldIsNew);

        Type h = v2.GetType("H")!;
        object value = h.GetField("Value")!.GetValue(null)!;
        Assert.Same(v2.GetType("New"), value.GetType());
        Assert.Equal(7, value.GetType().GetField("Id")!.GetValue(value));
        Assert.Same(value, h.GetField("Again")!.GetValue(null));
        Assert.Contains(Report.Diagnostics, d => d.Code == ReloadCode.TypeRenamed && d.Subject == "Old");
    }

    /// <summary>A type nested in a mapped type carries over under its own name, with no resolver answer of its own.</summary>
    [Fact]
    public void Migrate_RenamedType_CarriesOverItsNestedTypes()
    {
        Assembly v1 = Compile(OldV1 + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(NewV2 + HolderV2);
        Migrate(v1, v2, options => options.RenamedTypes = OldIsNew);

        object inner = v2.GetType("H")!.GetField("Inner")!.GetValue(null)!;
        Assert.Same(v2.GetType("New+Part"), inner.GetType());
        Assert.Equal(3, inner.GetType().GetField("X")!.GetValue(inner));
    }

    /// <summary>With no resolver a renamed type is removed, and references to it and its nested types become null.</summary>
    [Fact]
    public void Migrate_RenamedTypeWithoutResolver_IsRemoved()
    {
        Assembly v1 = Compile(OldV1 + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(NewV2 + HolderV2);
        Migrate(v1, v2);

        Type h = v2.GetType("H")!;
        Assert.Null(h.GetField("Value")!.GetValue(null));
        Assert.Null(h.GetField("Inner")!.GetValue(null));
        Assert.Contains(Report.Diagnostics, d => d.Code == ReloadCode.TypeRemoved);
    }

    /// <summary>A resolver answer from outside the replacement assembly is rejected, and the type is removed.</summary>
    [Fact]
    public void Migrate_ResolverAnswerOutsideReplacement_IsRejected()
    {
        Assembly v1 = Compile(OldV1 + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(NewV2 + HolderV2);
        Migrate(v1, v2, options => options.RenamedTypes = (previous, _) => previous.FullName == "Old" ? typeof(string) : null);

        Assert.Null(v2.GetType("H")!.GetField("Value")!.GetValue(null));
        Assert.Contains(Report.Diagnostics, d => d.Code == ReloadCode.TypeSubstitutionRejected && d.Subject == "Old");
    }

    /// <summary>
    /// A resolver that throws leaves the type removed, reported once for the throw and once for the removal,
    /// without failing the reload.
    /// </summary>
    [Fact]
    public void Migrate_ResolverThrows_TypeIsRemoved()
    {
        Assembly v1 = Compile(OldV1 + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(NewV2 + HolderV2);
        Migrate(v1, v2, options => options.RenamedTypes = (_, _) => throw new InvalidOperationException("boom"));

        Assert.Null(v2.GetType("H")!.GetField("Value")!.GetValue(null));
        Assert.True(Report.Succeeded);
        Assert.Single(Report.Diagnostics, d => d.Code == ReloadCode.RenamedTypesThrew && d.Subject == "Old");
        Assert.Single(Report.Diagnostics, d => d.Code == ReloadCode.TypeRemoved && d.Subject == "Old");
    }

    /// <summary>A nested type renamed inside a declaring type that kept its name is mapped by the resolver.</summary>
    [Fact]
    public void Migrate_RenamedNestedTypeInKeptDeclaringType_CarriesOver()
    {
        Assembly v1 = Compile(
            "public class Box { public class Old { public int Id; } } " +
            "public static class H { public static object Value; public static void Setup() { Value = new Box.Old { Id = 4 }; } }");
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile(
            "public class Box { public class New { public int Id; } } " +
            "public static class H { public static object Value; public static void Setup() { } }");
        Migrate(v1, v2, options => options.RenamedTypes =
            (previous, target) => previous.FullName == "Box+Old" ? target.GetType("Box+New") : null);

        object value = v2.GetType("H")!.GetField("Value")!.GetValue(null)!;
        Assert.Same(v2.GetType("Box+New"), value.GetType());
        Assert.Equal(4, value.GetType().GetField("Id")!.GetValue(value));
    }

    /// <summary>
    /// An answer the previous build already had under its own name is rejected, so a removed type's instances are
    /// never merged into an unrelated type that survived.
    /// </summary>
    [Fact]
    public void Migrate_ResolverAnswerThatAlreadyExisted_IsRejected()
    {
        Assembly v1 = Compile(OldV1 + "public class New { public int Id; } " + Holder);
        v1.GetType("H")!.GetMethod("Setup")!.Invoke(null, null);

        Assembly v2 = Compile("public class New { public int Id; } " + HolderV2);
        Migrate(v1, v2, options => options.RenamedTypes = OldIsNew);

        Assert.Null(v2.GetType("H")!.GetField("Value")!.GetValue(null));
        Assert.Contains(Report.Diagnostics, d => d.Code == ReloadCode.TypeSubstitutionRejected && d.Subject == "Old");
        Assert.DoesNotContain(Report.Diagnostics, d => d.Code == ReloadCode.TypeRenamed);
    }
}
