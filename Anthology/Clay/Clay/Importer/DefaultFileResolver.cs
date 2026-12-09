// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Clay.Importer;

/// <summary>
/// Default <see cref="IFileResolver"/>: resolves relative paths against the directory of the
/// source model, optionally searching additional fallback directories.
/// </summary>
public sealed class DefaultFileResolver : FileResolver
{
    /// <summary>Initializes a resolver with no extra search directories.</summary>
    public DefaultFileResolver() : base() { }
    /// <summary>Initializes a resolver with additional fallback directories.</summary>
    public DefaultFileResolver(IEnumerable<string> additionalSearchDirectories) : base(additionalSearchDirectories) { }
}


/// <summary>
/// Default <see cref="IFileResolver"/>: resolves relative paths against the directory of the
/// source model, optionally searching additional fallback directories.
/// </summary>
public abstract class FileResolver : IFileResolver
{
    protected readonly string[] _searchDirectories;

    /// <summary>Initializes a resolver with no extra search directories.</summary>
    public FileResolver() : this(Array.Empty<string>()) {}

    /// <summary>Initializes a resolver with additional fallback directories.</summary>
    public FileResolver(IEnumerable<string> additionalSearchDirectories) =>_searchDirectories = additionalSearchDirectories.ToArray();
    
    /// <inheritdoc />
    public virtual string? Resolve(string modelPath, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(modelPath);
        ArgumentNullException.ThrowIfNull(relativePath);

        if (Path.IsPathRooted(relativePath) && File.Exists(relativePath))
            return Path.GetFullPath(relativePath);

        string? modelDir = Path.GetDirectoryName(modelPath);
        if (!string.IsNullOrEmpty(modelDir))
        {
            string candidate = Path.GetFullPath(Path.Combine(modelDir, relativePath));
            if (File.Exists(candidate))
                return candidate;
        }

        for (int i = 0; i < _searchDirectories.Length; i++)
        {
            string candidate = Path.GetFullPath(Path.Combine(_searchDirectories[i], relativePath));
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <inheritdoc />
    public virtual Stream OpenRead(string absolutePath) => File.OpenRead(absolutePath);

    /// <inheritdoc />
    public virtual byte[] ReadAllBytes(string absolutePath) => File.ReadAllBytes(absolutePath);

    /// <inheritdoc />
    public virtual bool Exists(string absolutePath) => File.Exists(absolutePath);
}
