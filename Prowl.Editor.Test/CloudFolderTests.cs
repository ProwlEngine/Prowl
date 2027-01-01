// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>OneDrive marks ordinary files and folders as reparse points, which must not be taken for links.</summary>
public class CloudFolderTests : EditorTestHarness
{
    [Fact]
    public void APackageInACloudFolderReadsAsUnchanged()
    {
        using var root = new TempFolder();
        MakeTree(root);
        string before = PackageFiles.ContentHash(root, TestContext.Current.CancellationToken);

        using var cloud = new CloudFolder(root);

        Assert.Equal(["Runtime/a.cs", "package.json"], PackageFiles.ContentFiles(root).Order(StringComparer.Ordinal));
        Assert.Equal(before, PackageFiles.ContentHash(root, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CopyingAPackageOutOfACloudFolderKeepsItsFolders()
    {
        using var root = new TempFolder();
        using var copy = new TempFolder();
        MakeTree(root);
        using var cloud = new CloudFolder(root);

        PackageFiles.CopyDirectory(root, copy, cancel: TestContext.Current.CancellationToken);

        Assert.Equal("class A;", File.ReadAllText(Path.Combine(copy, "Runtime", "a.cs")));
    }

    [Fact]
    public void AReadOnlyFileInACloudFolderIsDeleted()
    {
        using var root = new TempFolder();
        MakeTree(root);
        string runtime = Path.Combine(root, "Runtime");
        File.SetAttributes(Path.Combine(runtime, "a.cs"), FileAttributes.ReadOnly);
        using var cloud = new CloudFolder(root);

        PackageFiles.DeleteDirectory(runtime);

        Assert.False(Directory.Exists(runtime));
    }

    [Fact]
    public void AFolderDroppedFromACloudFolderKeepsItsSubfolders()
    {
        using var root = new TempFolder();
        MakeTree(root);
        using var cloud = new CloudFolder(root);

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([(string)root], Project.AssetsPath, "");

        Assert.Equal(2, plan.Files.Count);
    }

    [Fact]
    public void ALockedFolderInACloudFolderStillBlocksRemoval()
    {
        string parent = AssetAbsolutePath("Parent");
        string locked = Directory.CreateDirectory(Path.Combine(parent, "Locked")).FullName;
        FolderLock.Write(locked, true, "Locked.");
        using var cloud = new CloudFolder(parent);

        Assert.True(FolderLock.BlocksRemoval(Project, "Parent", out _));
    }

    [Fact]
    public void AFolderLinkIsStillNotFollowed()
    {
        using var root = new TempFolder();
        MakeTree(root);
        PackageGuardTests.Link(Path.Combine(root, "Loop"), root);

        Assert.Equal(["Runtime/a.cs", "package.json"], PackageFiles.ContentFiles(root).Order(StringComparer.Ordinal));

        Directory.Delete(Path.Combine(root, "Loop"));
    }

    private static void MakeTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Runtime"));
        File.WriteAllText(Path.Combine(root, "package.json"), "{}");
        File.WriteAllText(Path.Combine(root, "Runtime", "a.cs"), "class A;");
    }

    // Turns everything under a folder into in-sync cloud files, as OneDrive does, and shows this thread their reparse points,
    // which Windows hides from some processes.
    private sealed class CloudFolder : IDisposable
    {
        private const sbyte ExposePlaceholders = 2;

        private readonly string _root;
        private readonly sbyte _mode;

        public CloudFolder(string root)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Cloud files are a Windows feature.");
            _root = root;

            nint name = Marshal.StringToHGlobalUni("ProwlTest"), version = Marshal.StringToHGlobalUni("1");
            try
            {
                var registration = new SyncRegistration
                {
                    StructSize = (uint)Marshal.SizeOf<SyncRegistration>(),
                    ProviderName = name,
                    ProviderVersion = version,
                    ProviderId = Guid.NewGuid(),
                };
                var policies = new SyncPolicies { StructSize = (uint)Marshal.SizeOf<SyncPolicies>(), Hydration = 3, Population = 3 };
                int result;
                try { result = CfRegisterSyncRoot(root, registration, policies, 0); }
                catch (DllNotFoundException) { result = -1; }
                Assert.SkipUnless(result == 0, $"Cloud files are not available here (0x{result:x8}).");
            }
            finally
            {
                Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(version);
            }

            _mode = RtlSetThreadPlaceholderCompatibilityMode(ExposePlaceholders);
            try
            {
                foreach (string entry in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories))
                {
                    using (SafeFileHandle handle = CreateFile(entry, WriteAttributes, 7, 0, 3, BackupSemantics, 0))
                        Marshal.ThrowExceptionForHR(CfConvertToPlaceholder(handle, 0, 0, MarkInSync, 0, 0));
                    Assert.True((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0, $"{entry} is not a reparse point.");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            RtlSetThreadPlaceholderCompatibilityMode(_mode);
            _ = CfUnregisterSyncRoot(_root);
        }

        private const uint WriteAttributes = 0x100, BackupSemantics = 0x02000000, MarkInSync = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct SyncRegistration
        {
            public uint StructSize;
            public nint ProviderName, ProviderVersion, SyncRootIdentity;
            public uint SyncRootIdentityLength;
            public nint FileIdentity;
            public uint FileIdentityLength;
            public Guid ProviderId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SyncPolicies
        {
            public uint StructSize;
            public ushort Hydration, HydrationModifier, Population, PopulationModifier;
            public uint InSync, HardLink, PlaceholderManagement;
        }

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        private static extern int CfRegisterSyncRoot(string path, in SyncRegistration registration, in SyncPolicies policies, uint flags);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        private static extern int CfUnregisterSyncRoot(string path);

        [DllImport("cldapi.dll")]
        private static extern int CfConvertToPlaceholder(SafeFileHandle file, nint identity, uint identityLength, uint flags, nint usn, nint overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

        [DllImport("ntdll.dll")]
        private static extern sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);
    }
}
