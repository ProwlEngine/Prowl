// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Prowl.Editor.Packages;

public sealed record PackedPackage(byte[] Archive, string ArchiveHash, string ContentHash);

/// <summary>Zips a package folder the same way on every machine, so a local bundle matches its release.</summary>
public static class Packer
{
    public static PackedPackage Pack(string folder, string? version = null)
    {
        var files = new List<(string Name, byte[] Data)>();
        Collect(new DirectoryInfo(folder), "", files);
        files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        string contentHash = Hash(files.SelectMany(f => Encoding.UTF8.GetBytes(f.Name + "\0").Concat(f.Data)).ToArray());

        // A dev bundle stamps its version into the archived package.json only.
        if (version != null)
        {
            int index = files.FindIndex(f => f.Name == "package.json");
            string current = PackageInfo.Parse(Encoding.UTF8.GetString(files[index].Data)).Version;
            string text = Encoding.UTF8.GetString(files[index].Data).Replace($"\"{current}\"", $"\"{version}\"");
            files[index] = ("package.json", Encoding.UTF8.GetBytes(text));
        }

        byte[] archive = StoredZip.Write(files);
        return new PackedPackage(archive, Hash(archive), contentHash);
    }

    public static string Hash(byte[] data) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));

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
        => data.AsSpan(0, Math.Min(data.Length, 8000)).Contains((byte)0) ? data : [.. data.Where(b => b != '\r')];
}
