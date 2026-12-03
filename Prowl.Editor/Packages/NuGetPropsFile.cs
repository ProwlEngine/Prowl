// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

/// <summary>A NuGet package reference declared in the project's Directory.Build.props.</summary>
/// <param name="Id">The package id as written.</param>
/// <param name="Version">The version as written, empty when none is given (central package management).</param>
/// <param name="EditorOnly">True when it sits in the editor only group, so player builds never get it.</param>
public readonly record struct NuGetReference(string Id, string Version, bool EditorOnly);

/// <summary>Where a project's NuGet versions are set.</summary>
public enum NuGetVersioning
{
    /// <summary>On each reference, in Directory.Build.props.</summary>
    PerReference,

    /// <summary>Centrally, in the project's own Directory.Packages.props; references carry none.</summary>
    Central,

    /// <summary>Centrally, by a file above the project, which isn't the project's to change.</summary>
    CentralElsewhere,
}

/// <summary>How a project versions its NuGet packages, as read at one time.</summary>
/// <param name="Versioning">Per reference, or centrally in the project or above it.</param>
/// <param name="CentralFile">
/// The Directory.Packages.props that sets the versions, the project's own or the one above it that MSBuild imports;
/// null when none is there, or versions are set per reference.
/// </param>
/// <param name="Versions">What that file sets, by package id in any case.</param>
public sealed record NuGetVersionInfo(NuGetVersioning Versioning, string? CentralFile, IReadOnlyDictionary<string, string> Versions)
{
    public static readonly NuGetVersionInfo PerReference = new(NuGetVersioning.PerReference, null, new Dictionary<string, string>());

    public string? VersionOf(string id) => Versions.TryGetValue(id, out string? version) ? version : null;
}

/// <summary>
/// Reads and edits the <c>PackageReference</c> items of the project's <c>Directory.Build.props</c>, the file MSBuild
/// imports into every generated script project and the player build, and under central package management the
/// <c>PackageVersion</c> items of its <c>Directory.Packages.props</c>. Only the elements being changed are touched: the
/// user's comments, formatting and other MSBuild stay exactly as they were.
/// </summary>
public static class NuGetPropsFile
{
    /// <summary>The file a project's central package versions are kept in, beside its Directory.Build.props.</summary>
    public const string CentralFileName = "Directory.Packages.props";

    private const string CentralTemplate = "<Project>\n  <PropertyGroup>\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n</Project>\n";
    /// <summary>The condition of the template's editor only group, scoping it to the <c>*.Editor</c> assembly.</summary>
    public const string EditorOnlyCondition = "$(MSBuildProjectName.EndsWith('.Editor'))";

    // Groups this class creates carry the label, so it knows which empty groups are its own to remove.
    private const string ManagedLabel = "Prowl Package Manager";

    public static IReadOnlyList<NuGetReference> Read(string propsPath)
    {
        if (!File.Exists(propsPath)) return [];
        XDocument doc = Load(propsPath);
        return [.. References(doc).Select(e => ToReference(e))];
    }

