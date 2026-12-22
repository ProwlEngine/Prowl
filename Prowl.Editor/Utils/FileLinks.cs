// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO;
using System.IO.Enumeration;

namespace Prowl.Editor;

/// <summary>
/// Tells symlinks and junctions from other reparse points. FileAttributes.ReparsePoint alone doesn't mean a link:
/// OneDrive and other cloud folders set it on ordinary files and folders too.
/// </summary>
internal static class FileLinks
{
    public static bool IsLink(ref FileSystemEntry entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.ToFileSystemInfo().LinkTarget != null;

    public static bool IsLinkedFolder(string folder)
        => new DirectoryInfo(folder).LinkTarget != null;
}
