// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Echo;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Well-known platform names used by assembly definitions and plugin platform settings.
/// "Editor" is a virtual platform that only exists while running inside the editor.
/// </summary>
public static class BuildPlatforms
{
    public const string Editor = "Editor";
    public const string Windows = "Windows";
    public const string Linux = "Linux";
    public const string MacOS = "macOS";

    /// <summary>All concrete (non-editor) platforms that a build can target.</summary>
    public static readonly string[] Players = [Windows, Linux, MacOS];

    /// <summary>The platform the editor is running on.</summary>
    public static string Host => OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOS : Linux;

    /// <summary>Every platform an assembly can be assigned to, editor included.</summary>
    public static readonly string[] All = [Editor, Windows, Linux, MacOS];

    /// <summary>Case-insensitive match against a known platform name; returns the canonical name or null.</summary>
    public static string? Normalize(string name)
        => All.FirstOrDefault(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A user assembly definition. Splits user scripts into a separately compiled assembly
/// with its own references and platform constraints. Stored as a Prowl-native (Echo) text
/// file with the <c>.asmdef</c> extension; the file is the source of truth and is edited
/// through the inspector. Assembly definitions are pure compile-time metadata and never ship
/// in a build.
/// </summary>
public sealed class AssemblyDefinition
{
    /// <summary>Output assembly name (also how other asmdefs reference this one).</summary>
    public string Name = "NewAssembly";

    /// <summary>Names of other assembly definitions this assembly depends on.</summary>
    public List<string> References = [];

    /// <summary>
    /// If non-empty, the assembly is only included on exactly these platforms.
    /// Mutually exclusive with <see cref="ExcludePlatforms"/>.
    /// </summary>
    public List<string> IncludePlatforms = [];

    /// <summary>If non-empty, the assembly is included everywhere except these platforms.</summary>
    public List<string> ExcludePlatforms = [];

    public bool AllowUnsafeCode = false;

    /// <summary>
    /// When true (default), the project's default assemblies automatically reference this one,
    /// so loose scripts can use its types without an explicit reference. When false, only
    /// assemblies that list it in <see cref="References"/> can see it.
    /// </summary>
    public bool AutoReferenced = true;

    /// <summary>When true, only the plugins in <see cref="PrecompiledReferences"/> are referenced
    /// (auto-referenced managed plugins are not added automatically).</summary>
    public bool OverrideReferences = false;

    /// <summary>Managed plugin file names (e.g. "MyLibrary.dll") referenced explicitly.
    /// Only consulted when <see cref="OverrideReferences"/> is true.</summary>
    public List<string> PrecompiledReferences = [];

    /// <summary>Scripting define symbols that must all be set for this assembly to be compiled.</summary>
    public List<string> DefineConstraints = [];

    /// <summary>Package names that must all be installed for this assembly to be compiled, as a bridge to an optional package needs.</summary>
    public List<string> Requires = [];

    /// <summary>When true the assembly does not reference the engine assemblies (Prowl.Runtime/Editor).</summary>
    public bool NoEngineReferences = false;

    // ------------------------------------------------------------------
    //  Platform logic
    // ------------------------------------------------------------------

    /// <summary>Whether this assembly is compiled/included for the given platform name.</summary>
    public bool IncludedFor(string platform)
    {
        if (IncludePlatforms.Count > 0)
            return IncludePlatforms.Any(p => p.Equals(platform, StringComparison.OrdinalIgnoreCase));
        if (ExcludePlatforms.Count > 0)
            return !ExcludePlatforms.Any(p => p.Equals(platform, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    /// <summary>Whether every define constraint holds, each a symbol that must be defined or, with a leading !, must not be.</summary>
    public bool ConstraintsMet(IReadOnlySet<string> defines)
    {
        foreach (string raw in DefineConstraints)
        {
            string c = raw.Trim();
            if (c.Length > 0 && (c[0] == '!' ? defines.Contains(c[1..]) : !defines.Contains(c))) return false;
        }
        return true;
    }

    public bool RequiresMet(IReadOnlySet<string> installedPackages) => Requires.All(installedPackages.Contains);

    /// <summary>
    /// True when the assembly is usable in the editor but on no player platform: it should be
    /// available for editor tooling/reflection but must never be shipped in a build.
    /// </summary>
    public bool IsEditorOnly =>
        IncludedFor(BuildPlatforms.Editor) && BuildPlatforms.Players.All(p => !IncludedFor(p));

    // ------------------------------------------------------------------
    //  Serialization (Echo text)
    // ------------------------------------------------------------------

    /// <summary> Serializes this assembly definition to an EchoObject compound for storage in the .asmdef file. </summary>
    public EchoObject ToEcho()
    {
        var echo = EchoObject.NewCompound();
        echo["name"] = new EchoObject(Name);
        echo["references"] = StringList(References);
        echo["includePlatforms"] = StringList(IncludePlatforms);
        echo["excludePlatforms"] = StringList(ExcludePlatforms);
        echo["allowUnsafeCode"] = new EchoObject(AllowUnsafeCode);
        echo["autoReferenced"] = new EchoObject(AutoReferenced);
        echo["overrideReferences"] = new EchoObject(OverrideReferences);
        echo["precompiledReferences"] = StringList(PrecompiledReferences);
        echo["defineConstraints"] = StringList(DefineConstraints);
        echo["requires"] = StringList(Requires);
        echo["noEngineReferences"] = new EchoObject(NoEngineReferences);
        return echo;
    }

    /// <summary> Deserializes an AssemblyDefinition from an EchoObject previously produced by ToEcho(). </summary>
    public static AssemblyDefinition FromEcho(EchoObject echo)
    {
        var def = new AssemblyDefinition();
        if (echo.TryGet("name", out EchoObject? n) && !string.IsNullOrWhiteSpace(n.StringValue))
            def.Name = n.StringValue;
        ReadStringList(echo, "references", def.References);
        ReadStringList(echo, "includePlatforms", def.IncludePlatforms);
        ReadStringList(echo, "excludePlatforms", def.ExcludePlatforms);
        if (echo.TryGet("allowUnsafeCode", out EchoObject? au)) def.AllowUnsafeCode = au.BoolValue;
        if (echo.TryGet("autoReferenced", out EchoObject? ar)) def.AutoReferenced = ar.BoolValue;
        if (echo.TryGet("overrideReferences", out EchoObject? or)) def.OverrideReferences = or.BoolValue;
        ReadStringList(echo, "precompiledReferences", def.PrecompiledReferences);
        ReadStringList(echo, "defineConstraints", def.DefineConstraints);
        ReadStringList(echo, "requires", def.Requires);
        if (echo.TryGet("noEngineReferences", out EchoObject? ne)) def.NoEngineReferences = ne.BoolValue;
        return def;
    }

    /// <summary> Writes this assembly definition to a file at the given path in Echo text format. </summary>
    public void WriteToFile(string path) => File.WriteAllText(path, ToEcho().WriteToString());

    /// <summary> Reads an AssemblyDefinition from a .asmdef file. Returns a default definition with the file name as the assembly name if the file is empty. </summary>
    public static AssemblyDefinition ReadFromFile(string path)
    {
        string text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text))
            return new AssemblyDefinition { Name = Path.GetFileNameWithoutExtension(path) };
        return FromEcho(EchoObject.ReadFromString(text));
    }

    private static EchoObject StringList(List<string> values)
    {
        var list = EchoObject.NewList();
        foreach (string v in values)
            list.ListAdd(new EchoObject(v));
        return list;
    }

    private static void ReadStringList(EchoObject echo, string key, List<string> into)
    {
        into.Clear();
        if (echo.TryGet(key, out EchoObject? tag) && tag.TagType == EchoType.List)
            foreach (EchoObject item in tag.List)
                if (!string.IsNullOrWhiteSpace(item.StringValue))
                    into.Add(item.StringValue);
    }
}