    public static NuGetReference? Find(string propsPath, string id)
        => Read(propsPath).Cast<NuGetReference?>().FirstOrDefault(r => r!.Value.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Adds the package, or changes the version and group of the reference already there. A file that does not exist
    /// yet is created from <paramref name="template"/>. Returns false when the files already say exactly this.
    /// </summary>
    /// <remarks>
    /// Under central package management a reference carries no version: the version goes in the project's
    /// Directory.Packages.props instead, changing one already there to the version asked for, which
    /// <paramref name="note"/> hears of.
    /// </remarks>
    public static bool Upsert(string propsPath, string id, string version, bool editorOnly, string template, Action<string>? note = null)
    {
        if (!IsValidId(id)) throw new PackageException($"'{id}' is not a valid NuGet package id.");

        NuGetVersioning versioning = VersioningOf(propsPath);
        bool central = versioning != NuGetVersioning.PerReference;

        bool exists = File.Exists(propsPath);
        XDocument doc = exists ? Load(propsPath) : XDocument.Parse(template, LoadOptions.PreserveWhitespace);
        string newLine = exists ? NewLineOf(File.ReadAllText(propsPath)) : NewLineOf(template);
        XElement root = doc.Root ?? throw new InvalidDataException($"'{propsPath}' has no root element.");
        XElement? existing = References(doc).FirstOrDefault(e => IdOf(e).Equals(id, StringComparison.OrdinalIgnoreCase));

        // A version set above the project isn't the project's to change; a reference at the version it has there is,
        // and so is one carrying its own (a VersionOverride), which the project set.
        bool ownsVersion = existing != null && ToReference(existing).Version.Length > 0;
        // Taken as the central file sets it, a version is never written, so one set there as a range or a property is
        // the project's as much as a plain one. Anything written must be a version.
        string? setCentrally = central ? CentralVersion(propsPath, id) : null;
        bool asSet = !ownsVersion && setCentrally != null && SameVersion(setCentrally, version);
        if (versioning == NuGetVersioning.CentralElsewhere && !ownsVersion)
        {
            string have = setCentrally ?? "";
            if (!asSet)
            {
                // Said as a path from the project, as the Package Manager says every other.
                string? file = CentralFile(propsPath) is { } path
                    ? Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(propsPath))!, path).Replace('\\', '/') : null;
                throw new PackageException(file == null
                    ? $"This project's NuGet references carry no versions, but no Directory.Packages.props in or above the project sets them, so {id} {version} was not added. Give its references versions in Directory.Build.props, or add a Directory.Packages.props, then try again."
                    : have.Length == 0
                        ? $"The project's NuGet versions are set in {file}, above the project, which doesn't list {id}, so it was not added. Add <PackageVersion Include=\"{id}\" Version=\"{version}\" /> there, then try again."
                        : $"The project's NuGet versions are set in {file}, above the project, which sets {id} at {have}. Change it there to use {version}.");
            }
        }
        else if (!asSet && !PackageVersion.TryParse(version, out _)) throw new PackageException($"'{version}' is not a valid version.");

        // Under central package management a reference's own version wins over the central one, so one at another
        // version would leave the change without effect: it goes. One kept leaves the central entry as it is.
        bool overridden = central && existing != null && ToReference(existing).Version is { Length: > 0 } own && !SameVersion(own, version);
        bool versioned = versioning == NuGetVersioning.Central && !asSet && (!ownsVersion || overridden)
            && SetCentralVersion(CentralPathOf(propsPath), id, version, note);

        if (existing != null)
        {
            NuGetReference current = ToReference(existing);
            if (!overridden && (central || current.Version == version) && current.EditorOnly == editorOnly) return versioned;

            // Above the project, the reference's own version is how the project picks one: it is changed, not taken out.
            if (overridden && versioning == NuGetVersioning.CentralElsewhere) SetOwnVersion(existing, version);
            else if (overridden)
            {
                RemoveOwnVersion(existing);
                note?.Invoke($"{id}'s reference in Directory.Build.props had a version of its own, {current.Version}, which would have won over {CentralFileName}; it was taken out.");
            }
            else if (!central) SetVersion(existing, version);
            if (current.EditorOnly != editorOnly)
            {
                XElement oldGroup = existing.Parent!;
                RemoveWithWhitespace(existing);
                RemoveIfEmptyAndManaged(oldGroup);
                AppendIndented(FindOrCreateGroup(root, editorOnly), existing);
            }
        }
        else
        {
            XNamespace ns = root.Name.Namespace;
            var element = central
                ? new XElement(ns + "PackageReference", new XAttribute("Include", id))
                : new XElement(ns + "PackageReference", new XAttribute("Include", id), new XAttribute("Version", version));
            AppendIndented(FindOrCreateGroup(root, editorOnly), element);
        }

