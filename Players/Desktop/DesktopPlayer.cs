// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;
using System.Reflection;

using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Player;

/// <summary>The game loop of a built desktop player, configured entirely from its manifest.</summary>
public sealed class DesktopPlayer : Game, IDisposable
{
    private readonly PlayerManifest _manifest;
    private PlayerAssetBackend? _assets;

    public DesktopPlayer(PlayerManifest manifest)
    {
        _manifest = manifest;
        // Before the graphics device opens, which modules configure.
        LoadGameAssemblies();
    }

    public override void InitializeWindow(string title, int width, int height)
    {
        WindowState startState = _manifest.Fullscreen
            ? WindowState.Fullscreen
            : _manifest.WindowMaximized
                ? WindowState.Maximized
                : WindowState.Normal;

        Window.InitWindow(title, width, height, startState);
    }

    public override void Initialize()
    {
        Application.IsPlaying = true;
        Application.IsEditor = false;
        Application.DataPath = AppContext.BaseDirectory;

        // Safe here rather than in Install: by now the engine assembly is loaded, so naming it costs
        // nothing. Doing it earlier would force the load before the resolver could serve it.
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
            typeof(Game).Assembly, NativeLibraryResolver.ResolveForImport);

        // Built-in assets first: anything loaded after this may reference them.
        BuiltInAssets.Initialize();

        var backend = new PlayerAssetBackend(_manifest.Packaging, "Content");
        AssetDatabase.Backend = backend;
        _assets = backend;

        string settingsDir = Path.Combine(Application.DataPath, "Content", "Settings");

        // Before anything loads, so the scene wakes up with the project's settings and XR already running. Physics
        // settings reach the scene as it loads.
        PlayerSettingsLoader.Apply(settingsDir);

        SceneBuild.Set(_manifest.Scenes
            .Select(id => Guid.TryParse(id, out Guid guid) ? AssetDatabase.Get<SceneAsset>(guid) : null)
            .Where(scene => scene.IsValid())!);

        // Blocks until the scene and everything it uses is loaded, and activates it before the first frame, so the
        // first frame shows all of it.
        if (AssetDatabase.Get<SceneAsset>(_manifest.DefaultSceneGuid) is { IsMissing: false } scene)
            scene.Load().Wait();
        else
            Debug.LogError($"[Player] Failed to load the default scene {_manifest.DefaultSceneGuid}.");
    }

    private void LoadGameAssemblies()
    {
        // The game is compiled into the player, so each one is found by name.
        foreach (string name in _manifest.AssemblyLoadOrder)
        {
            try { EngineModules.Register(Assembly.Load(new AssemblyName(name))); }
            catch (Exception e) { Debug.LogWarning($"[Player] Game assembly {name} is not in this build: {e.Message}"); }
        }
    }

    /// <summary>
    /// Closes the pak archives the backend holds open, once the game loop returns. The backend goes with
    /// it, so a late asset lookup during shutdown finds nothing rather than reading through a disposed archive.
    /// </summary>
    public void Dispose()
    {
        if (ReferenceEquals(AssetDatabase.Backend, _assets))
            AssetDatabase.Backend = null;

        _assets?.Dispose();
        _assets = null;
    }
}
