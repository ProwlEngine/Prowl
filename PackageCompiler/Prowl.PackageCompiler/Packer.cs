// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

/// <summary><paramref name="BuildHash"/> covers the compiled dlls added beside the asmdefs, and is null without them.</summary>
public sealed record PackedPackage(byte[] Archive, string ArchiveHash, string ContentHash, string? BuildHash = null);

/// <summary>Zips a package folder the same way on every machine, so a local bundle matches its release.</summary>
public static class Packer
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>With <paramref name="assemblies"/>, each asmdef's dll from there goes beside it. Only the editor's bundle has them.</summary>
    public static PackedPackage Pack(RepoPackage package, string? version = null, PackageLibraries? libraries = null, string? assemblies = null)
    {
        var files = new List<(string Name, byte[] Data)>();
        Collect(new DirectoryInfo(package.Folder), "", files);
        ResolvedLibraries? resolved = libraries?.Resolve(package);
        foreach (string assembly in resolved?.Assemblies ?? [])
            files.Add(($"Plugins/{Path.GetFileName(assembly)}", File.ReadAllBytes(assembly)));
        files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        string contentHash = Hash(files);

        // After the hash, which names the sources, so a dev version stays the same whoever compiled it.
        string? buildHash = null;
        if (assemblies != null)
        {
            var compiled = new List<(string Name, byte[] Data)>();
            foreach ((string name, _) in files.Where(f => f.Name.EndsWith(".asmdef", StringComparison.Ordinal)).ToList())
            {
                string assembly = AssemblyDefinition.ReadFromFile(Path.Combine(package.Folder, name)).Name;
                string dll = Path.Combine(assemblies, assembly + ".dll");
                if (!File.Exists(dll)) throw new InvalidOperationException($"{package.Info.Name} has no compiled {assembly}.dll in {assemblies}.");
                string folder = Path.GetDirectoryName(name)!.Replace('\\', '/');
                compiled.Add(((folder.Length > 0 ? folder + "/" : "") + assembly + ".dll", File.ReadAllBytes(dll)));
            }
            files.AddRange(compiled);
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            compiled.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            buildHash = Hash(compiled);
        }

        int index = files.FindIndex(f => f.Name == "package.json");
        files[index] = ("package.json", Stamp(files[index].Data, package.Info, version ?? package.Info.Version, resolved));

        byte[] archive = StoredZip.Write(files);
        return new PackedPackage(archive, Hash(archive), contentHash, buildHash);
    }

    // The archived package.json carries what the repository's leaves to the engine version.
    private static byte[] Stamp(byte[] manifest, PackageInfo info, string version, ResolvedLibraries? libraries)
    {
        JsonObject root = PackageInfo.Object(Encoding.UTF8.GetString(manifest));
        root.Remove("hotfix");
        root["version"] = version;
        JsonObject prowl = root["prowl"] as JsonObject ?? (JsonObject)(root["prowl"] = new JsonObject());
        prowl["engine"] = info.Engine;
        if (root["dependencies"] is JsonObject dependencies)
            foreach (JsonObject dependency in dependencies.Select(d => d.Value).OfType<JsonObject>())
                if (dependency["source"]?.GetValue<string>() == "prowl:" && dependency["range"] == null)
                    dependency["range"] = info.DefaultRange;
        if (libraries != null && root["dependencies"] is JsonObject all)
        {
            foreach (string id in libraries.Projects) all.Remove(id.ToLowerInvariant());
            foreach ((string id, string needed) in libraries.Packages)
                all.TryAdd(id.ToLowerInvariant(), new JsonObject { ["source"] = "nuget:" + id, ["version"] = needed });
        }
        return Encoding.UTF8.GetBytes(root.ToJsonString(s_indented) + "\n");
    }

    public static string Hash(byte[] data) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));

    private static string Hash(List<(string Name, byte[] Data)> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((string name, byte[] data) in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            hash.AppendData(data);
        }
        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // Dot folders hold the shim projects, which never reach a user's project.
    private static void Collect(DirectoryInfo folder, string prefix, List<(string, byte[])> into)
    {
        foreach (FileInfo file in folder.EnumerateFiles().Where(f => !f.Name.StartsWith('.')))
            into.Add((prefix + file.Name, Normalized(File.ReadAllBytes(file.FullName))));
        foreach (DirectoryInfo child in folder.EnumerateDirectories().Where(d => !d.Name.StartsWith('.') && d.Name is not ("bin" or "obj")))
            Collect(child, prefix + child.Name + "/", into);
    }

    // Text files lose CR, so a Windows checkout packs the same bytes.
    private static byte[] Normalized(byte[] data)
    {
        if (data.AsSpan(0, Math.Min(data.Length, 8000)).Contains((byte)0) || !data.AsSpan().Contains((byte)'\r')) return data;
        byte[] kept = new byte[data.Length];
        int length = 0;
        foreach (byte b in data)
            if (b != '\r') kept[length++] = b;
        return kept[..length];
    }
}
