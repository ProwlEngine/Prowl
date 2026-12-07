// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;

using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Prowl.Weaver;

/// <summary>
/// Runs Fody style weavers over an assembly: Prowl.Weaver &lt;assembly&gt; &lt;weaver.dll&gt;... A weaver is a class named ModuleWeaver
/// with an Execute method, and gets the Fody properties it declares. The assembly is rewritten in place.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: Prowl.Weaver <assembly> <weaver.dll>...");
            return 2;
        }

        string target = Path.GetFullPath(args[0]);
        string dir = Path.GetDirectoryName(target)!;
        // The host ships beside the editor, so the engine assemblies are found where it is rather than copied next to the target.
        string engine = AppContext.BaseDirectory;
        string[] references = [.. Directory.EnumerateFiles(dir, "*.dll"), .. Directory.EnumerateFiles(engine, "*.dll"),
            .. Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll")];
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(dir);
        resolver.AddSearchDirectory(engine);

        try
        {
            using ModuleDefinition module = ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(target)),
                new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = true, SymbolReaderProvider = new EmbeddedPortablePdbReaderProvider(), InMemory = true });

            bool failed = false;
            foreach (string path in args.Skip(1).Select(Path.GetFullPath))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                var context = new WeaverContext(Path.GetDirectoryName(path)!);
                Type[] types = [.. context.LoadFromAssemblyPath(path).GetTypes().Where(t => t is { IsAbstract: false, Name: "ModuleWeaver" } && t.GetMethod("Execute", Type.EmptyTypes) != null)];
                if (types.Length == 0) Console.Error.WriteLine($"warning: {name} has no ModuleWeaver class with an Execute method.");

                foreach (Type type in types)
                {
                    void Set(object weaver, string property, object value)
                    {
                        PropertyInfo? p = type.GetProperty(property);
                        if (p?.CanWrite == true && p.PropertyType.IsInstanceOfType(value)) p.SetValue(weaver, value);
                    }

                    object instance = Activator.CreateInstance(type)!;
                    Set(instance, "ModuleDefinition", module);
                    Set(instance, "AssemblyFilePath", target);
                    Set(instance, "Config", new XElement(name.EndsWith(".Fody") ? name[..^5] : name));
                    Set(instance, "References", string.Join(';', references));
                    Set(instance, "ReferenceCopyLocalPaths", new List<string>());
                    Set(instance, "DefineConstants", new List<string>());
                    Set(instance, "ResolveAssembly", new Func<string, AssemblyDefinition?>(n => resolver.Resolve(AssemblyNameReference.Parse(n))));
                    Set(instance, "LogDebug", new Action<string>(_ => { }));
                    Set(instance, "LogInfo", new Action<string>(_ => { }));
                    Set(instance, "LogWarning", new Action<string>(m => Console.Error.WriteLine($"warning: {name}: {m}")));
                    Set(instance, "LogError", new Action<string>(m => { failed = true; Console.Error.WriteLine($"error: {name}: {m}"); }));
                    try { type.GetMethod("Execute", Type.EmptyTypes)!.Invoke(instance, null); }
                    catch (TargetInvocationException ex) { failed = true; Console.Error.WriteLine($"error: {name}: {ex.InnerException?.Message ?? ex.Message}"); }
                }
            }
            if (failed) return 1;

            // Cecil wants a file name to put the embedded symbols under, which only a file stream has.
            string temp = target + ".weaving";
            module.Write(temp, new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider() });
            File.Move(temp, target, overwrite: true);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    // Each weaver loads into a context of its own, resolving what it needs from the host first and then from beside itself.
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
