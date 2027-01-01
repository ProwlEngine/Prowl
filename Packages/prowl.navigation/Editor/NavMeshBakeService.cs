// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Echo;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;

[assembly: EngineModule(typeof(Prowl.Editor.Navigation.NavMeshBakeModule))]

namespace Prowl.Editor.Navigation;

internal sealed class NavMeshBakeModule : EngineModule
{
    // A script reload replaces the type of the bake's result, so a bake can't carry on through one.
    public override void Shutdown()
    {
        NavMeshBakeService bake = NavMeshBakeService.Instance;
        if (!bake.IsBaking) return;
        bake.Cancel();
        Runtime.Debug.LogWarning("[Navigation] The navmesh bake was cancelled, as scripts are reloading or the editor is closing.");
    }

    public override void BeginFrame()
    {
        using (FrameStats.Navigation.Scope())
            NavMeshBakeService.Instance.Poll();
    }
}

/// <summary>
/// Bakes a <see cref="NavMeshSurface"/> in the background and saves the result as a <c>.navmesh</c>
/// asset in a SceneName_navmesh folder beside the scene, then assigns it to the surface. One bake runs
/// at a time.
/// </summary>
public sealed class NavMeshBakeService
{
    public static NavMeshBakeService Instance { get; } = new();

    /// <summary>One bake as the status bar shows it.</summary>
    private sealed class BakeTask(NavMeshBakeService service, string surfaceName) : IBackgroundTask, ITaskCancellation
    {
        private int _seconds = -1;
        private string _status = "";

        public string Title { get; } = Loc.Get("nav.task_bake");

        public string Status
        {
            get
            {
                // Read every frame, so it's only built again when the seconds change.
                int seconds = (int)service.Elapsed.TotalSeconds;
                if (seconds != _seconds)
                {
                    _seconds = seconds;
                    _status = Loc.Get("nav.task_bake_status", new { name = surfaceName, seconds });
                }
                return _status;
            }
        }

        public float Progress => -1f;
        public string Icon => EditorIcons.Map;
        public bool IsRunning => !IsDone;
        public bool IsDone => !ReferenceEquals(service._shownTask, this);
        public ITaskCancellation? Cancellation => this;
        public bool CanCancel => !IsDone;
        public string CancelTooltip { get; } = Loc.Get("nav.task_bake_cancel");
        public void Cancel() => service.Cancel();
    }

    private BakeTask? _shownTask;
    private NavMeshSurface? _surface;
    private Task<NavMeshData?>? _task;
    private CancellationTokenSource? _cancellation;
    private readonly Stopwatch _timer = new();

    public bool IsBaking => _task != null;
    public string Status { get; private set; } = "Idle";

    /// <summary>The surface the in-flight bake belongs to, or null when idle.</summary>
    public NavMeshSurface? TargetSurface => _surface;

    public TimeSpan Elapsed => _timer.Elapsed;

    /// <summary>Collect the surface's geometry and start voxelizing it off the main thread. False while another bake runs.</summary>
    public bool Start(NavMeshSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (IsBaking) return false;

        _surface = surface;
        _cancellation = new CancellationTokenSource();
        _task = surface.BuildNavMeshAsync(_cancellation.Token);
        _timer.Restart();
        Status = "Baking";
        _shownTask = new BakeTask(this, surface.GameObject.Name);
        BackgroundTasks.Add(_shownTask);
        return true;
    }

    /// <summary>Call once per editor frame. Saves and assigns the result once the build finishes.</summary>
    public void Poll()
    {
        if (_task == null || !_task.IsCompleted) return;

        Task<NavMeshData?> task = _task;
        NavMeshSurface? surface = _surface;
        Cleanup();

        if (task.IsFaulted)
        {
            Status = "Failed";
            Runtime.Debug.LogException($"[Navigation] Bake failed", task.Exception!.GetBaseException());
            return;
        }
        if (surface.IsNotValid())
        {
            Status = "Discarded";
            Runtime.Debug.LogWarning("[Navigation] The surface was destroyed while its navmesh baked; the result was discarded.");
            return;
        }
        if (task.Result.IsNotValid())
        {
            Status = "Nothing to bake";
            Runtime.Debug.LogWarning($"[Navigation] Bake of '{surface.GameObject.Name}' produced no walkable geometry.");
            return;
        }

        Status = Save(surface, task.Result) ? "Done" : "Failed";
    }

    public void Cancel()
    {
        if (_task == null) return;
        _cancellation!.Cancel();
        Cleanup();
        Status = "Cancelled";
    }

    private void Cleanup()
    {
        _timer.Stop();
        _cancellation?.Dispose();
        _cancellation = null;
        _task = null;
        _shownTask = null;
        _surface = null;
    }