        Save(doc, propsPath, newLine);
        return true;
    }

    /// <summary>Removes every reference to the package. Returns false when there was none.</summary>
    public static bool Remove(string propsPath, string id)
    {
        if (!File.Exists(propsPath)) return false;
        string newLine = NewLineOf(File.ReadAllText(propsPath));
        XDocument doc = Load(propsPath);
        List<XElement> matches = [.. References(doc).Where(e => IdOf(e).Equals(id, StringComparison.OrdinalIgnoreCase))];
        if (matches.Count == 0) return false;

        foreach (XElement element in matches)
        {
            XElement group = element.Parent!;
            RemoveWithWhitespace(element);
            RemoveIfEmptyAndManaged(group);
        }

        Save(doc, propsPath, newLine);
        RemoveCentralVersion(CentralPathOf(propsPath), id);
        return true;
    }

    /// <summary>
    /// The version central package management sets for the package, in the project's own Directory.Packages.props or
    /// the one above it that MSBuild imports; otherwise, or when it sets none, null.
    /// </summary>
    public static string? CentralVersion(string propsPath, string id)
        => CentralVersions(propsPath).TryGetValue(id, out string? version) ? version : null;

    /// <summary>
    /// Every version central package management sets (see <see cref="CentralVersion"/>), by package id in any case;
    /// empty when the project versions each reference, or when a file above it can't be read.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CentralVersions(string propsPath) => VersionsIn(CentralFile(propsPath), propsPath);

    /// <summary>How the project versions its NuGet packages, the file that sets them, and what it sets.</summary>
    public static NuGetVersionInfo ReadVersioning(string propsPath)
    {
        NuGetVersioning versioning = VersioningOf(propsPath);
        string? file = CentralFileOf(propsPath, versioning);
        return new NuGetVersionInfo(versioning, file, VersionsIn(file, propsPath));
    }

    /// <summary>
    /// The Directory.Packages.props that sets the project's NuGet versions: its own, or the one above it that MSBuild
    /// imports. Null when none is there, or versions are set per reference.
    /// </summary>
    public static string? CentralFile(string propsPath) => CentralFileOf(propsPath, VersioningOf(propsPath));

    private static string? CentralFileOf(string propsPath, NuGetVersioning versioning)
    {
        string? path = versioning switch
        {
            NuGetVersioning.Central => CentralPathOf(propsPath),
            NuGetVersioning.CentralElsewhere => CentralAbove(Path.GetDirectoryName(Path.GetFullPath(propsPath))!),
            _ => null,
        };
        return path != null && File.Exists(path) ? path : null;
    }

    private static Dictionary<string, string> VersionsIn(string? path, string propsPath)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (path == null) return versions;

        XDocument doc;
        try { doc = Load(path); }
        // The project's own file is the project's to fix, and said so; one above it is only looked at.
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException && path != CentralPathOf(propsPath)) { return versions; }
        foreach (XElement entry in doc.Root?.Descendants().Where(e => e.Name.LocalName == "PackageVersion") ?? [])
            if (IdOf(entry) is { Length: > 0 } id && ToReference(entry).Version is { Length: > 0 } version)
                versions.TryAdd(id, version);
        return versions;
    }

    private static string CentralPathOf(string propsPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(propsPath))!, CentralFileName);

    /// <summary>
    /// The Directory.Packages.props MSBuild imports for the project in <paramref name="projectRoot"/>: its own, or else
    /// the nearest one above it; null for none. Only looked for, never read.
    /// </summary>
    public static string? ImportedCentralFile(string projectRoot)
    {
        string own = Path.Combine(Path.GetFullPath(projectRoot), CentralFileName);
        return File.Exists(own) ? own : CentralAbove(Path.GetFullPath(projectRoot));
    }

    // The nearest Directory.Packages.props above the project's folder, which MSBuild imports when it has none of its own.
    private static string? CentralAbove(string projectRoot)
    {
        for (string? dir = Path.GetDirectoryName(projectRoot); dir != null; dir = Path.GetDirectoryName(dir))
        {
            string above = Path.Combine(dir, CentralFileName);
            if (File.Exists(above)) return above;
        }
        return null;
    }

    private static bool SameVersion(string a, string b)
        => a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || PackageVersion.ParseOrNull(a) is { } x && PackageVersion.ParseOrNull(b) is { } y && x == y;

    private static XElement? CentralEntry(XDocument doc, string id)
        => doc.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "PackageVersion" && IdOf(e).Equals(id, StringComparison.OrdinalIgnoreCase));

    private static XElement? ManagedGroup(XElement root)
        => root.Elements().FirstOrDefault(g => g.Name.LocalName == "ItemGroup" && (string?)g.Attribute("Label") == ManagedLabel);

    // A version this class wrote, in the group it keeps, goes with the last reference to it. One the repository set
    // is its own, and stays.
    private static void RemoveCentralVersion(string centralPath, string id)
    {
        if (!File.Exists(centralPath)) return;
        XDocument doc = Load(centralPath);
        if (doc.Root is not { } root || ManagedGroup(root) is not { } group) return;
        List<XElement> ours = [.. group.Elements().Where(e => e.Name.LocalName == "PackageVersion" && IdOf(e).Equals(id, StringComparison.OrdinalIgnoreCase))];
        if (ours.Count == 0) return;
        string newLine = NewLineOf(File.ReadAllText(centralPath));
        foreach (XElement entry in ours) RemoveWithWhitespace(entry);
        RemoveIfEmptyAndManaged(group);
        Save(doc, centralPath, newLine);
    }

    /// <summary>How the project whose Directory.Build.props is <paramref name="propsPath"/> versions its NuGet packages.</summary>
    public static NuGetVersioning VersioningOf(string propsPath)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(propsPath))!;
        string own = Path.Combine(root, CentralFileName);
        bool declared = DeclaresCentral(propsPath);

        // MSBuild imports the project's own Directory.Packages.props, or else the nearest one above it; either sets
        // versions only once ManagePackageVersionsCentrally turns central package management on. A reference without
        // a version otherwise is one written without one, which its row says, not a reason to write versions where
        // MSBuild won't read them, nor to keep every other package from being added.
        if (File.Exists(own))
            return declared || DeclaresCentral(own) ? NuGetVersioning.Central : NuGetVersioning.PerReference;
        if (CentralAbove(root) is { } above)
        {
            bool? aboveDeclares;
            try { aboveDeclares = DeclaresCentral(above); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { aboveDeclares = null; }
            // Under central package management the versions are set there, and a file made here would hide every one
            // of them. One that can't be read is taken to, when references here go without versions.
            bool versionless = References(propsPath).Any(e => PlainVersionOf(e).Length == 0);
            return aboveDeclares == true || declared || aboveDeclares == null && versionless
                ? NuGetVersioning.CentralElsewhere : NuGetVersioning.PerReference;
        }
        // With no file anywhere to set them, a reference without a version is one written without one, which its row
        // says, not central package management keeping every other package from being added.
        return declared ? NuGetVersioning.Central : NuGetVersioning.PerReference;
    }

    private static IEnumerable<XElement> References(string propsPath) => File.Exists(propsPath) ? References(Load(propsPath)) : [];

    private static bool DeclaresCentral(string path)
        => File.Exists(path) && Load(path).Descendants().Any(e => e.Name.LocalName == "ManagePackageVersionsCentrally"
            && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));

    // The package's version in the central file. One already there, wherever it is, is changed to the version asked
    // for, as the project's own file; a new one goes in the group this class keeps, so removing the package can take
    // it out again. Returns whether it wrote anything.
    private static bool SetCentralVersion(string centralPath, string id, string version, Action<string>? note)
    {
        bool exists = File.Exists(centralPath);
        XDocument doc = exists ? Load(centralPath) : XDocument.Parse(CentralTemplate, LoadOptions.PreserveWhitespace);
        string newLine = exists ? NewLineOf(File.ReadAllText(centralPath)) : "\n";
        XElement root = doc.Root ?? throw new InvalidDataException($"'{centralPath}' has no root element.");

        if (CentralEntry(doc, id) is { } entry)
        {
            string was = ToReference(entry).Version;
            if (was == version) return false;
            SetVersion(entry, version);
            if (was.Length > 0) note?.Invoke($"{CentralFileName} had {id} at {was}; it's {version} now.");
        }
        else
        {
            XElement? group = ManagedGroup(root);
            if (group == null)
            {
                group = new XElement(root.Name.Namespace + "ItemGroup", new XAttribute("Label", ManagedLabel));
                AppendIndented(root, group);
            }
            AppendIndented(group, new XElement(root.Name.Namespace + "PackageVersion", new XAttribute("Include", id), new XAttribute("Version", version)));
        }
        Save(doc, centralPath, newLine);
        return true;
    }

    /// <summary>Whether <paramref name="id"/> is a NuGet package id: letters, digits, '.', '-' and '_', at most 100 characters.</summary>
    public static bool IsValidId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length <= 100 && char.IsLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    // ---- XML ----

    private static XDocument Load(string path)
    {
        try
        {
            return XDocument.Load(path, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is not valid XML ({ex.Message}). Fix it by hand before managing NuGet packages here.", ex);
        }
    }

    // The parser hands every line ending over as a bare LF, so the file's own is put back on the way out.
    private static void Save(XDocument doc, string path, string newLine)
    {
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = doc.Declaration == null,
            Encoding = new UTF8Encoding(false),
            Indent = false, // whitespace was preserved on load, so it is written back as it was
            NewLineChars = newLine,
            NewLineHandling = NewLineHandling.Replace,
        };

        string temp = path + ".tmp";
        try
        {
            // On disk before it takes the old file's place, so a power cut leaves the one or the other, whole.
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (XmlWriter writer = XmlWriter.Create(stream, settings))
                    doc.Save(writer);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // The file is open elsewhere, say: the old one is whole, and no half step is left beside it.
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static IEnumerable<XElement> References(XDocument doc)
        => doc.Root?.Elements().Where(g => g.Name.LocalName == "ItemGroup")
            .SelectMany(g => g.Elements().Where(e => e.Name.LocalName == "PackageReference" && IdOf(e).Length > 0))
            ?? [];

    private static string IdOf(XElement element) => ((string?)element.Attribute("Include"))?.Trim() ?? "";

    // The version a reference carries itself: its Version or, under central package management, its VersionOverride.
    private static NuGetReference ToReference(XElement element)
    {
        string version = PlainVersionOf(element) is { Length: > 0 } plain ? plain : ValueOf(element, "VersionOverride");
        return new NuGetReference(IdOf(element), version, IsEditorOnlyGroup(element.Parent));
    }

    private static string PlainVersionOf(XElement element) => ValueOf(element, "Version");

    private static string ValueOf(XElement element, string name)
        => (((string?)element.Attribute(name)) ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "").Trim();

    private static void SetOwnVersion(XElement element, string version)
    {
        if (element.Attribute("VersionOverride") != null) element.SetAttributeValue("VersionOverride", version);
        else if (element.Elements().FirstOrDefault(e => e.Name.LocalName == "VersionOverride") is { } child) child.Value = version;
        else SetVersion(element, version);
    }

    private static void RemoveOwnVersion(XElement element)
    {
        foreach (string name in new[] { "Version", "VersionOverride" })
        {
            element.Attribute(name)?.Remove();
            foreach (XElement child in element.Elements().Where(e => e.Name.LocalName == name).ToList()) RemoveWithWhitespace(child);
        }
    }

    private static bool IsEditorOnlyGroup(XElement? group)
    {
        string condition = (string?)group?.Attribute("Condition") ?? "";
        string compact = new([.. condition.Where(c => !char.IsWhiteSpace(c))]);
        return compact.Contains(".EndsWith('.Editor')", StringComparison.OrdinalIgnoreCase)
            || compact.Contains(".EndsWith(\".Editor\")", StringComparison.OrdinalIgnoreCase);
    }

    private static void SetVersion(XElement element, string version)
    {
        XElement? child = element.Elements().FirstOrDefault(e => e.Name.LocalName == "Version");
        if (child != null && element.Attribute("Version") == null) child.Value = version;
        else element.SetAttributeValue("Version", version);
    }

    // The group a new reference goes in: the first one with the right scope that already holds package references,
    // then any with that scope (the template's empty groups), then a new one.
    private static XElement FindOrCreateGroup(XElement root, bool editorOnly)
    {
        List<XElement> groups = [.. root.Elements().Where(g => g.Name.LocalName == "ItemGroup")];
        bool Matches(XElement g) => editorOnly ? IsEditorOnlyGroup(g) : g.Attribute("Condition") == null;

        XElement? group = groups.FirstOrDefault(g => Matches(g) && g.Elements().Any(e => e.Name.LocalName == "PackageReference"))
            ?? groups.FirstOrDefault(Matches);
        if (group != null) return group;

        group = new XElement(root.Name.Namespace + "ItemGroup", new XAttribute("Label", ManagedLabel));
        if (editorOnly) group.SetAttributeValue("Condition", EditorOnlyCondition);
        AppendIndented(root, group);
        return group;
    }

    private static void RemoveIfEmptyAndManaged(XElement group)
    {
        if ((string?)group.Attribute("Label") == ManagedLabel && !group.Elements().Any())
            RemoveWithWhitespace(group);
    }

    /// <summary>Adds <paramref name="child"/> as the last element of <paramref name="parent"/>, indented like its siblings.</summary>
    private static void AppendIndented(XElement parent, XElement child)
    {
        const string nl = "\n";
        string parentIndent = IndentOf(parent);
        string unit = DetectIndentUnit(parent) ?? "  ";
        string childIndent = parentIndent + unit;

        // Insert after the last node, before the whitespace that closes the parent.
        if (parent.Nodes().LastOrDefault() is XText closing && string.IsNullOrWhiteSpace(closing.Value))
        {
            closing.AddBeforeSelf(new XText(nl + childIndent), child);
            // A parent closed on the same line as its last child (<ItemGroup><A/></ItemGroup>) gets its own line back.
            if (!closing.Value.Contains('\n')) closing.Value = nl + parentIndent;
        }
        else
        {
            parent.Add(new XText(nl + childIndent), child, new XText(nl + parentIndent));
        }

        IndentChildren(child, childIndent, unit, nl);
    }

    private static void IndentChildren(XElement element, string indent, string unit, string nl)
    {
        if (!element.Elements().Any()) return;
        foreach (XElement child in element.Elements().ToList())
        {
            child.AddBeforeSelf(new XText(nl + indent + unit));
            IndentChildren(child, indent + unit, unit, nl);
        }
        element.Add(new XText(nl + indent));
    }

    // The line ending the file already uses, so an edit does not mix them.
    private static string NewLineOf(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static void RemoveWithWhitespace(XElement element)
    {
        if (element.PreviousNode is XText before && string.IsNullOrWhiteSpace(before.Value))
            before.Remove();
        element.Remove();
    }

    private static string IndentOf(XElement element)
    {
        if (element.PreviousNode is XText text)
        {
            int newline = text.Value.LastIndexOf('\n');
            if (newline >= 0) return text.Value[(newline + 1)..];
        }
        return "";
    }

    private static string? DetectIndentUnit(XElement parent)
    {
        string parentIndent = IndentOf(parent);
        foreach (XElement child in parent.Elements())
        {
            string indent = IndentOf(child);
            if (indent.Length > parentIndent.Length && indent.StartsWith(parentIndent, StringComparison.Ordinal))
                return indent[parentIndent.Length..];
        }
        // An empty parent: take the step its own parent used.
        if (parent.Parent is { } grand)
        {
            string grandIndent = IndentOf(grand);
            if (parentIndent.Length > grandIndent.Length && parentIndent.StartsWith(grandIndent, StringComparison.Ordinal))
                return parentIndent[grandIndent.Length..];
        }
        return null;
    }
}
