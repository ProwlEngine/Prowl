// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Text;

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
    public Func<string, (string Importer, int Version)?> ImporterLookup() => ImporterFor;

    /// <summary>Like the editor's lookup: only a .png has an importer that uses a .meta.</summary>
    public static (string Importer, int Version)? ImporterFor(string extension)
        => extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ? ("TextureImporter", 1) : null;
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

    public static async Task<PackageOperation> RunFailingAsync(PackageOperation operation)
    {
        await operation.Completion.WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, operation.State);
        return operation;
    }

    public void Dispose()
    {
        Manager.Dispose();
        if (Directory.Exists(Root)) PackageFiles.DeleteDirectory(Root);
    }
}

/// <summary>A new temporary folder, deleted on dispose.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; }

    public TempFolder(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "prowl-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string this[string relative] => System.IO.Path.Combine(Path, relative);

    public static implicit operator string(TempFolder folder) => folder.Path;

    public void Dispose()
    {
        try { if (Directory.Exists(Path)) PackageFiles.DeleteDirectory(Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Sets environment variables, putting back what they were on dispose.</summary>
internal sealed class EnvScope : IDisposable
{
    private readonly List<(string Name, string? Value)> _before = [];

    public EnvScope(params (string Name, string? Value)[] variables)
    {
        foreach ((string name, string? value) in variables)
        {
            _before.Add((name, Environment.GetEnvironmentVariable(name)));
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    public void Dispose()
    {
        foreach ((string name, string? value) in _before) Environment.SetEnvironmentVariable(name, value);
    }
}

internal static class TestZip
{
    public static byte[] Of(Dictionary<string, byte[]> files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach ((string name, byte[] data) in files)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        return stream.ToArray();
    }

    public static byte[] Of(params (string Path, string Text)[] files)
        => Of(files.ToDictionary(f => f.Path, f => Encoding.UTF8.GetBytes(f.Text)));

    public static ZipArchive Read(params (string Path, string Text)[] files) => new(new MemoryStream(Of(files)), ZipArchiveMode.Read);
}
