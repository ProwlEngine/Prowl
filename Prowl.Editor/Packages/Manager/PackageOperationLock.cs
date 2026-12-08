// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Prowl.Editor.Packages;

/// <summary>
/// A lock file shared by readers or held by one writer, in this process or any other: package operations take turns on
/// one, and commits wait on another until builds and compiles reading the packages let go.
/// </summary>
internal sealed class PackageOperationLock : IDisposable
{
    /// <summary>How long a wait goes on before it gives up and says why.</summary>
    internal static TimeSpan s_patience = TimeSpan.FromMinutes(10);

    private FileStream? _stream;

    private PackageOperationLock(FileStream stream) => _stream = stream;

    /// <summary>The lock to itself, or null while anyone else holds it.</summary>
    public static PackageOperationLock? TryAcquire(string path) => TryOpen(path, FileAccess.ReadWrite, FileShare.None);

    /// <summary>
    /// The lock to itself once <paramref name="holder"/>, whoever has it now, lets go. <paramref name="waiting"/> is told
    /// once, when it has to wait.
    /// </summary>
    public static PackageOperationLock Acquire(string path, string holder, CancellationToken cancel, Action? waiting = null)
        => Wait(path, FileAccess.ReadWrite, FileShare.None, holder, cancel, waiting);

    /// <summary>Shared with other readers, once a change being made has finished.</summary>
    public static PackageOperationLock Share(string path, CancellationToken cancel = default)
        => Wait(path, FileAccess.Read, FileShare.Read, "A package change", cancel, null);

    private static PackageOperationLock Wait(string path, FileAccess access, FileShare share, string holder, CancellationToken cancel, Action? waiting)
    {
        var clock = Stopwatch.StartNew();
        for (bool told = false; ; told = true)
        {
            if (TryOpen(path, access, share) is { } held) return held;
            if (!told) waiting?.Invoke();
            if (clock.Elapsed >= s_patience)
                throw new NotNowException($"{holder} still had this project's packages after {s_patience.TotalMinutes:0} minutes of waiting. Try again once it finishes.");
            cancel.WaitHandle.WaitOne(50);
            cancel.ThrowIfCancellationRequested();
        }
    }

    private static PackageOperationLock? TryOpen(string path, FileAccess access, FileShare share)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new PackageOperationLock(new FileStream(path, FileMode.OpenOrCreate, access, share));
        }
        catch (IOException ex) when (IsHeld(ex))
        {
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PackageException($"'{path}' can't be opened, so packages can't be changed: {ex.Message} Check the Library folder's permissions.", ex);
        }
    }

    // Windows' sharing and lock violations, and the EWOULDBLOCK of flock on Linux and macOS.
    private static bool IsHeld(IOException ex)
        => OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult is 11 or 35;

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
