using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Echo;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;

namespace Prowl.Editor.Build;

/// <summary>
/// Abstract base for platform-specific build pipelines.
/// Subclass for Desktop, Android, Web, Console, etc.
/// </summary>
public abstract class BuildPipeline
{
    /// <summary> Human-readable name shown in the Build window for this pipeline. </summary>
    public abstract string DisplayName { get; }

    /// <summary>Glyph shown on the platform card in the Build window.</summary>
    public virtual string Icon => Prowl.Editor.Theming.EditorIcons.Desktop;

    // ================================================================
    //  Staged plan, driven by BuildExecutor
    // ================================================================

    /// <summary>
    /// The stages for this request and their ordering. Derived from the request, because the shape
    /// genuinely changes with it: embedding assets into the assembly and packing them beside it impose
    /// opposite orderings on the same two stages.
    /// </summary>
    public abstract StageGraph CreateStageGraph(BuildRequest request);

    /// <summary>
    /// The work for one stage, streamed so a large project never materialises every operation at once.
    /// Must yield in a stable order for identical inputs, or the build stops being reproducible.
    /// </summary>
    /// <remarks>
    /// Planning is interleaved with execution rather than done once up front. A single plan can only
    /// describe a build that copies files it already knows about; the moment assets are processed, a
    /// later stage cannot be planned until an earlier one has run, because it does not yet know what
    /// was produced.
    /// </remarks>
    public abstract IAsyncEnumerable<BuildOperation> PlanStageAsync(
        BuildStage stage, IBuildContext context, CancellationToken ct);

    /// <summary> Executes the full build for the given project and settings, returning the result. </summary>
    public abstract Task<BuildResult> BuildAsync(
        string projectPath,
        BuildSettings settings,
        string? outputDirectory = null,
        BuildProgress? progress = null,
        CancellationToken cancellation = default);

    // ================================================================
    //  Shared utilities for all pipelines
    // ================================================================

    /// <summary>Collect assets based on build settings.</summary>
    protected AssetCollector.CollectionResult CollectAssets(BuildSettings settings, Packages.EditorOnlyPackages editorOnly, BuildProgress? progress)
    {
        progress?.Log("Collecting assets...");

        var sceneGuids = settings.Scenes
            .Where(s => s.Enabled)
            .Select(s => s.SceneGuid)
            .Where(g => g != Guid.Empty)
            .ToList();

        bool depsOnly = settings.AssetMode == AssetExportMode.DependenciesOnly;

        EditorAssetBackend? source = EditorAssetBackend.Instance;
        if (source == null)
            return new AssetCollector.CollectionResult { AllAssets = [], ResourcesMap = [] };

        return AssetCollector.Collect(source, editorOnly, sceneGuids, depsOnly);
    }

    /// <summary>
    /// A stable order for anything written into a build. A <see cref="HashSet{T}"/> does not promise an
    /// iteration order, so without this the same content lays out differently on every build and a patch
    /// has to ship bytes that never changed.
    /// </summary>
    private protected static IEnumerable<Guid> InBuildOrder(IEnumerable<Guid> assets)
        => assets.OrderBy(g => g);

    /// <summary>
    /// Opens the bytes to ship for one asset, or null when nothing was imported for it.
    /// </summary>
    /// <remarks>
    /// The single point every packaging path reads through, so a pipeline that processes its assets into
    /// a target specific form ships that form by overriding this, rather than every packaging mode having
    /// to know the processed variant exists.
    /// </remarks>
    protected virtual Stream? OpenShippedAsset(Guid guid)
    {
        string path = Path.Combine(Project.Current!.CachePath, $"{guid}.asset");
        if (!File.Exists(path)) return null;

        return (Stream?)TryStripEditorOnlyPrefabData(guid, path) ?? File.OpenRead(path);
    }

    /// <summary>
    /// Keys inside a GameObject's "Prefab" block that only the editor reads. The override list in
    /// particular is duplicated state: the values are already baked into the objects themselves, so a
    /// scene stores each overridden value twice. AssetId is deliberately not here - it is one guid per
    /// object and is observable through GameObject.IsPrefabInstance, which would then read differently
    /// in a player than in play mode.
    /// </summary>
    private static readonly string[] s_editorOnlyPrefabKeys =
        ["Overrides", "SourceIdentifier"];

