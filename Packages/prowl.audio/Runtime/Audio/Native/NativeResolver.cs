// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Prowl.Runtime.Audio.Native;

/// <summary>
/// Finds miniaudioex in the runtimes folder beside an app that was built without a runtime identifier,
/// which nothing else probes. Anywhere else it declines and the host's own resolvers take over.
/// </summary>
internal static class NativeResolver
{
#pragma warning disable CA2255 // Runs once as the assembly loads, which is the point.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Install()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(NativeResolver).Assembly, Resolve); }
        catch (InvalidOperationException) { }
    }

    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != "miniaudioex") return IntPtr.Zero;

        string file = OperatingSystem.IsWindows() ? "miniaudioex.dll" : OperatingSystem.IsMacOS() ? "libminiaudioex.dylib" : "libminiaudioex.so";
        string rid = RuntimeInformation.RuntimeIdentifier;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";

        // The portable name first: a distribution's own identifier, as in ubuntu.24.04-x64, has no folder.
        foreach (string candidate in (string[])[$"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}", rid])
        {
            string path = Path.Combine(AppContext.BaseDirectory, "runtimes", candidate, "native", file);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle)) return handle;
        }

        return IntPtr.Zero;
    }
}
