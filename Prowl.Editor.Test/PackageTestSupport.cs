// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

internal sealed class TestPackageHost : IPackageHost
{
    public ChangedFilesChoice Choice = ChangedFilesChoice.Later;
    public string? UnsavedFolder;
    public bool HasUnsavedEdits(string folder) => UnsavedFolder != null && Path.GetFullPath(folder) == Path.GetFullPath(UnsavedFolder);
    public Action<string>? Reconciling;
    public Action<string, CancellationToken>? OnReconcile;
    public void ReconcileAssets(string assetPathPrefix, CancellationToken cancel)
    {
        Reconciling?.Invoke(assetPathPrefix);
        OnReconcile?.Invoke(assetPathPrefix, cancel);
    }
    public readonly List<PackageOperation> Finished = [];
    public void OperationFinished(PackageOperation operation) { lock (Finished) Finished.Add(operation); }
    public Func<string, (string Importer, int Version)> ImporterLookup() => _ => ("DefaultImporter", 1);
    public Task<ChangedFilesChoice> AskAboutChangedFilesAsync(string package, IReadOnlyList<string> changedFiles, CancellationToken cancel) => Task.FromResult(Choice);
}

/// <summary>A package manager over a temporary project folder, with no editor around it.</summary>
internal sealed class PackageTestBed : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "prowl-pm-" + Guid.NewGuid().ToString("N"));
    public PackageLayout Layout { get; }
    public TestPackageHost Host { get; } = new();
    public PackageManager Manager { get; }

    public PackageTestBed()
    {
        Layout = new PackageLayout(Path.Combine(Root, "Packages"), Path.Combine(Root, "Assets"), Path.Combine(Root, "Library"));
        Directory.CreateDirectory(Layout.AssetsFolder);
        Manager = new PackageManager(Layout, Host, new PackageCache(Path.Combine(Root, "cache")));
        Manager.Start();
    }

    public string FileOf(string package, string relative) => Path.Combine(Layout.FolderOf(package), relative);

    public static PackageOperation Run(PackageOperation operation)
    {
        Assert.True(operation.Completion.Wait(TimeSpan.FromSeconds(120)), $"'{operation.Title}' did not finish.");
        Assert.True(operation.State == PackageOperationState.Succeeded, $"'{operation.Title}' {operation.State}: {operation.Error}");
        return operation;
    }

    public void Dispose()
    {
        Manager.Dispose();
        if (Directory.Exists(Root)) PackageFiles.DeleteDirectory(Root);
    }
}
