// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Prowl.Ember.Weavers;

/// <summary>What a weave produced: the rewritten assembly, or the original when any weaver reported an error.</summary>
public sealed record WeaveResult(byte[] Image, IReadOnlyList<WeaveDiagnostic> Diagnostics)
{
    public bool Success => !Diagnostics.Any(d => d.IsError);
}

/// <summary>Runs weavers over a compiled assembly, in <see cref="WeaverAttribute.Order"/>, stopping at the first that fails.</summary>
public static class WeavePipeline
{
    public static WeaveResult Run(byte[] image, WeaveTarget target, IEnumerable<IWeaver> weavers)
    {
        using var state = new WeaveState(image, target);
        foreach (IWeaver weaver in Ordered(weavers))
        {
            string name = weaver.GetType().FullName ?? weaver.GetType().Name;
            try { weaver.Execute(new WeaveContext(state, name)); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                state.Diagnostics.Add(new WeaveDiagnostic(true, $"{name} failed: {Describe(ex)}"));
            }
            if (state.Diagnostics.Any(d => d.IsError)) return new WeaveResult(image, state.Diagnostics);
        }

        try { return new WeaveResult(state.Finish(), state.Diagnostics); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            state.Diagnostics.Add(new WeaveDiagnostic(true, $"The woven assembly could not be written: {ex.Message}"));
            return new WeaveResult(image, state.Diagnostics);
        }
    }

    /// <summary>Every file the weavers read besides the assembly. A weaver that fails here weaves anyway and reports then.</summary>
    public static IReadOnlyList<string> Inputs(WeaveTarget target, IEnumerable<IWeaver> weavers)
    {
        var inputs = new List<string>();
        foreach (IWeaver weaver in Ordered(weavers))
        {
            try { inputs.AddRange(weaver.Inputs(target)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        return inputs;
    }

    /// <summary>What was thrown and the frame it was thrown from, on one line.</summary>
    private static string Describe(Exception ex)
    {
        if (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
        string? frame = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return frame == null ? $"{ex.GetType().Name}: {ex.Message}" : $"{ex.GetType().Name}: {ex.Message} {frame}";
    }

    private static IEnumerable<IWeaver> Ordered(IEnumerable<IWeaver> weavers)
        => weavers.OrderBy(w => w.GetType().GetCustomAttribute<WeaverAttribute>()?.Order ?? 0);
}

// The assembly as bytes, a module or a file, whichever the last weaver used; the others are made from it on demand.
internal sealed class WeaveState(byte[] image, WeaveTarget target) : IDisposable
{
    public readonly WeaveTarget Target = target;
    public readonly List<WeaveDiagnostic> Diagnostics = [];

    private byte[] _image = image;
    private ModuleDefinition? _module;
    private ReferenceResolver? _resolver;
    private string? _work;
    private bool _fileIsCurrent;

    public string WorkFolder
    {
        get
        {
            if (_work == null)
            {
                _work = Path.Combine(Path.GetTempPath(), "prowl-weave-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_work);
            }
            return _work;
        }
    }

    private string FilePath => Path.Combine(WorkFolder, Target.AssemblyName + ".dll");

    public ModuleDefinition Module
    {
        get
        {
            TakeFile();
            if (_module == null)
            {
                _resolver ??= new ReferenceResolver(Target.References);
                _module = ModuleDefinition.ReadModule(new MemoryStream(_image), new ReaderParameters
                {
                    AssemblyResolver = _resolver,
                    ReadSymbols = true,
                    SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false),
                });
                _resolver.Self = _module.Assembly;
            }
            return _module;
        }
    }

    public string AssemblyPath
    {
        get
        {
            TakeModule();
            if (!_fileIsCurrent)
            {
                File.WriteAllBytes(FilePath, _image);
                _fileIsCurrent = true;
            }
            return FilePath;
        }
    }

    public byte[] Finish()
    {
        TakeModule();
        TakeFile();
        return _image;
    }

    private void TakeModule()
    {
        if (_module == null) return;
        // Cecil's embedded PDB writer needs a file name, so the module goes out through the file.
        _module.Write(FilePath, _module.HasSymbols
            ? new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider() }
            : new WriterParameters());
        _module.Dispose();
        _module = null;
        _image = File.ReadAllBytes(FilePath);
        _fileIsCurrent = true;
    }

    private void TakeFile()
    {
        if (!_fileIsCurrent) return;
        _image = File.ReadAllBytes(FilePath);
        _fileIsCurrent = false;
    }

    public void Dispose()
    {
        _module?.Dispose();
        _resolver?.Dispose();
        if (_work == null) return;
        // Files copied from a read-only package keep that flag, which stops Windows deleting them.
        try
        {
            foreach (string file in Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

// Resolves from the compile's own references, by file name, then by assembly name, so weavers see what the compiler saw.
internal sealed class ReferenceResolver : BaseAssemblyResolver
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssemblyDefinition> _read = new(StringComparer.OrdinalIgnoreCase);

    public ReferenceResolver(IEnumerable<string> references)
    {
        foreach (string path in references)
            _paths.TryAdd(Path.GetFileNameWithoutExtension(path), path);
    }

    /// <summary>The assembly being woven, which references to its own name resolve to.</summary>
    public AssemblyDefinition? Self { get; set; }

    public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        if (Self != null && Self.Name.Name.Equals(name.Name, StringComparison.OrdinalIgnoreCase)) return Self;
        if (_read.TryGetValue(name.Name, out AssemblyDefinition? known)) return known;
        string? path = _paths.GetValueOrDefault(name.Name)
            ?? _paths.Values.FirstOrDefault(p => NameOf(p).Equals(name.Name, StringComparison.OrdinalIgnoreCase));
        if (path == null) return base.Resolve(name, parameters);
        return _read[name.Name] = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
    }

    private static string NameOf(string file)
    {
        try { return AssemblyName.GetAssemblyName(file).Name ?? Path.GetFileNameWithoutExtension(file); }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Path.GetFileNameWithoutExtension(file);
        }
    }

    protected override void Dispose(bool disposing)
    {
        foreach (AssemblyDefinition assembly in _read.Values) assembly.Dispose();
        _read.Clear();
        base.Dispose(disposing);
    }
}
