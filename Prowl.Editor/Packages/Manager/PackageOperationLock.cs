// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

namespace Prowl.Editor.Packages;

/// <summary>A lock file held while one package operation runs, so a second editor on the project waits or says packages are busy.</summary>
internal sealed class PackageOperationLock : IDisposable
{
    private FileStream? _stream;

    private PackageOperationLock(FileStream stream) => _stream = stream;

    public static PackageOperationLock Acquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new PackageOperationLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            throw new NotNowException("Another editor or build is changing this project's packages. Try again in a moment.");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PackageException($"'{path}' can't be opened, so packages can't be changed: {ex.Message} Check the Library folder's permissions.", ex);
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
