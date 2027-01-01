// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Utils;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

public class EditorUtilsTests
{
    public class FormatFileSizeTests
    {
        [Theory]
        [InlineData(-5L, "0 B")]
        [InlineData(0L, "0 B")]
        [InlineData(1023L, "1023 B")]
        [InlineData(1024L, "1.0 KB")]
        [InlineData(13107L, "12.8 KB")]
        [InlineData(1024L * 1024 - 1, "1.0 MB")]
        [InlineData(1024L * 1024, "1.0 MB")]
        [InlineData(5L * 1024 * 1024 * 1024 / 2, "2.5 GB")]
        [InlineData(3L * 1024 * 1024 * 1024 * 1024, "3.0 TB")]
        [InlineData(2048L * 1024 * 1024 * 1024 * 1024, "2048.0 TB")]
        public void PicksTheLargestFittingUnit(long bytes, string expected)
        {
            System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            try
            {
                Assert.Equal(expected, EditorUtils.FormatFileSize(bytes));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }
    }

    /// <summary>
    /// Guards every place a name the user typed becomes a folder or a file: creating a project,
    /// renaming an asset, naming a build folder or a macOS bundle, and keying the variant cache.
    /// </summary>
    public class SafeFileNameTests
    {
        [Theory]
        [InlineData("MyGame", "MyGame")]
        [InlineData("My Game 2", "My Game 2")]
        [InlineData("  padded  ", "padded")]
        public void OrdinaryNames_PassThrough(string input, string expected)
            => Assert.Equal(expected, EditorUtils.SafeFileName(input, "fallback"));

        // A separator is the dangerous one: Path.Combine would put the result somewhere else.
        [Theory]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        [InlineData("a:b")]
        [InlineData("a*b?")]
        [InlineData("a\"b<c>d|e")]
        public void SeparatorsAndReservedCharacters_AreReplaced(string input)
        {
            string safe = EditorUtils.SafeFileName(input, "fallback");

            Assert.DoesNotContain(Path.GetInvalidFileNameChars(), safe.Contains);
            Assert.Equal(safe, Path.GetFileName(safe));
        }

        // These survive the character filter and still walk up a directory, which is the whole reason
        // dropping invalid characters is not enough on its own.
        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("...")]
        [InlineData("")]
        [InlineData("   ")]
        public void TraversalAndEmptyNames_BecomeTheFallback(string input)
            => Assert.Equal("fallback", EditorUtils.SafeFileName(input, "fallback"));

        [Fact]
        public void ALeadingDot_IsKeptWhenTheRestIsRealName()
            => Assert.Equal(".gitignore", EditorUtils.SafeFileName(".gitignore", "fallback"));
    }
    /// <summary>The registry scan only looks at <see cref="EditorUtils.GetEngineTypes"/>, so it must not drop any type the scan could register.</summary>
    public class GetEngineTypesTests
    {
        private static readonly HashSet<Assembly> s_engine = [typeof(Game).Assembly, typeof(EditorUtils).Assembly];

        [Fact]
        public void IncludesEngineAndAssembliesBuiltAgainstIt()
        {
            HashSet<Type> types = [.. EditorUtils.GetEngineTypes()];

            Assert.Contains(typeof(Game), types);
            Assert.Contains(typeof(EditorUtils), types);
            Assert.Contains(typeof(GetEngineTypesTests), types); // This test assembly references the editor
        }

        [Fact]
        public void SkipsLibrariesThatDoNotReferenceTheEngine()
        {
            Assert.DoesNotContain(typeof(Prowl.Vector.Float2), EditorUtils.GetEngineTypes());
        }

        // Every type left out could not have been registered: it does not derive from an engine type, and neither it
        // nor any method the scan looks at is marked with an engine attribute.
        [Fact]
        public void SkippedTypes_HaveNothingTheRegistryScanCouldRegister()
        {
            // So the libraries the editor loads as it runs, such as Silk.NET, are checked too.
            LoadReferences(typeof(EditorUtils).Assembly, []);

            HashSet<Type> engineTypes = [.. EditorUtils.GetEngineTypes()];
            const BindingFlags MethodFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            List<string> missed = [];
            foreach (Type type in EditorUtils.GetAllTypes())
            {
                if (engineTypes.Contains(type)) continue;
                if (UsesEngine(type) || type.GetInterfaces().Any(UsesEngine) || HasEngineAttribute(type.GetCustomAttributesData()))
                    missed.Add(type.FullName ?? type.Name);
                else if (type.GetMethods(MethodFlags).Any(m => HasEngineAttribute(m.GetCustomAttributesData())))
                    missed.Add(type.FullName ?? type.Name);
            }

            Assert.Empty(missed);
            Assert.Contains(EditorUtils.GetAllTypes(), t => t.Assembly.GetName().Name == "Silk.NET.Vulkan"); // The check covered them
        }

        private static void LoadReferences(Assembly assembly, HashSet<string> seen)
        {
            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name == null || !seen.Add(reference.Name)) continue;
                try { LoadReferences(Assembly.Load(reference), seen); }
                catch (Exception) { } // Optional dependencies that are not shipped
            }
        }

        private static bool HasEngineAttribute(IList<CustomAttributeData> attributes)
            => attributes.Any(a => UsesEngine(a.AttributeType));

        private static bool UsesEngine(Type type)
        {
            for (Type? t = type; t != null; t = t.BaseType)
                if (s_engine.Contains(t.Assembly) || (t.IsGenericType && t.GetGenericArguments().Any(a => !a.IsGenericParameter && s_engine.Contains(a.Assembly))))
                    return true;
            return false;
        }
    }
}
