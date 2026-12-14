// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Prowl.Editor.Packages;

/// <summary>Finished package assemblies by the hash of everything that went into them, so an unchanged one is not compiled again.</summary>
internal sealed class CompileCache(string folder)
{
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    public int Hits { get; private set; }
    public int Misses { get; private set; }

    public byte[]? Get(string key)
    {
        string path = Path.Combine(folder, key + ".dll");
        _used.Add(key);
        try
        {
            if (!File.Exists(path)) return null;
            byte[] image = File.ReadAllBytes(path);
            Hits++;
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Put(string key, byte[] image)
    {
        Misses++;
        try
        {
            Directory.CreateDirectory(folder);
            string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(temp, image);
            File.Move(temp, Path.Combine(folder, key + ".dll"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Removes what this run did not ask for and is a week old, so switching between a few states of the sources stays cheap.</summary>
    public void Prune()
    {
        if (!Directory.Exists(folder)) return;
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            if (Path.GetExtension(file) == ".dll" && (_used.Contains(Path.GetFileNameWithoutExtension(file)) || File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddDays(-7))) continue;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The module id of an assembly. A deterministic build derives it from the content, so a rebuilt but identical one keeps it.</summary>
    public static string Mvid(string path)
    {
        try
        {
            using var reader = new PEReader(File.OpenRead(path));
            MetadataReader metadata = reader.GetMetadataReader();
            return metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString("N");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return path;
        }
    }

    /// <summary>Hashes what is added to it, each part set off from the next.</summary>
    public sealed class Key : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public Key Add(string text) => Add(Encoding.UTF8.GetBytes(text));

        public Key Add(ReadOnlySpan<byte> data)
        {
            _hash.AppendData(BitConverter.GetBytes(data.Length));
            _hash.AppendData(data);
            return this;
        }

        public string Finish() => Convert.ToHexStringLower(_hash.GetHashAndReset());

        public void Dispose() => _hash.Dispose();
    }

    public static string HashOf(byte[] image) => Convert.ToHexStringLower(SHA256.HashData(image));
}