    /// <summary>Unregister and drop the surface's baked data reference. The .navmesh file is left on disk.</summary>
    public static void Clear(NavMeshSurface surface)
    {
        Core.Undo.RecordObject(surface, "Clear NavMesh");
        surface.NavMeshData = null;
        surface.RefreshRegistration();
    }

    /// <summary>Write <paramref name="data"/> over the surface's asset (or a new one), import it and assign it.</summary>
    internal static bool Save(NavMeshSurface surface, NavMeshData data)
    {
        try
        {
            EditorAssetBackend? db = EditorAssetBackend.Instance;
            string fileRel = BakePath(surface);
            if (EditorAssetBackend.RefusesWrite(fileRel)) return false;
            string fileAbs = Project.Current!.GetAbsolutePath(fileRel);
            string? dirAbs = Path.GetDirectoryName(fileAbs);
            if (!string.IsNullOrEmpty(dirAbs))
                Directory.CreateDirectory(dirAbs);
            data.Name = Path.GetFileNameWithoutExtension(fileRel);
            Serializer.Serialize(typeof(object), data).WriteToBinary(new FileInfo(fileAbs));

            Guid guid = db.ImportFile(fileRel);
            if (guid == Guid.Empty)
            {
                Runtime.Debug.LogError($"[Navigation] Failed to import baked navmesh at {fileRel}.");
                return false;
            }

            surface.NavMeshData = AssetDatabase.Get<NavMeshData>(guid);
            surface.RefreshRegistration();
            Core.EditorUtility.SetDirty(surface);
            Runtime.Debug.Log($"[Navigation] Baked navmesh saved to {fileRel} ({data.CacheLayers.Count} cache layers).");
            return true;
        }
        catch (Exception e)
        {
            Runtime.Debug.LogException($"[Navigation] Saving the baked navmesh failed", e);
            return false;
        }
    }

    /// <summary>Reuses the assigned asset's path, found by guid, so a file the user renamed is rebaked in
    /// place rather than orphaned beside a freshly named one. An asset another surface in the scene
    /// also references (a duplicated surface) is never overwritten: the bake gets a file of its own.</summary>
    internal static string BakePath(NavMeshSurface surface)
    {
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        HashSet<Guid> othersAssets = OtherSurfaceAssets(surface);

        Guid assignedGuid = surface.NavMeshData is { } assignedData ? assignedData.AssetID : Guid.Empty;
        string? assigned = db.GuidToPath(assignedGuid);
        // A navmesh in a locked folder (a package's) is left as it is, and the bake goes beside the scene instead.
        if (!string.IsNullOrEmpty(assigned) && !othersAssets.Contains(assignedGuid) && !FolderLock.IsLocked(assigned, out _))
            return assigned;

        (string folder, string name) = DefaultBakeName(surface);
        for (int n = 1; ; n++)
        {
            string path = $"{folder}/{name}{(n == 1 ? "" : $" {n}")}.navmesh";
            if (!othersAssets.Contains(db.PathToGuid(path)))
                return path;
        }
    }

    private static HashSet<Guid> OtherSurfaceAssets(NavMeshSurface surface)
    {
        HashSet<Guid> assets = [];
        Scene? scene = surface.GameObject.Scene;
        if (scene.IsNotValid()) return assets;

        foreach (GameObject go in scene.Objects)
            foreach (NavMeshSurface other in go.GetComponents<NavMeshSurface>())
                if (!ReferenceEquals(other, surface) && other.NavMeshData is { IsFromDatabase: true } shared)
                    assets.Add(shared.AssetID);
        return assets;
    }

    // The agent type id is in the name because names alone can collide: they are deduplicated
    // case sensitively and Sanitize folds path separators.
    private static (string Folder, string Name) DefaultBakeName(NavMeshSurface surface)
    {
        // Beside the surface's own scene, which with several open is not always the active one.
        string sceneRel = surface.GameObject.Section?.Source is { } source && source.IsValid() ? source.AssetPath : "";
        string sceneDir = string.IsNullOrEmpty(sceneRel) ? "" : (Path.GetDirectoryName(sceneRel) ?? "").Replace('\\', '/');
        string sceneName = string.IsNullOrEmpty(sceneRel) ? "Scene" : Path.GetFileNameWithoutExtension(sceneRel);
        string folderRel = (string.IsNullOrEmpty(sceneDir) ? "" : sceneDir + "/") + sceneName + "_navmesh";
        string agentType = NavMeshAgentTypes.GetName(surface.AgentTypeId);
        return (folderRel, Sanitize($"{sceneName} NavMesh ({agentType} {surface.AgentTypeId.Value})"));
    }

    private static string Sanitize(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrEmpty(name) ? "NavMesh" : name;
    }
}
