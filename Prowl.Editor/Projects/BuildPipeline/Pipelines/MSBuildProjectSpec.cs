// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using System.Text;

namespace Prowl.Editor.Build;

/// <summary> A NuGet package reference identified by its package identifier and version. </summary>
public sealed record PackageRef(string Id, string Version);

/// <summary>A reference resolved from a path rather than a package, for engine assemblies.</summary>
public sealed record AssemblyRef(string Name, string HintPath);

/// <summary> An embedded resource identified by its file path and logical name. </summary>
public sealed record EmbeddedResourceRef(string Path, string LogicalName);

/// <summary>
/// The project file a build generates, as data.
/// </summary>
/// <remarks>
/// Generating a csproj is legitimate, because a csproj is a data file and it is what carries
/// <c>PublishAot</c>, <c>PublishTrimmed</c> and the runtime identifiers. Generating program source is
/// not, which is why the player is a compiled project instead.
/// <para>
/// A new platform describes its project by filling this in rather than assembling XML by hand, which is
/// the difference between adding a target and reimplementing the desktop pipeline.
/// </para>
/// </remarks>
public sealed record MSBuildProjectSpec
{
    /// <summary> The SDK to use for the project. Defaults to Microsoft.NET.Sdk. </summary>
    public string Sdk { get; init; } = "Microsoft.NET.Sdk";

    /// <summary> The target framework moniker for the project, for example net8.0. </summary>
    public required string TargetFramework { get; init; }

    /// <summary>
    /// Plural, because several real targets are not one architecture: an Android bundle carries multiple
    /// ABIs and a macOS universal binary is merged from two. One emits the singular property, several
    /// emit the plural one, which is what the SDK expects.
    /// </summary>
    public IReadOnlyList<string> RuntimeIdentifiers { get; init; } = [];

    /// <summary> Additional MSBuild properties to include in the project. </summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// An MSBuild condition for the properties named here, so a property is only set when nothing before it in the
    /// project, such as a Directory.Build.props, has set it already.
    /// </summary>
    public IReadOnlyDictionary<string, string> PropertyConditions { get; init; } = new Dictionary<string, string>();

    /// <summary> Assembly references resolved from file paths rather than packages. </summary>
    public IReadOnlyList<AssemblyRef> References { get; init; } = [];
    /// <summary> NuGet package references to include in the project. </summary>
    public IReadOnlyList<PackageRef> Packages { get; init; } = [];
    /// <summary> Source files to include in compilation. </summary>
    public IReadOnlyList<string> Compile { get; init; } = [];
    /// <summary> Files to embed as resources in the compiled assembly. </summary>
    public IReadOnlyList<EmbeddedResourceRef> EmbeddedResources { get; init; } = [];
    /// <summary> Assemblies to preserve during trimming. </summary>
    public IReadOnlyList<string> TrimmerRootAssemblies { get; init; } = [];

    /// <summary>
    /// Renders the project file. Every group is sorted, so an unchanged build produces an identical file
    /// whatever order the caller collected things in, and every value is escaped.
    /// </summary>
    public string ToXml()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<Project Sdk=\"{Escape(Sdk)}\">");

        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine($"    <TargetFramework>{Escape(TargetFramework)}</TargetFramework>");

        if (RuntimeIdentifiers.Count == 1)
            sb.AppendLine($"    <RuntimeIdentifier>{Escape(RuntimeIdentifiers[0])}</RuntimeIdentifier>");
        else if (RuntimeIdentifiers.Count > 1)
            sb.AppendLine($"    <RuntimeIdentifiers>{Escape(string.Join(';', RuntimeIdentifiers))}</RuntimeIdentifiers>");

        foreach ((string? key, string? value) in Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!IsValidElementName(key))
                throw new InvalidOperationException($"'{key}' is not a usable MSBuild property name.");

            string condition = PropertyConditions.TryGetValue(key, out string? when) ? $" Condition=\"{SecurityElement.Escape(when)}\"" : "";
            sb.AppendLine($"    <{key}{condition}>{Escape(value)}</{key}>");
        }

        sb.AppendLine("  </PropertyGroup>");

        if (References.Count > 0)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (AssemblyRef? reference in References.OrderBy(r => r.Name, StringComparer.Ordinal))
            {
                sb.AppendLine($"    <Reference Include=\"{Escape(reference.Name)}\">");
                sb.AppendLine($"      <HintPath>{Escape(reference.HintPath)}</HintPath>");
                // Private forces a fresh copy from the hint path rather than whatever probing finds.
                sb.AppendLine("      <Private>true</Private>");
                sb.AppendLine("      <SpecificVersion>false</SpecificVersion>");
                sb.AppendLine("    </Reference>");
            }
            sb.AppendLine("  </ItemGroup>");
        }

        if (Packages.Count > 0)
        {
            // The project file sits inside the game project, so a Directory.Packages.props there (or above) turning on
            // central package management applies to it too. Then a Version here is an error (NU1008) and one left out
            // is another (NU1010) for a package that file doesn't list: the version these packages need is an override.
            // Item conditions are read once every property is, so this sees what the imported files set. A repository
            // that turns overrides off (CentralPackageVersionOverrideEnabled=false) gets NU1013 here instead, which
            // names the setting: its central file has to list these packages itself.
            foreach ((string condition, string attribute) in new[] { ("!=", "Version"), ("==", "VersionOverride") })
            {
                sb.AppendLine($"  <ItemGroup Condition=\"'$(ManagePackageVersionsCentrally)' {SecurityElement.Escape(condition)} 'true'\">");
                foreach (PackageRef? package in Packages.OrderBy(p => p.Id, StringComparer.Ordinal))
                    sb.AppendLine($"    <PackageReference Include=\"{Escape(package.Id)}\" {attribute}=\"{Escape(package.Version)}\" />");
                sb.AppendLine("  </ItemGroup>");
            }
        }

        if (TrimmerRootAssemblies.Count > 0)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (string assembly in TrimmerRootAssemblies.OrderBy(a => a, StringComparer.Ordinal))
                sb.AppendLine($"    <TrimmerRootAssembly Include=\"{Escape(assembly)}\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        if (Compile.Count > 0)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (string file in Compile.OrderBy(f => f, StringComparer.Ordinal))
                sb.AppendLine($"    <Compile Include=\"{Escape(file)}\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        if (EmbeddedResources.Count > 0)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (EmbeddedResourceRef? resource in EmbeddedResources.OrderBy(r => r.Path, StringComparer.Ordinal))
            {
                sb.AppendLine($"    <EmbeddedResource Include=\"{Escape(resource.Path)}\">");
                sb.AppendLine($"      <LogicalName>{Escape(resource.LogicalName)}</LogicalName>");
                sb.AppendLine("    </EmbeddedResource>");
            }
            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>
    /// XML escaping plus MSBuild's own. MSBuild reads <c>%xx</c> as an escape and <c>$(...)</c> as a
    /// property reference, so a project under a folder named "100%Done" resolves to a path that does not
    /// exist unless the percent is escaped as its own code. Semicolons are left alone deliberately: they
    /// separate the values in <c>DefineConstants</c> and <c>RuntimeIdentifiers</c>.
    /// </summary>
    private static string Escape(string value)
    {
        string escaped = value
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("$", "%24", StringComparison.Ordinal);

        return SecurityElement.Escape(escaped) ?? escaped;
    }

    // A property name reaches the XML as a tag, so it has to be a name XML accepts.
    private static bool IsValidElementName(string name)
        => name.Length > 0
            && (char.IsLetter(name[0]) || name[0] == '_')
            && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.');
}
