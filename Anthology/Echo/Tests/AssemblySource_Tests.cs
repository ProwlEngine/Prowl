// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Xunit;

namespace Prowl.Echo.Test
{
    [FormerlySerializedAs("AssemblySourceOldName")]
    public sealed class AssemblySourceRenamed { }

    [CollectionDefinition(nameof(AssemblySource_Tests), DisableParallelization = true)]
    public sealed class AssemblySourceCollection { }

    /// <summary>
    /// A host that reloads code keeps superseded builds loaded, so it narrows the assemblies Echo searches by name.
    /// Every name based lookup must stay inside that set, including the loose and former name fallbacks.
    /// </summary>
    [Collection(nameof(AssemblySource_Tests))]
    public sealed class AssemblySource_Tests : IDisposable
    {
        private static readonly Assembly ThisAssembly = typeof(AssemblySource_Tests).Assembly;
        private readonly Func<IEnumerable<Assembly>> _previous = TypeNameRegistry.AssemblySource;

        public AssemblySource_Tests() => Serializer.ClearCache();

        public void Dispose()
        {
            TypeNameRegistry.AssemblySource = _previous;
            Serializer.ClearCache();
        }

        private static void Exclude(Assembly excluded) =>
            TypeNameRegistry.AssemblySource = () => AppDomain.CurrentDomain.GetAssemblies().Where(a => a != excluded);

        /// <summary>A name whose recorded assembly isn't loaded only falls back to a type in an assembly the source lists.</summary>
        [Fact]
        public void LooseNameLookup_SkipsAssembliesLeftOutOfTheSource()
        {
            string name = $"{typeof(AssemblySourceRenamed).FullName}, Some.Unloaded.Assembly";
            Assert.Equal(typeof(AssemblySourceRenamed), TypeNameRegistry.ResolveFullTypeName(name));

            Serializer.ClearCache();
            Exclude(ThisAssembly);
            Assert.Null(TypeNameRegistry.ResolveFullTypeName(name));
        }

        /// <summary>A former name only binds to a renamed type in an assembly the source lists.</summary>
        [Fact]
        public void FormerNameLookup_SkipsAssembliesLeftOutOfTheSource()
        {
            const string name = "Prowl.Echo.Test.AssemblySourceOldName, Some.Unloaded.Assembly";
            Assert.Equal(typeof(AssemblySourceRenamed), TypeNameRegistry.ResolveFullTypeName(name));

            Serializer.ClearCache();
            Exclude(ThisAssembly);
            Assert.Null(TypeNameRegistry.ResolveFullTypeName(name));
        }
    }
}