    /// <summary>
    /// The same thing for a component, which records where it came from on itself rather than in the
    /// GameObject's block. Matched by name because there is no block to scope it to, which is safe
    /// enough: the name is the engine's own private field and a type would have to declare that exact
    /// name to be caught by it.
    /// </summary>
    private const string EditorOnlyComponentKey = "_prefabTemplateIdentity";

    /// <summary>
    /// Bring the prefab instances in a scene payload up to date with the prefabs as they stand now,
    /// rewriting <paramref name="echo"/> when any of them had fallen behind.
    /// <para/>
    /// A scene holds its objects outright rather than as references to be resolved, so an instance in
    /// one says whatever the prefab said the last time that scene was saved. A prefab edited while the
    /// scene was closed leaves it behind, and nothing brings it back on its own: opening the scene
    /// catches it up in the editor, but a build reads what is on disk, and shipping a scene nobody has
    /// opened since means shipping the old contents.
    /// <para/>
    /// Done on the copy being shipped and not written back, so a build reports what a project holds
    /// rather than quietly editing it.
    /// </summary>
    private static bool TryBringInstancesUpToDate(ref EchoObject echo, string scenePath)
    {
        // Prefabs are loaded and refreshed through shared editor state, which belongs to the main thread.
        EchoObject original = echo;
        EchoObject? updated = null;
        Core.EditorApplication.RunOnMainThread(() => updated = BringInstancesUpToDate(original, scenePath));
        if (updated == null) return false;

        echo = updated;
        return true;
    }

    private static EchoObject? BringInstancesUpToDate(EchoObject echo, string scenePath)
    {
        Runtime.Resources.SceneContent? content = null;
        try
        {
            content = Runtime.Resources.SceneContent.Read(echo);

            EchoObject before = content.Write();
            Prefabs.PrefabUtility.RefreshInstancesIn(content);
            EchoObject after = content.Write();

            return before.Equals(after) ? null : after;
        }
        catch (Exception ex)
        {
            // Shipping what the scene last saved is wrong but survivable; failing the build is not.
            Runtime.Debug.LogWarning($"[Build] Could not bring prefab instances in '{scenePath}' up to date: {ex.Message}");
            return null;
        }
        finally
        {
            content?.DisposeObjects();
        }
    }

