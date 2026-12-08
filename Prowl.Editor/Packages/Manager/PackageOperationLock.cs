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
        => Open(path, FileAccess.ReadWrite, FileShare.None, "Another editor or build is changing this project's packages. Try again in a moment.");

    /// <summary>Shared with other builds, which only read the packages, and kept from any change to them.</summary>
    public static PackageOperationLock AcquireForBuild(string path)
        => Open(path, FileAccess.Read, FileShare.Read, "Another editor is changing this project's packages. Try again in a moment.");

    /// <summary>Whether another holder has the lock now, so a change would be turned away.</summary>
    public static bool IsHeld(string path)
    {
        if (!File.Exists(path)) return false;
        try { using (Acquire(path)) return false; }
        catch (NotNowException) { return true; }
        catch (PackageException) { return false; }
    }

    private static PackageOperationLock Open(string path, FileAccess access, FileShare share, string busy)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new PackageOperationLock(new FileStream(path, FileMode.OpenOrCreate, access, share));
        }
        catch (IOException)
        {
            throw new NotNowException(busy);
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
