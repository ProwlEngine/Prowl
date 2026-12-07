// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;

using Fody;

using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Prowl.FodyWeaver;

/// <summary>Runs Fody weavers over an assembly as Fody's MSBuild task does, without MSBuild. See <see cref="Usage"/>.</summary>
public static class Program
{
    private const string Usage = "Usage: Prowl.FodyWeaver <assembly> [--config FodyWeavers.xml]... [--project dir] [--solution dir] [--define name]... <weaver.dll>...";

    private sealed class Options
    {
        public string Target = "";
        public readonly List<string> Configs = [];
        public readonly List<string> Defines = [];
        public readonly List<string> Weavers = [];
        public string? ProjectDirectory;
        public string? SolutionDirectory;
    }

    public static int Main(string[] args)
    {
        if (Parse(args) is not { } options)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        try { return Weave(options); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static Options? Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            bool hasValue = i + 1 < args.Length;
            switch (arg)
            {
                case "--config" when hasValue: options.Configs.Add(Path.GetFullPath(args[++i])); break;
                case "--define" when hasValue: options.Defines.Add(args[++i]); break;
                case "--project" when hasValue: options.ProjectDirectory = Path.GetFullPath(args[++i]); break;
                case "--solution" when hasValue: options.SolutionDirectory = Path.GetFullPath(args[++i]); break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal)) return null;
                    if (options.Target.Length == 0) options.Target = Path.GetFullPath(arg);
                    else options.Weavers.Add(Path.GetFullPath(arg));
                    break;
            }
        }
        return options.Target.Length == 0 || options.Weavers.Count == 0 ? null : options;
    }

    /// <summary>The name FodyWeavers.xml knows a weaver by: its assembly name without ".Fody".</summary>
    private static string WeaverName(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return name.EndsWith(".Fody", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
    }

    private static int Weave(Options options)
    {
        bool failed = false;
        void Error(string message)
        {
            failed = true;
            Console.Error.WriteLine($"error: {message}");
        }

        List<(string Path, XElement Config)> plan = Plan(options, Error);
        if (failed) return 1;
        if (plan.Count == 0) return 0;

        string target = options.Target;
        string dir = Path.GetDirectoryName(target)!;
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string references = string.Join(';', Directory.EnumerateFiles(dir, "*.dll").Concat(Directory.EnumerateFiles(runtime, "*.dll")));
        using var resolver = new Resolver();
        resolver.AddSearchDirectory(dir);
        resolver.AddSearchDirectory(runtime);
        AssemblyDefinition? Resolve(string name) => resolver.Resolve(AssemblyNameReference.Parse(name));

        using ModuleDefinition module = ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(target)),
            new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = true, SymbolReaderProvider = new EmbeddedPortablePdbReaderProvider(), InMemory = true });

        var weavers = new List<(string Name, object Instance)>();
        foreach ((string path, XElement config) in plan)
        {
            string name = config.Name.LocalName;
            Type? type;
            try
            {
                type = new WeaverContext(Path.GetDirectoryName(path)!).LoadFromAssemblyPath(path).GetTypes()
                    .FirstOrDefault(t => t is { IsAbstract: false, Name: "ModuleWeaver" });
            }
            catch (ReflectionTypeLoadException ex)
            {
                Error($"{name}: {ex.LoaderExceptions.FirstOrDefault(e => e != null)?.Message ?? ex.Message}");
                continue;
            }
            if (type == null)
            {
                Console.Error.WriteLine($"warning: {name} has no ModuleWeaver class.");
                continue;
            }

            object instance = Activator.CreateInstance(type)!;
            if (instance is BaseModuleWeaver fody)
            {
                fody.ModuleDefinition = module;
                fody.AssemblyFilePath = target;
                fody.ProjectDirectoryPath = options.ProjectDirectory ?? dir;
                fody.ProjectFilePath = "";
                fody.SolutionDirectoryPath = options.SolutionDirectory ?? fody.ProjectDirectoryPath;
                fody.AddinDirectoryPath = Path.GetDirectoryName(path)!;
                fody.References = references;
                fody.ReferenceCopyLocalPaths = [];
                fody.RuntimeCopyLocalPaths = [];
                fody.DefineConstants = [.. options.Defines];
                fody.Config = config;
                fody.AssemblyResolver = resolver;
                fody.ResolveAssembly = Resolve;
                fody.LogDebug = _ => { };
                fody.LogInfo = _ => { };
                fody.LogMessage = (_, _) => { };
                fody.LogWarning = m => Console.Error.WriteLine($"warning: {name}: {m}");
                fody.LogWarningPoint = (m, point) => Console.Error.WriteLine($"warning: {name}: {At(point)}{m}");
                fody.LogError = m => Error($"{name}: {m}");
                fody.LogErrorPoint = (m, point) => Error($"{name}: {At(point)}{m}");
            }
            else SetDeclared(type, instance, module, target, config, references, options.Defines, resolver, name, Error);
            weavers.Add((name, instance));
        }
        if (failed) return 1;

        // As Fody does: one type cache over what every weaver scans, then each weaver in turn, then their after-steps.
        BaseModuleWeaver[] fodyWeavers = [.. weavers.Select(w => w.Instance).OfType<BaseModuleWeaver>()];
        if (fodyWeavers.Length > 0)
        {
            var types = new TypeCache(Resolve);
            types.BuildAssembliesToScan(fodyWeavers);
            foreach (BaseModuleWeaver fody in fodyWeavers)
            {
                fody.FindType = types.FindType;
                fody.TryFindType = types.TryFindType;
                fody.TypeSystem = new Fody.TypeSystem(types.FindType, module);
            }
        }

        foreach ((string name, object instance) in weavers)
        {
            Run(name, instance, "Execute", Error);
            if (failed) return 1;
        }
        foreach ((string name, object instance) in weavers)
            Run(name, instance, "AfterWeaving", Error);
        if (failed) return 1;

        foreach ((string name, object instance) in weavers)
        {
            if (instance is not BaseModuleWeaver { ShouldCleanReference: true }) continue;
            AssemblyNameReference? reference = module.AssemblyReferences.FirstOrDefault(r => r.Name == name);
            if (reference != null) module.AssemblyReferences.Remove(reference);
        }

        // Cecil wants a file name to put the embedded symbols under, which only a file stream has.
        string temp = target + ".weaving";
        module.Write(temp, new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider() });
        File.Move(temp, target, overwrite: true);
        return 0;
    }

    // Fody reads FodyWeavers.xml from the solution folder and then the project folder, where an element replaces the one of the
    // same name. Without any, every weaver runs, as Fody does when it writes the file for a project that has none.
    private static List<(string Path, XElement Config)> Plan(Options options, Action<string> error)
    {
        var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in options.Weavers) available.TryAdd(WeaverName(path), path);

        string[] configs = [.. options.Configs.Where(File.Exists)];
        if (configs.Length == 0) return [.. available.Select(w => (w.Value, new XElement(w.Key)))];

        var elements = new List<XElement>();
        foreach (string file in configs)
        {
            foreach (XElement element in XDocument.Load(file).Root?.Elements() ?? [])
            {
                int at = elements.FindIndex(e => e.Name.LocalName.Equals(element.Name.LocalName, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) elements[at] = element;
                else elements.Add(element);
            }
        }

        var plan = new List<(string, XElement)>();
        foreach (XElement element in elements)
        {
            if (available.Remove(element.Name.LocalName, out string? path)) plan.Add((path, element));
            else error($"FodyWeavers.xml lists {element.Name.LocalName}, but no installed package has the {element.Name.LocalName}.Fody weaver.");
        }
        foreach (string name in available.Keys)
            Console.Error.WriteLine($"warning: {name} is installed but not listed in FodyWeavers.xml, so it does not run.");
        return plan;
    }

    private static void Run(string name, object instance, string step, Action<string> error)
    {
        try
        {
            if (instance is BaseModuleWeaver fody)
            {
                if (step == "Execute") fody.Execute();
                else fody.AfterWeaving();
                return;
            }
            instance.GetType().GetMethod(step, Type.EmptyTypes)?.Invoke(instance, null);
        }
        catch (Exception ex)
        {
            Exception inner = ex is TargetInvocationException { InnerException: { } cause } ? cause : ex;
            error(inner is WeavingException { SequencePoint: { } point } ? $"{name}: {At(point)}{inner.Message}" : $"{name}: {inner.Message}");
        }
    }

    private static string At(SequencePoint? point) => point == null ? "" : $"{point.Document.Url}({point.StartLine},{point.StartColumn}): ";

    // A ModuleWeaver that does not derive from BaseModuleWeaver gets the Fody properties it declares.
    private static void SetDeclared(Type type, object weaver, ModuleDefinition module, string target, XElement config, string references,
        List<string> defines, IAssemblyResolver resolver, string name, Action<string> error)
    {
        void Set(string property, object value)
        {
            PropertyInfo? p = type.GetProperty(property);
            if (p?.CanWrite == true && p.PropertyType.IsInstanceOfType(value)) p.SetValue(weaver, value);
        }

        Set("ModuleDefinition", module);
        Set("AssemblyFilePath", target);
        Set("Config", config);
        Set("References", references);
        Set("ReferenceCopyLocalPaths", new List<string>());
        Set("DefineConstants", new List<string>(defines));
        Set("AssemblyResolver", resolver);
        Set("ResolveAssembly", new Func<string, AssemblyDefinition?>(n => resolver.Resolve(AssemblyNameReference.Parse(n))));
        Set("LogDebug", new Action<string>(_ => { }));
        Set("LogInfo", new Action<string>(_ => { }));
        Set("LogWarning", new Action<string>(m => Console.Error.WriteLine($"warning: {name}: {m}")));
        Set("LogError", new Action<string>(m => error($"{name}: {m}")));
    }

    // An assembly that can't be found is null, as with Fody's resolver, so scanning a facade skips the types it forwards elsewhere.
    private sealed class Resolver : DefaultAssemblyResolver
    {
        public override AssemblyDefinition? Resolve(AssemblyNameReference name)
        {
            try { return base.Resolve(name); }
            catch (AssemblyResolutionException) { return null; }
        }
    }

    // Each weaver loads into a context of its own, resolving what it needs from the host first (so FodyHelpers and Cecil are
    // the host's, and BaseModuleWeaver is one type) and then from beside itself.
    private sealed class WeaverContext(string directory) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            try { return Default.LoadFromAssemblyName(name); }
            catch (Exception) when (name.Name != null) { }
            string beside = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(beside) ? LoadFromAssemblyPath(beside) : null;
        }
    }
}
