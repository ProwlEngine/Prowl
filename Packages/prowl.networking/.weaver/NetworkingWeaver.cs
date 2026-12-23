using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Prowl.Ember.Weavers;

namespace Prowl.Networking.Codegen
{
    public enum DiagnosticType
    {
        Error,
        Warning
    }

    public sealed class DiagnosticMessage
    {
        public DiagnosticType DiagnosticType;
        public string MessageData;
        public string File;
        public int Line;
        public int Column;
    }

    /// <summary>What the weaver knows about the assembly it rewrites.</summary>
    public sealed class CompiledAssembly
    {
        public string Name;
        public string ProjectRoot;
        public IReadOnlyList<string> References;
        public IReadOnlyCollection<string> Defines;
        public bool IsEditor;
    }

    /// <summary>Generates RPC senders and receivers, synced module setup and serializers for networked code.</summary>
    [Weaver]
    public sealed class NetworkingWeaver : IWeaver
    {
        const string RuntimeAssembly = "Prowl.Networking";

        public void Execute(WeaveContext context)
        {
            var target = context.Target;

            // Only assemblies compiled against the networking package, or the package itself, are networked code.
            if (target.AssemblyName != RuntimeAssembly &&
                !target.References.Any(r => Path.GetFileNameWithoutExtension(r).Equals(RuntimeAssembly, StringComparison.OrdinalIgnoreCase)))
                return;

            var compiled = new CompiledAssembly
            {
                Name = target.AssemblyName,
                ProjectRoot = target.ProjectRoot,
                References = target.References,
                Defines = target.Defines,
                IsEditor = target.IsEditor
            };

            AssemblyDefinition assembly = context.Module.Assembly;
            var messages = new PostProcessor().Process(compiled, assembly);

            foreach (var message in messages)
            {
                bool error = message.DiagnosticType == DiagnosticType.Error;
                context.Report(message.File == null
                    ? new WeaveDiagnostic(error, message.MessageData)
                    : new WeaveDiagnostic(error, message.MessageData, message.File, message.Line, message.Column));
            }
        }
    }
}