    /// <summary>
    /// Rewrites a scene or prefab payload without its editor-only prefab data, or null to ship the
    /// cached bytes untouched.
    /// </summary>
    private static MemoryStream? TryStripEditorOnlyPrefabData(Guid guid, string cachePath)
    {
        AssetEntry? entry = EditorAssetBackend.Instance?.GetEntry(guid);
        if (entry == null) return null;
        if (entry.ImporterType is not ("SceneImporter" or "PrefabImporter")) return null;

        try
        {
            var echo = EchoObject.ReadFromBinary(new FileInfo(cachePath));
            if (echo == null) return null;

            // A scene's cache is the Scene asset, which carries the stored scene as its data.
            bool changed = false;
            if (entry.ImporterType == "SceneImporter" && echo.Get("_data") is { TagType: EchoType.Compound } sceneData)
            {
                if (TryBringInstancesUpToDate(ref sceneData, entry.Path))
                {
                    echo["_data"] = sceneData;
                    changed = true;
                }

                // Bake settings are editor data, a player never bakes.
                changed |= sceneData.Remove("LightmapBake");
            }

            changed |= StripEditorOnlyPrefabData(echo);

            // Only a prefab asset is flattened, and there every link is nested by definition since the
            // asset's own root carries none. A scene keeps all of its links: which prefab an object is
            // an instance of is observable through GameObject.PrefabAssetId, and stripping the link off
            // an instance placed inside another instance would make that read differently in a player
            // than in play mode.
            if (entry.ImporterType == "PrefabImporter")
                changed |= Importers.ImportHelper.FlattenNestedPrefabLinks(echo, insideInstance: true);
            if (!changed) return null;

            var buffer = new MemoryStream();
            using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                echo.WriteToBinary(writer);

            buffer.Position = 0;
            return buffer;
        }
        catch (Exception ex)
        {
            // Shipping the unstripped asset is correct, just larger, so this must never fail a build.
            Runtime.Debug.LogWarning($"[Build] Could not strip prefab data from '{entry.Path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Removes <see cref="s_editorOnlyPrefabKeys"/> everywhere in a serialized tree, returning whether
    /// anything was found. Prefab data nests arbitrarily deep, once per GameObject.
    /// </summary>
    internal static bool StripEditorOnlyPrefabData(EchoObject echo)
    {
        bool removed = false;

        if (echo.TagType == EchoType.Compound)
        {
            // Scoped to the prefab block rather than matched by name anywhere, so a component field
            // that happens to be called Overrides is not caught by this.
            if (echo.TryGet("Prefab", out EchoObject? link) && link.TagType == EchoType.Compound)
                foreach (string key in s_editorOnlyPrefabKeys)
                    removed |= link.Remove(key);

            removed |= echo.Remove(EditorOnlyComponentKey);

            foreach (EchoObject child in echo.Tags.Values)
                removed |= StripEditorOnlyPrefabData(child);
        }
        else if (echo.TagType == EchoType.List && echo.List != null)
        {
            foreach (EchoObject item in echo.List)
                removed |= StripEditorOnlyPrefabData(item);
        }

        return removed;
    }

    /// <summary>Copies shipped assets to output as loose files, returning the ones actually written.</summary>
    protected HashSet<Guid> CopyLooseAssets(HashSet<Guid> assets, string outputAssetsDir, BuildProgress? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(outputAssetsDir);
        var written = new HashSet<Guid>();

        foreach (Guid guid in InBuildOrder(assets))
        {
            // Per asset, because a stage is one operation and this loop is most of a large build.
            ct.ThrowIfCancellationRequested();

            using (Stream? source = OpenShippedAsset(guid))
            {
                if (source != null)
                {
                    using FileStream destination = File.Create(Path.Combine(outputAssetsDir, $"{guid}.asset"));
                    source.CopyTo(destination);
                    written.Add(guid);
                }
            }

            if (written.Count % 50 == 0)
                progress?.Log($"Copying assets... ({written.Count}/{assets.Count})");
        }

        return written;
    }

    /// <summary>
    /// Zip stores a modified time per entry, and by default that is the source file's. Two machines with
    /// identical content would then produce different archives, so every entry is stamped with the same
    /// instant. It is the zip format's own minimum, chosen only because it is a constant.
    /// </summary>
    private static readonly DateTimeOffset s_deterministicTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Packs each chunk into its own archive, splitting one that exceeds <paramref name="maxSizeMB"/>.
    /// </summary>
    /// <remarks>
    /// One archive per chunk rather than a flat split at a byte ceiling, so an archive corresponds to
    /// something real: a scene, or what several scenes share. That is what a streaming or downloadable
    /// content story needs, and it costs nothing to produce now.
    /// </remarks>
    protected HashSet<Guid> PackAssets(IReadOnlyList<AssetChunk> chunks, string outputAssetsDir, int maxSizeMB,
        BuildProgress? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputAssetsDir);

        long maxBytes = (long)maxSizeMB * 1024 * 1024;
        int total = chunks.Sum(c => c.Assets.Count);
        var packed = new HashSet<Guid>();

        foreach (AssetChunk chunk in chunks)
        {
            int part = 0;
            long size = 0;
            ZipArchive? archive = null;

            try
            {
                foreach (Guid guid in chunk.Assets)
                {
                    ct.ThrowIfCancellationRequested();

                    using Stream? source = OpenShippedAsset(guid);
                    if (source == null) continue;

                    long length = source.CanSeek ? source.Length : 0;

                    if (archive == null || size + length > maxBytes)
                    {
                        archive?.Dispose();
                        archive = ZipFile.Open(PakPath(outputAssetsDir, chunk.Name, part), ZipArchiveMode.Create);
                        part++;
                        size = 0;
                    }

                    WriteEntry(archive, source, $"{guid}.asset");
                    size += length;
                    packed.Add(guid);

                    if (packed.Count % 50 == 0)
                        progress?.Log($"Packing assets... ({packed.Count}/{total})");
                }
            }
            finally
            {
                archive?.Dispose();
            }
        }

        return packed;
    }

    /// <summary>A single part keeps the plain chunk name, so the common case reads well.</summary>
    private static string PakPath(string directory, string chunk, int part)
        => Path.Combine(directory, part == 0 ? $"{chunk}.prowlpak" : $"{chunk}_{part}.prowlpak");

    private static void WriteEntry(ZipArchive archive, Stream source, string entryName)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = s_deterministicTimestamp;

        using Stream destination = entry.Open();
        source.CopyTo(destination);
    }

    /// <summary> Returns the path to the executable produced by the build. </summary>
    public abstract string GetExecutablePath(string outputPath, BuildSettings settings);

    /// <summary>
    /// Whether the machine running the editor can execute what this build produced. Build and Run asks
    /// before launching, because handing a Mach-O binary to a Windows shell only produces a confusing
    /// error, and a cross platform build is a perfectly normal thing to want.
    /// </summary>
    public virtual bool CanRunOnHost(BuildSettings settings) => true;

    /// <summary>Every define a player's code compiles with, the game scripts included. Never PROWL_EDITOR.</summary>
    internal static string[] PlayerDefines(BuildSettings settings, BuildPipeline pipeline)
        => ["PROWL", ScriptCompiler.GetVersionDefine(), .. FinalizeDefineString(settings, pipeline).Split(';', StringSplitOptions.RemoveEmptyEntries)];

    internal static string FinalizeDefineString(BuildSettings settings, BuildPipeline pipeline)
    {
        PlatformBuildProfile profile = settings.GetOrCreateProfile(pipeline.GetType());
        var symbols = new List<string>(profile.ScriptingDefineSymbols);

        profile.ModifyDefines(symbols);

        BuildConfiguration config = settings.Config;

        // For when profiling will be implemented
        if (config == BuildConfiguration.Debug)
            symbols.Add("PROWL_PROFILING");

        return string.Join(";", symbols.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    /// <summary>
    /// Generate the asset manifest as Echo binary. Only what was actually written is listed, since a
    /// manifest naming a file the build does not contain turns a build problem into a runtime one.
    /// </summary>
    protected void GenerateManifest(string outputPath, HashSet<Guid> assets,
        List<ResourceEntry> resourcesMap, Guid defaultSceneGuid)
    {
        var root = EchoObject.NewCompound();
        root["format"] = new EchoObject(PlayerAssetBackend.ManifestFormat);
        root["defaultScene"] = new EchoObject(defaultSceneGuid.ToString());

        // Enough per asset that a player knows what a GUID is, how big it is and what it loads with,
        // without opening a single file.
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        var assetsTag = EchoObject.NewCompound();
        foreach (Guid guid in InBuildOrder(assets))
        {
            var item = EchoObject.NewCompound();
            item["file"] = new EchoObject($"{guid}.asset");
            if (db != null)
            {
                (string? typeName, Guid[]? hard, Guid[]? soft) = db.GetManifestInfo(guid);
                item["path"] = new EchoObject(db.GetAssetPath(guid) ?? "");
                item["type"] = new EchoObject(typeName);
                item["size"] = new EchoObject(db.GetEstimatedSize(guid));
                item["hard"] = GuidList(hard.Where(assets.Contains));
                item["soft"] = GuidList(soft.Where(assets.Contains));
                if (db.TryGetParentGuid(guid, out Guid parent)) item["parent"] = new EchoObject(parent.ToString());
            }
            assetsTag[guid.ToString()] = item;
        }
        root["assets"] = assetsTag;

        // Kept in the order collected, since that order decides which asset wins a shared load path.
        var resTag = EchoObject.NewList();
        foreach (ResourceEntry resource in resourcesMap.Where(r => assets.Contains(r.Guid)))
        {
            var item = EchoObject.NewCompound();
            item["path"] = new EchoObject(resource.LoadPath);
            item["guid"] = new EchoObject(resource.Guid.ToString());
            item["type"] = new EchoObject(resource.TypeName);
            resTag.ListAdd(item);
        }
        root["resources"] = resTag;

        root.WriteToBinary(new FileInfo(outputPath));
    }

    private static EchoObject GuidList(IEnumerable<Guid> guids)
    {
        var list = EchoObject.NewList();
        foreach (Guid guid in guids) list.ListAdd(new EchoObject(guid.ToString()));
        return list;
    }

    /// <summary>Export only build-relevant project settings into a single Zstandard-compressed Echo binary file.</summary>
    /// <remarks>
    /// Keyed by the settings type, not the category's display label: see
    /// <see cref="PlayerSettingsFiles"/> for why, and for the list this checks itself against.
    /// </remarks>
    protected void ExportSettings(IBuildContext context, string outputPath, BuildProgress? progress)
    {
        progress?.Log("Exporting settings...");

        var root = EchoObject.NewCompound();
        var written = new HashSet<string>(StringComparer.Ordinal);

        // Serialize the live (in-memory) settings instances. The in-memory registry is the source
        // of truth at build time. TypeMode.None keeps each entry a flat compound keyed by field name
        // so the player (PlayerSettingsLoader) can read it without referencing the settings types.
        foreach (EditorRegistries.SettingsEntry entry in EditorRegistries.SettingsEntries.OrderBy(e => e.Type.Name, StringComparer.Ordinal))
        {
            if (!entry.ExportToBuild) continue;

            try
            {
                root[entry.Type.Name] = Serializer.Serialize(entry.Type, entry.Instance, TypeMode.None);
                written.Add(entry.Type.Name);
            }
            catch (Exception ex)
            {
                Report(context, "PB2002", $"Failed to export setting '{entry.Name}': {ex.Message}");
            }
        }

        PlayerSettingsLoader.Write(root, outputPath);

        foreach (string expected in Runtime.PlayerSettingsFiles.All.Where(name => !written.Contains(name)))
            Report(context, "PB2003",
                $"The player reads '{expected}' and nothing exported it. Those settings will fall back to defaults.");
    }

    private static void Report(IBuildContext context, string code, string message)
        => context.Report(new BuildIssue
        {
            Severity = BuildSeverity.Warning,
            Code = code,
            Message = message,
            Stage = BuildStage.ExportSettings,
        });

    /// <summary>
    /// Runs the dotnet CLI, streaming its output and reporting any diagnostic it emits.
    /// </summary>
    /// <param name="onDiagnostic">
    /// Receives each parsed diagnostic with its code, file and line. Diagnostics are recognised by
    /// MSBuild's canonical format rather than by searching for a substring, which is why the process is
    /// pinned to an invariant UI language: the severity words are localised otherwise.
    /// </param>
    protected static async Task<(int exitCode, string stdout, string stderr)> RunDotnetAsync(
        string arguments,
        BuildProgress? progress = null,
        Action<BuildIssue>? onDiagnostic = null,
        BuildStage stage = default,
        CancellationToken cancellation = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach ((string? key, string? value) in MSBuildDiagnostics.InvariantEnvironment)
            psi.Environment[key] = value;

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start dotnet process.");

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        // Stream output line-by-line so the UI can show live progress
        var stdoutTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                stdoutBuilder.AppendLine(line);

                if (MSBuildDiagnostics.TryParse(line, stage, out BuildIssue? diagnostic))
                {
                    onDiagnostic?.Invoke(diagnostic);
                    progress?.Log(line, diagnostic.Severity == BuildSeverity.Error
                        ? Runtime.LogSeverity.Error
                        : Runtime.LogSeverity.Warning);
                }
                else
                {
                    progress?.Log(line, line.Contains("Build succeeded", StringComparison.Ordinal)
                        ? Runtime.LogSeverity.Success
                        : Runtime.LogSeverity.Normal);
                }
            }
        }, cancellation);

        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                stderrBuilder.AppendLine(line);
                progress?.Log(line, Runtime.LogSeverity.Error);
            }
        }, cancellation);

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            // On cancellation the awaits above throw before we get here, so the kill must live in a
            // finally - otherwise the dotnet/MSBuild process tree is orphaned and keeps running.
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }

        return (process.ExitCode, stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

}
