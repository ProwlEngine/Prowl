// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO;
using System.IO.Enumeration;

namespace Prowl.Editor;

/// <summary>
/// Distinguishes symlinks and junctions from other reparse points. FileAttributes.ReparsePoint alone doesn't mean a
/// link: OneDrive and other cloud folders set it on ordinary files and folders too.
/// </summary>
internal static class FileLinks
{
    /// <summary>
    /// Indicates whether a file system entry is a symlink or junction.
    /// </summary>
    /// <param name="entry">The file or folder entry to check.</param>
    /// <returns><see langword="true"/> for a link, <see langword="false"/> for anything else, including a cloud file
    /// or folder.</returns>
    public static bool IsLink(ref FileSystemEntry entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.ToFileSystemInfo().LinkTarget != null;

    /// <summary>
    /// Indicates whether a folder is itself a symlink or junction. An ordinary folder reached through a linked parent
    /// is not considered to be a linked folder.
    /// </summary>
    /// <param name="folder">The path of the folder to check.</param>
    /// <returns><see langword="true"/> for a link, false for anything else, including a cloud folder or a folder that
    /// doesn't exist.</returns>
    public static bool IsLinkedFolder(string folder)
        => new DirectoryInfo(folder).LinkTarget != null;
}
