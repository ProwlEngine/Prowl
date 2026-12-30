using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Prowl.Editor.Core.Diagnostics;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.PropertyEditors;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.Editor.Thumbnails;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.Core;

/// <summary> The editor application, the main entry point for the Prowl editor. Extends Game and manages the editor window, panels, play mode, asset pipeline, and UI lifecycle. </summary>
public partial class EditorApplication : Game
{
    /// <summary> Gets the singleton EditorApplication instance. Set during Initialize(). </summary>
    public static EditorApplication? Instance { get; private set; }

    /// <summary>The editor's PropertyGrid configuration (drawers, handlers, callbacks).</summary>
    public static OrigamiUI.PropertyGridConfig PropertyGridConfig { get; private set; } = null!;

    private DockSpace _dockSpace = null!;
    private bool _sceneGizmosDrawn;
    private PanelMaximizer _panelMaximizer = null!;

    /// <summary>The dock every panel lives in.</summary>
    public DockSpace DockSpace => _dockSpace;

    /// <summary>Raised as play mode starts, before its scene loads. Hook it up from [InitializeOnLoad].</summary>
    public static event Action? EnteringPlayMode;

    /// <summary>Raised as play mode stops, before its scene is destroyed. Hook it up from [InitializeOnLoad].</summary>
    public static event Action? ExitingPlayMode;

    /// <summary>Drops what scripts and packages hooked up, before their assemblies unload.</summary>
    internal static void ClearHooks()
    {
        EnteringPlayMode = null;
        ExitingPlayMode = null;
        s_panelFactories.Clear();
    }

    private static readonly Dictionary<string, Func<DockPanel?>> s_panelFactories = [];

    /// <summary>Sets how a saved layout gets back a panel with no default constructor, null to leave it out. Register from [InitializeOnLoad].</summary>
    public static void RegisterPanelFactory(Type panelType, Func<DockPanel?> create) => s_panelFactories[panelType.FullName!] = create;

    /// <summary>Maximizes docked panels over the rest of the layout, and brings the layout back.</summary>
    internal PanelMaximizer Maximizer => _panelMaximizer;

    private GUI.NebulaBackground? _nebula;
    private readonly GUI.ProjectIntro _intro = new();
    private bool _launcherWasOpen = true;
    private bool _wasFocused = true;
    private bool _wasCliActive;
    // A project's scene is queued here and opened by the frame loop once its scripts have been built.
    private bool _sceneLoadPending;

    /// <summary>Whether the project's first scene, or play only start, is still waiting to open.</summary>
    public bool SceneLoadPending => _sceneLoadPending;

    /// <summary>Whether a project is opening, and has no scene to edit or play yet.</summary>
    public static bool IsOpeningProject => Instance is { _sceneLoadPending: true };

    /// <summary>Whether the splash is over the editor.</summary>
    public static bool IsSplashShown => Instance is { } app && app._intro.IsPlaying;

    private bool _toldAwaitingRestore;
    private bool _quitRequested;
    private IDisposable? _origamiScope;

    private string? _curDefaultFont;
    private string? _curDefaultBoldFont;
    private string? _curMonoFont;

    // Play mode state
    private object? _savedEditUndo;
    private List<(Asset Asset, MemoryCopy Copy)> _dirtyAssetCopies = [];
    private int _lastFocusedElement;
    private Selection.Snapshot? _savedSelection;
    private int _savedActiveTabIndex = -1;
    private DockNode? _savedActiveTabNode;
    private bool _maximizedForPlay; // play mode maximized the Game view, so stopping restores the layout
    private DockPanel? _maximizedBeforePlay; // the panel the user had maximized when play started, maximized again on stop


    /// <summary> Initializes the editor window with the given title, width and height, restoring saved position and maximization state from EditorSettings. </summary>
    public override void InitializeWindow(string title, int width, int height)
    {
        // Set before the window is created, since Window reads it to pick editor or game window behaviour.
        Application.IsEditor = true;
        Application.IsPlaying = false;

        EditorSettings instance = EditorSettings.Instance;

        // Before the window, so the swapchain is created in this mode. ApplyFramePacing setting it later would remake
        // the swapchain, and with it pay the first present's cost of a few hundred milliseconds a second time.
        Application.VSync = EditorVSync(instance);

        // Initialize the window.
        Window.InitWindow(title, width, height, instance.WindowMaximized ? WindowState.Maximized : WindowState.Normal);
        Window.Position = new Int2(
            instance.WindowX > 0 ? instance.WindowX : Window.Position.X,
            instance.WindowY > 0 ? instance.WindowY : Window.Position.Y);
    }

    /// <summary>The edit world, empty until a project's scene opens, so panels always have a world to show.</summary>
    protected override Scene CreateMainWorld()
    {
        Scene edit = Scene.CreateScene("Untitled", SceneMode.Edit);
        edit.Activate();
        EditorSceneManager.EditWorld = edit;
        return edit;
    }

    // The game view draws and feeds the presented worlds, never the editor window.
    protected override bool PresentsWorlds => false;

    /// <summary> Initializes the editor: sets the singleton instance, loads fonts and settings, initializes the dock space, localization, registries, menus, and the PropertyGrid config. Opens a project if one was provided via --project, otherwise shows the project launcher. </summary>
    public override void Initialize()
    {
        Instance = this;

        // Gameplay asking to quit stops play mode. Deferred to the GUI phase so the play scene is not torn down mid Update.
        Application.QuitHandler = () => _quitRequested = true;

        // Read while the rest of the editor starts up. Only a theme that names an installed font waits for them before then.
        BeginLoadingSystemFonts();

        InitializeFont();

        Resize(Window.Size.X, Window.Size.Y);

        // Load Font Awesome as fallback fonts for icons. Keep the FontFile handles so icons can also
        // be drawn in a chosen weight directly (e.g. an outline vs filled star), independent of the
        // fallback resolution order.
        EditorTheme.FontIconOutline = LoadFallbackFont("Prowl.Editor.Resources.fa-regular-400.ttf");
        EditorTheme.FontIconSolid = LoadFallbackFont("Prowl.Editor.Resources.fa-solid-900.ttf");

        // Load editor settings (global, persists across projects)
        _ = EditorSettings.Instance; // triggers load + ApplyTheme
        Preferences.WatchFiles();

        ApplyFramePacing();

        _dockSpace = new DockSpace(CreateDefaultLayout());
        _panelMaximizer = new PanelMaximizer(_dockSpace);

        // Open windows and the selection keep what they show loaded, through their fields like a scene's objects.
        AssetDatabase.WalkingRoots += WalkEditorRoots;
        AssetDatabase.WalkingRoots += Undo.VisitResidents;
        Runtime.Resources.Scene.Loaded += Undo.OnSectionLoaded;

        // If launched with --project arg, open the project and load assemblies
        // BEFORE registries scan so user types are visible to all registries
        bool projectAlreadyInitialized = false;
        bool outdatedStartupProject = false;
        string startupError = "No project was given to open.";
        int startupExitCode = 1;
        LogHistory.EnsureSubscribed(); // Before anything about the project is logged, such as migration warnings
        if (Program.StartupProjectPath != null)
        {
            try
            {
                var project = Project.Open(Program.StartupProjectPath);
                if (Program.Migrate is { } backup && project.NeedsMigration)
                    Migration.ProjectMigration.Migrate(project, backup);

                outdatedStartupProject = project.NeedsMigration || project.IsFromNewerEngine;
                if (project.IsFromNewerEngine)
                {
                    startupError = $"'{project.Name}' was saved with a newer version of Prowl ({project.Version}) than this editor ({Project.CurrentVersion}). Update the editor to open it.";
                }
                else if (project.NeedsMigration)
                {
                    startupError = $"'{project.Name}' needs migrating. Open it in the editor first, or pass --migrate (with --no-backup to keep no backup).";
                    startupExitCode = Cli.CliProtocol.NeedsMigrationExitCode;
                }
                else
                {
                    project.SetActive();

                    // Load user script assemblies before registry scanning, unless the startup compile will replace them
                    if (!Program.LoadedEarly) ScriptAssemblyManager.LoadAssembliesOrDefer(project);

                    // RequestStartupCompile skips the debounce time entirely and starts the compile process right away.
                    // This is crucial since without assemblies correctly compiled the scene would load in with broken
                    // references, which require correct script data to be in
                    ScriptAssemblyManager.RequestRecompile(true);

                    projectAlreadyInitialized = true;
                    Window.Title = $"Prowl Editor - {project.Name}";
                }
            }
            catch (Exception ex)
            {
                startupError = $"Could not open '{Program.StartupProjectPath}': {ex.Message}";
                Runtime.Debug.LogError(startupError);
            }
        }

        // Initialize localization
        Prowl.Rosetta.Loc.Configure(cfg => cfg
            .SetFallbackLocale("en")
            .AddProvider(new EmbeddedResourceProvider(
                System.Reflection.Assembly.GetExecutingAssembly(), "Prowl.Editor.Resources.Locale"))
            .AddProvider(PackageLocales.Instance)
            .SetLocale(EditorSettings.Instance.Locale)
            .OnMissingKey(Prowl.Rosetta.MissingKeyBehavior.ReturnKey)
        );

        EditorRegistries.Initialize();

        // CJK and other international fallback fonts from the system, for localization. After the registry scan, so the
        // system fonts have been read on a worker thread by now. Nothing has drawn any text yet.
        LoadSystemFallbackFonts();

        // Cursor lock toasts
        Input.OnCursorLocked += () =>
            Toasts.Show(Loc.Get("toast.cursor_locked"), Loc.Get("toast.cursor_locked_msg"), ToastType.Info);
        Input.OnCursorLockFailed += () =>
            Toasts.Show(Loc.Get("toast.cursor_lock_failed"), Loc.Get("toast.cursor_lock_failed_msg"), ToastType.Warning);

        if (projectAlreadyInitialized)
        {
            // LoadAssembliesOrDefer/LoadAssemblies triggers EditorRegistries.Initialize via ScriptCompiler.EditorDefines -> GetSettings<CSharpSettings>() before script assemblies load.
            ReinitializeRegistries();

            // Missing packages are restored in the background from the first frame, not before the project opens.
            Packages.EditorPackageHost.AttachTo(Project.Current!);

            // Initialize asset database for the already-opened project
            var db = new EditorAssetBackend(Project.Current!);
            db.Initialize();

            if (Program.PlayMode)
            {
                SetDockLayout(DockNode.Leaf(new GameViewPanel()));
                Window.Title = Project.Current!.Name;
            }
            else if (LoadDockLayout() is { } savedLayout)
            {
                SetDockLayout(savedLayout);
            }

            // Rather than loading the scene here, we queue it: the frame loop opens it once the startup compile settles,
            // so the scene is never read against types that have not been built yet.
            _sceneLoadPending = true;

            // Skip launcher and intro animation entirely
            ProjectLauncher.Close();
            _launcherWasOpen = false;
            _intro.StartWithoutLauncher(waitForRestore: !Program.PlayMode && Packages.EditorPackageHost.WillRestore); // its packages still have to load
        }
        else if (Program.PlayMode || Program.StartedFromCli) // The CLI would wait on the launcher, which it can't use
        {
            ExitWithStartupError(startupError, startupExitCode);
        }
        else
        {
            RegisterMenus();
            // Start with the project launcher, which asks before migrating a project from another version
            ProjectLauncher.Initialize();
            if (outdatedStartupProject)
                ProjectLauncher.TryOpenProject(Program.StartupProjectPath!);
        }

        // Initialize status bar log tracking
        InitializeStatusBar();

        // Build the editor's PropertyGrid config
        PropertyGridConfig = new OrigamiUI.PropertyGridConfig();
        OrigamiUI.BuiltInFieldDrawers.Register(PropertyGridConfig.Drawers);
        RangeSliderDrawer.Register(PropertyGridConfig.Drawers); // wraps the built-in float/int drawers
        PropertyGridConfig.Drawers.Register<SortingLayer>(new Projects.Settings.SortingLayerDrawer());
        BuiltInAttributeHandlers.Register(PropertyGridConfig.Handlers);
        PropertyGridConfig.OnBeginRoot = Undo.InspectorBaseline;
        PropertyGridConfig.OnFieldChanged = target =>
        {
            var eo = target as Runtime.EngineObject;
            if (eo.IsValid())
            {
                try { eo.OnValidate(); }
                catch (Exception ex) { Debug.LogException($"OnValidate threw on {eo.GetType().Name}", ex); }
            }

            // Record the edit against the prefab it belongs to as it happens, rather than relying on
            // something drawing this object again later.
            PrefabUtility.NotifyEdited(target);
            Undo.InspectorChanged(target);
        };
        PropertyGridConfig.OnBeforeDrawField = (fieldType, value) =>
        {
            if (typeof(Runtime.EngineObject).IsAssignableFrom(fieldType))
                EngineObjectPropertyEditor.SetFieldType(fieldType);
            InspectorNameEnumDrawer.EnsureRegistered(PropertyGridConfig.Drawers, fieldType);
        };
        PropertyGridConfig.DrawTypePicker = (paper, id, baseType, currentValue, onChange) =>
        {
            Type[] types = [.. EditorUtils.GetAllTypes()
                .Where(t => baseType.IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                .Take(20)];

            if (types.Length == 0) return;

            Type? currentType = currentValue?.GetType();
            int selectedIndex = currentType != null ? Array.IndexOf(types, currentType) + 1 : 0;
            string[] names = [.. types.Select(t => t.Name).Prepend("(null)")];

            OrigamiUI.Origami.Dropdown(paper, $"{id}_dd", selectedIndex,
                idx =>
                {
                    if (idx == 0) onChange(null);
                    else if (idx >= 1 && idx <= types.Length) onChange(Activator.CreateInstance(types[idx - 1]));
                }, names).Show();
        };
        PropertyGridConfig.FallbackFieldDrawer = (paper, id, label, fieldType, value, onChange, depth) =>
        {
            if (typeof(Runtime.EngineObject).IsAssignableFrom(fieldType))
                EngineObjectPropertyEditor.SetFieldType(fieldType);
            PropertyEditor? editor = EditorRegistries.GetPropertyEditor(fieldType);
            if (editor != null)
            {
                editor.OnGUI(paper, id, label, value, onChange, depth);
                return true;
            }
            return false;
        };
        // A collection element is a "simple" (one-line object-picker row) rather than an expanded
        // per-element foldout when the host has a single-control editor for it - the same set the
        // FallbackFieldDrawer above handles: EngineObject-derived types (GameObject, Material, ...) and
        // AssetRef<T>. Without this, e.g. GameObject[] renders each element's internal fields instead.
        PropertyGridConfig.IsSimpleFieldType = fieldType => EditorRegistries.GetPropertyEditor(fieldType) != null;

        // Register save handlers
        EditorUtility.RegisterSaveHooks();
        // The prefab being edited is written on every save, but only named in the toast when it had changes. Scenes are
        // written when dirty, and an untitled one asks for a path, never during an auto save.
        SaveManager.OnSave += () =>
        {
            if (Application.IsPlaying) return null;
            if (IsolatedWorld.Current is { } session)
            {
                bool changed = session.IsDirty;
                return session.Save() && changed ? session.SaveLabel : null;
            }

            List<string> saved = [];
            OpenScene? untitled = null;
            foreach (OpenScene scene in EditorSceneManager.OpenScenes.ToArray())
            {
                if (!scene.IsDirty || !scene.IsLoaded) continue;
                if (scene.Path == null) untitled ??= scene;
                else if (EditorSceneManager.Save(scene)) saved.Add(EditorSceneManager.LabelOf(scene));
            }
            // Every titled scene saves first, then the first untitled one asks for a path.
            if (untitled != null && !SaveManager.IsAutoSave) PromptSaveAs(untitled, SaveManager.TakeAfterSaveAs());
            return saved.Count == 0 ? null : string.Join(", ", saved);
        };
        Runtime.Debug.OnLog += PauseOnLog;
        SaveManager.CollectUnsaved += unsaved =>
        {
            if (IsolatedWorld.Current is { IsDirty: true } session) unsaved.Add(session.SaveLabel);
            foreach (OpenScene scene in EditorSceneManager.OpenScenes)
                if (scene.IsDirty) unsaved.Add(EditorSceneManager.LabelOf(scene));
        };
        Window.CloseRequested = () =>
        {
            if (Program.PlayMode || SaveManager.Unsaved().Count == 0) return true;
            SaveManager.ConfirmUnsaved(() => Window.Stop(force: true));
            return false;
        };
        SaveManager.OnSave += () =>
        {
            if (Project.Current != null && !Application.IsPlaying) SaveProjectState();
            return null;
        };

        // Attach to the window events to save the position and state of the window
        Window.Move += (position) =>
        {
            if (Program.PlayMode) return;
            EditorSettings.Instance.WindowX = position.X;
            EditorSettings.Instance.WindowY = position.Y;

            EditorSettings.Instance.Save();
        };

        Window.Resize += (size) =>
        {
            if (Program.PlayMode) return;
            EditorSettings.Instance.WindowWidth = size.X;
            EditorSettings.Instance.WindowHeight = size.Y;
            EditorSettings.Instance.Save();
        };

        Window.StateChanged += (state) =>
        {
            if (Program.PlayMode) return;
            EditorSettings.Instance.WindowMaximized = state == WindowState.Maximized;

            EditorSettings.Instance.Save();
        };

        Window.FileDrop += ExternalAssetDrop.Enqueue;
    }

    /// <summary>The family name of the bundled UI font. Any other font name is a system font family or a font file path.</summary>
    public const string BundledFontName = "Geist";

    /// <summary>The regular, bold, italic and bold italic faces of a monospace font.</summary>
    public readonly record struct MonoFontFaces(Scribe.FontFile? Regular, Scribe.FontFile? Bold, Scribe.FontFile? Italic, Scribe.FontFile? BoldItalic);

    /// <summary>The family name of the bundled monospace font.</summary>
    public const string BundledMonoFontName = "JetBrains Mono";

    private Scribe.FontFile? _geistRegular, _geistMedium, _geistSemiBold, _geistBold, _jetBrainsMono, _jetBrainsMonoMedium;
    private Scribe.FontFile[]? _systemFonts;
    private Task<Scribe.FontFile[]>? _systemFontsLoading;
    private readonly Dictionary<string, Scribe.FontFile?> _fileFonts = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Every font installed on this machine, read once, by a worker thread as the editor starts up.</summary>
    public IReadOnlyList<Scribe.FontFile> SystemFonts
        => _systemFonts ??= _systemFontsLoading?.GetAwaiter().GetResult() ?? [.. PaperInstance.EnumerateSystemFonts()];

    /// <summary>Starts reading the installed fonts on a worker thread. This reads every font file, which takes a fifth of a second or so.</summary>
    private void BeginLoadingSystemFonts()
    {
        // The enumeration is lazy, so nothing is read here. It only touches the files, never the Paper instance.
        IEnumerable<Scribe.FontFile> fonts = PaperInstance.EnumerateSystemFonts();
        _systemFontsLoading = Task.Run(() => fonts.ToArray());
    }

    /// <summary> Loads the editor fonts and resolves the UI, bold and mono fonts from the theme's font names, then syncs the Origami theme. Does nothing when the names have not changed. </summary>
    public void InitializeFont()
    {
        if (_geistRegular == null)
        {
            _geistRegular = LoadBundledFont("Geist-Regular.ttf");
            _geistMedium = LoadBundledFont("Geist-Medium.ttf");
            _geistSemiBold = LoadBundledFont("Geist-SemiBold.ttf");
            _geistBold = LoadBundledFont("Geist-Bold.ttf");
            _jetBrainsMono = LoadBundledFont("JetBrainsMono-Regular.ttf");
            _jetBrainsMonoMedium = LoadBundledFont("JetBrainsMono-Medium.ttf");
            EditorTheme.FontDisplay = LoadBundledFont("SpaceGrotesk-Bold.ttf");
            EditorTheme.FontLogo = LoadBundledFont("Audiowide-Regular.ttf");
        }
        else if (_curDefaultFont == EditorTheme.DefaultFontName && _curDefaultBoldFont == EditorTheme.DefaultBoldFontName
                 && _curMonoFont == EditorTheme.MonoFontName)
            return;

        Scribe.FontFile? ui = FindFont(EditorTheme.DefaultFontName, BundledFontName, Scribe.FontStyle.Regular);
        Scribe.FontFile? bold = FindFont(EditorTheme.DefaultBoldFontName, BundledFontName, Scribe.FontStyle.Bold);

        EditorTheme.DefaultFont = ui ?? _geistRegular;
        EditorTheme.FontMedium = ui ?? _geistMedium;
        EditorTheme.DefaultBoldFont = bold ?? _geistBold;
        EditorTheme.FontSemiBold = bold ?? _geistSemiBold;
        MonoFontFaces mono = MonoFaces(EditorTheme.MonoFontName);
        EditorTheme.FontMono = mono.Regular;
        EditorTheme.FontMonoBold = mono.Bold;
        EditorTheme.FontMonoItalic = mono.Italic;
        EditorTheme.FontMonoBoldItalic = mono.BoldItalic;

        _curDefaultFont = EditorTheme.DefaultFontName;
        _curDefaultBoldFont = EditorTheme.DefaultBoldFontName;
        _curMonoFont = EditorTheme.MonoFontName;

        EditorTheme.SyncOrigami(0f);
    }

    // A font file path loads that file. A family name prefers the requested style and falls back to the family's regular face.
    private Scribe.FontFile? FindFont(string family, string bundled, Scribe.FontStyle style)
    {
        if (string.IsNullOrEmpty(family) || family.Equals(bundled, StringComparison.OrdinalIgnoreCase)) return null;
        if (IsFontFile(family)) return LoadFontFile(family);

        Scribe.FontFile? regular = null;
        foreach (Scribe.FontFile font in SystemFonts)
        {
            if (!font.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase)) continue;
            if (font.Style == style) return font;
            if (font.Style == Scribe.FontStyle.Regular) regular = font;
        }
        if (regular == null) Runtime.Debug.LogWarning($"Font '{family}' is not installed, using {bundled}.");
        return regular;
    }

    /// <summary>The faces of a monospace font setting: the bundled font, an installed family or a font file. Faces it does not have are null.</summary>
    public MonoFontFaces MonoFaces(string name)
    {
        Scribe.FontFile? regular = FindFont(name, BundledMonoFontName, Scribe.FontStyle.Regular);
        if (regular == null) return new(_jetBrainsMono, _jetBrainsMonoMedium, null, null);
        return new(regular, FindFace(name, Scribe.FontStyle.Bold), FindFace(name, Scribe.FontStyle.Italic), FindFace(name, Scribe.FontStyle.BoldItalic));
    }

    // Only the exact face, so a family without it gets no stand in.
    private Scribe.FontFile? FindFace(string family, Scribe.FontStyle style)
    {
        if (IsFontFile(family)) return null;
        foreach (Scribe.FontFile font in SystemFonts)
            if (font.Style == style && font.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase)) return font;
        return null;
    }

    /// <summary>Whether a font setting holds a path to a font file rather than a family name.</summary>
    public static bool IsFontFile(string name)
        => name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);

    private Scribe.FontFile? LoadFontFile(string path)
    {
        if (_fileFonts.TryGetValue(path, out Scribe.FontFile? cached)) return cached;
        Scribe.FontFile? font = null;
        try
        {
            using FileStream stream = File.OpenRead(path);
            font = new Scribe.FontFile(stream);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"Font file '{path}' could not be loaded: {ex.Message}");
        }
        _fileFonts[path] = font;
        return font;
    }

    private static Prowl.Scribe.FontFile? LoadBundledFont(string fileName)
    {
        using Stream? stream = GetEmbeddedResource(fileName);
        if (stream == null)
        {
            Runtime.Debug.LogWarning($"Missing bundled font: {fileName}");
            return null;
        }
        return new Prowl.Scribe.FontFile(stream);
    }

    // The whole Paper frame is the editor's interface. The game's own UI, drawn inside the Game view, still counts as UI.
    protected override FrameStat GuiFrameStat => EditorFrameStats.UI;

    /// <summary> Sets the Paper resolution and framebuffer scale, accounting for content scale and user scale. </summary>
    protected override void PreparePaperFrame()
    {
        Int2 fbSize = Window.FramebufferSize;
        float cs = Math.Max(0.01f, Window.ContentScale);
        float us = Math.Max(0.01f, EditorTheme.UserScale);
        PaperInstance.SetResolution(fbSize.X / (cs * us), fbSize.Y / (cs * us));
        PaperInstance.DisplayFramebufferScale = new Float2(cs * us, cs * us);
    }

    /// <summary> Converts the raw mouse position into Paper-local coordinates, accounting for framebuffer size, window size, content scale, and user scale. </summary>
    protected override Float2 GetPaperMousePosition()
    {
        Int2 p = Input.MousePosition;
        Int2 fb = Window.FramebufferSize;
        Int2 win = Window.Size;
        float cs = Math.Max(0.01f, Window.ContentScale);
        float csFbWin = win.X > 0 ? (float)fb.X / win.X : 1f;
        float us = Math.Max(0.01f, EditorTheme.UserScale);
        return new Float2(p.X * csFbWin / (cs * us), p.Y * csFbWin / (cs * us));
    }

    // Panels act inside the world they edit, so Camera.Main, Physics and Debug.Draw reach it rather than Main.
    protected override Scene? GuiWorld => Scene.HasMain ? EditorSceneManager.EditedWorld : null;

    /// <summary> Begins the editor GUI frame: flushes the undo system, handles global keyboard shortcuts, pushes the Origami theme, processes asset changes, and draws the project launcher or editor backdrop and header. </summary>
    public override void BeginGui(Paper paper)
    {
        ShortcutManager.BeginFrame();
        if (Input.Current is GameViewInputHandler gameInput)
        {
            gameInput.UpdateSuppressedKeys();
            gameInput.UpdateTouches();
        }

        // Flush undo system FIRST Paper callbacks fired in the previous frame's EndFrame(),
        // so mutations from OnValueChanged are now visible. FlushFrame compares the Snapshot
        // (taken last frame) against the current state to detect changes.
        using (FrameStats.Editor.Scope())
        {
            Undo.FlushFrame();
            bool mouseDown = paper.IsPointerPressed(PaperMouseBtn.Left) || paper.IsPointerPressed(PaperMouseBtn.Right) || paper.IsPointerPressed(PaperMouseBtn.Middle);
            bool mouseHeld = paper.IsPointerDown(PaperMouseBtn.Left) || paper.IsPointerDown(PaperMouseBtn.Right) || paper.IsPointerDown(PaperMouseBtn.Middle);
            Undo.BeginFrameInput(mouseDown, mouseHeld, ShortcutManager.AnyPressedExcept("Global/Undo", "Global/Redo"));
            if (paper.FocusedElementId != _lastFocusedElement)
            {
                _lastFocusedElement = paper.FocusedElementId;
                Undo.FocusChanged();
            }
        }

        // Escape always releases the cursor in editor.
        if (Input.GetKeyDown(KeyCode.Escape) && (Input.CursorLockState != CursorLockMode.None || !Input.CursorVisible))
        {
            Input.UnlockCursor();
            Input.CursorVisible = true;
        }

        // Global keyboard shortcuts
        if (!ShortcutManager.IsRebinding)
        {
            if (ShortcutManager.IsPressed("Global/SaveAs"))
            {
                if (Application.IsPlaying)
                    Toasts.Warning(Loc.Get("save.cant_play_mode"),
                        Loc.Get("save.cant_play_mode_msg"));
                else
                    PromptSaveAs();
            }
            else if (ShortcutManager.IsPressed("Global/NewScene"))
            {
                EditorSceneManager.NewWithPrompt();
            }
            else if (ShortcutManager.IsPressed("Global/Undo") && !Undo.IgnoresUndoInput)
            {
                using (FrameStats.Editor.Scope())
                    Undo.PerformUndo();
            }
            else if (ShortcutManager.IsPressed("Global/Redo") && !Undo.IgnoresUndoInput)
            {
                using (FrameStats.Editor.Scope())
                    Undo.PerformRedo();
            }
        }

        // Reset per-frame state
        GameViewInputHandler.IsGameViewFocused = false;

        // Keeps the editor view outside of UI input's reach, to prevent false positives when clicking around
        foreach (Scene world in GameViewPanel.HostedWorlds())
            world.Input.Viewport = new SceneInput.HostViewport { ReceivesInput = false };

        float w = paper.ScreenRect.Size.X;
        float h = paper.ScreenRect.Size.Y;

        TickPerfStats((float)Time.UnscaledDeltaTime);
        Selection.UpdatePing((float)Time.UnscaledDeltaTime);
        GUI.Panels.ProjectPanel.RevealPings();
        EditorTheme.TickOrigami((float)Time.UnscaledDeltaTime);

        // Push the editor's Origami theme and begin frame
        _origamiScope?.Dispose();
        _origamiScope = EditorTheme.PushOrigami();
        OrigamiUI.Origami.BeginFrame(paper, (float)Time.UnscaledDeltaTime);

        // Global visual-effect toggles (Preferences > Theme > Effects). Origami owns the drop-shadow /
        // glow distinction and gates its DropShadow()/Glow() helpers on these; Paper just draws shadows.
        OrigamiUI.Origami.DropShadowsEnabled = EditorTheme.DropShadows;
        OrigamiUI.Origami.GlowsEnabled = EditorTheme.AccentGlow;
        paper.Canvas.SetAntiAlias(EditorTheme.AntiAliasing);

        // Save system update (Ctrl+S + auto-save) - after theme push so toasts get icons
        using (FrameStats.Editor.Scope())
        {
            SaveManager.Update((float)Time.UnscaledDeltaTime);
            Preferences.ApplyFileChanges();
        }

        // Detect project opened (launcher closed since last frame)
        if (!ProjectLauncher.IsOpen && !_intro.IsClosing && _launcherWasOpen)
        {
            _intro.Start(newProject: ProjectLauncher.ClosedOnNewProject);
            _launcherWasOpen = false;
            if (Project.Current != null)
            {
                using FrameStatScope projectStats = FrameStats.Editor.Scope();
                Window.Title = $"Prowl Editor - {Project.Current.Name}";

                // Load a current build before the registries scan it, as the --project path does; a stale one is left to the
                // startup compile, and files waiting on an importer it registers import once it loads.
                ScriptAssemblyManager.LoadAssembliesOrDefer(Project.Current);

                // Rebuild the scan-based registries (importers, mesh features, menu items) against the loaded
                // assemblies. This also loads the project settings, which must come first since some decide how
                // assets import.
                ReinitializeRegistries();

                // Missing packages are restored in the background from the first frame, not before the project opens.
                Packages.EditorPackageHost.AttachTo(Project.Current);

                // Initialize the asset database for the opened project
                var db = new EditorAssetBackend(Project.Current);
                db.Initialize();

                // Compile before the scene is read - see the --project path above for why.
                ScriptAssemblyManager.RequestRecompile(true);

                // Restore layout from project (or use default)
                SetDockLayout(LoadDockLayout() ?? CreateDefaultLayout());

                // Ensure a scene is always loaded (once the startup compile has settled).
                _sceneLoadPending = true;
            }
        }

        // Regaining focus is when external edits (a DCC app, a text editor, a branch switch) have most
        // likely landed, and the watcher can miss those outright. Reconcile once on the rising edge
        // rather than trusting whatever it happened to catch.
        bool focused = Window.IsFocused;
        if (focused && !_wasFocused)
        {
            using FrameStatScope assetStats = EditorFrameStats.Assets.Scope();
            EditorAssetBackend.Instance?.Refresh();
        }
        bool cliActive = CliServer.IsActive;
        if (focused != _wasFocused || cliActive != _wasCliActive)
            ApplyFramePacing();
        _wasFocused = focused;
        _wasCliActive = cliActive;

        using (EditorFrameStats.Assets.Scope())
            ExternalAssetDrop.ProcessPending();
        GUI.Panels.SceneViewPanel.SweepDropGhosts();
        if (!Program.PlayMode)
            using (FrameStats.Editor.Scope())
                CliServer.Update();

        if (_quitRequested)
        {
            _quitRequested = false;
            RequestExitPlayMode();
        }

        // Process file changes optionally only when window is focused
        bool canProcessAssets = !EditorSettings.Instance.ReimportOnFocusOnly || focused || cliActive || ExternalAssetDrop.ForceProcessActive;
        if (canProcessAssets)
        {
            using FrameStatScope assetStats = EditorFrameStats.Assets.Scope();
            EditorAssetBackend.Instance?.ProcessFileChanges();

            // Lazy thumbnail generation one per frame
            ThumbnailGenerator.ProcessOne();
        }

        // Check for script recompilation. Not gated behind canProcessAssets while a startup compile is
        // outstanding: the project's first scene load is waiting on that compile, and reimport gating
        // (or an unfocused window) must not be able to strand the editor with no scene open.
        // Scripts may use packages, so nothing compiles until those restored on opening are in place.
        bool awaitingRestore = Packages.EditorPackageHost.AwaitingOpenRestore;
        if (!awaitingRestore && (canProcessAssets || ScriptAssemblyManager.AwaitingStartupCompile))
        {
            using FrameStatScope scriptStats = EditorFrameStats.Scripts.Scope();
            ScriptAssemblyManager.Update();
        }

        // The project's scene opens only once its packages are restored and its scripts built, so it is never
        // deserialized against types that do not exist yet.
        if (Program.PlayMode && _sceneLoadPending && awaitingRestore && !_toldAwaitingRestore)
        {
            _toldAwaitingRestore = true;
            Runtime.Debug.Log("[Play] Waiting for the project's packages to restore before playing.");
        }
        if (_sceneLoadPending && !ScriptAssemblyManager.AwaitingStartupCompile && !awaitingRestore)
        {
            using FrameStatScope sceneStats = FrameStats.Editor.Scope();
            _sceneLoadPending = false;
            if (Program.PlayMode) StartPlayOnly();
            else EditorSceneManager.EnsureSceneLoaded();
        }

        // Layout auto-save is handled by SaveManager's auto-save timer.

        // Show project launcher or intro close phase
        if (ProjectLauncher.IsOpen || _intro.IsClosing)
        {
            // Always draw the launcher background during close transition
            bool closing = _intro.IsClosing;
            ProjectLauncher.Draw(paper, (float)Time.UnscaledDeltaTime, forceDraw: closing);

            if (ProjectLauncher.IsOpen)
                _launcherWasOpen = true;

            // The launcher is still active, or the intro hasn't covered it yet: don't draw the editor.
            if (!closing || _intro.UpdateClose(paper, w, h))
                return;
        }

        if (Program.PlayMode)
        {
            HandlePlayModeShortcuts();
            FindOpenPanel<GameViewPanel>()?.OnGUI(paper, w, h);
            return;
        }

        // Editor backdrop (behind the translucent glass panels) shared with the launcher.
        _nebula ??= new GUI.NebulaBackground(paper);
        GUI.NebulaBackground.DrawEditorBackground(paper, _nebula, "nebula_bg", w, h, (float)Time.UnscaledDeltaTime, showStarsAndComets: false);

        HandlePlayModeShortcuts();
        if (s_pauseRequested)
        {
            s_pauseRequested = false;
            if (Application.IsPlaying && !IsPlayPaused)
            {
                Scene.Main.Paused = true;
                Toasts.Warning(Loc.Get("play.paused_on_error"), Loc.Get("play.paused_on_error_msg"));
            }
        }
        DrawHeader(paper, w, h);

        float pad = EditorTheme.DockPadding;
        float dockY = EditorTheme.MenuBarHeight + pad;
        float dockH = h - dockY - pad - EditorTheme.StatusBarHeight;
        // Before the panels, as they ask whether they are focused while they draw
        EnsureFocusedPanel();
        _panelMaximizer.Draw(paper, pad, dockY, w - pad * 2, dockH);
        // After the panels, so a scene tool that handled the key this frame has claimed it
        HandleEditShortcuts();
        HandleMaximizeShortcut();

        DrawStatusBar(paper, w, h);

        if (Project.Current != null && !ProjectLauncher.IsOpen && !_intro.IsPlaying)
            GUI.EditorSetup.ShowOnFirstLaunch();
    }

    // Shared height for the header's interactive elements (menu bar + right-side status chips) so
    // they line up. Centered within the taller band, which also holds the dock-padding gap.
    private const float HeaderChipHeight = 30f;

    private void DrawHeader(Paper paper, float w, float h)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        // The full top band = menu bar height + the dock-padding gap above the dock. Everything lives
        // inside this transparent container and vertically centers within it, so the menu bar, play
        // pill and status cluster all sit centered in the available space.
        float band = EditorTheme.MenuBarHeight + EditorTheme.DockPadding;

        using (paper.Box("header").PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, band).Enter())
        {
            DrawMenuBar(paper, w, band);
            DrawPlayPill(paper, w, band, font);
            DrawHeaderStatus(paper, w, band, font);
        }
    }

    private static void HandlePlayModeShortcuts()
    {
        if (ShortcutManager.TryConsume("Global/TogglePlay")) RequestTogglePlayMode();
        else if (ShortcutManager.TryConsume("Global/TogglePause")) TogglePause();
    }

    /// <summary>Centered rounded "pill" holding the play / pause / step transport buttons.</summary>
    private static void DrawPlayPill(Paper paper, float w, float band, Prowl.Scribe.FontFile font)
    {
        using (paper.Row("play_pill").PositionType(PositionType.SelfDirected)
            .Size(UnitValue.Auto).Rounded(EditorTheme.Roundness)
            .Margin(UnitValue.StretchOne)
            .BackdropBlur(EditorTheme.DockedBlur)
            .BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Enter())
        {
            // Ghost buttons tint their icon by variant: green Play when stopped, red Stop while playing,
            // amber Pause when paused; step stays neutral.
            ButtonBuilder play = Origami.IconButton(paper, "btn_play", Application.IsPlaying ? EditorIcons.Stop_I : EditorIcons.Play_I)
                .OnClick(() => { paper.ClearFocus(); RequestTogglePlayMode(); })
                .Tooltip(ShortcutManager.GetTooltip(Loc.Get(Application.IsPlaying ? "game.stop" : "game.play"), "Global/TogglePlay"))
                .Style(ButtonStyle.Ghost);
            if (Application.IsPlaying) play.Danger(); else play.Success();
            play.Show();

            ButtonBuilder pause = Origami.IconButton(paper, "btn_pause", EditorIcons.Pause_I,
                () => { paper.ClearFocus(); TogglePause(); })
                .Tooltip(ShortcutManager.GetTooltip(Loc.Get(IsPlayPaused ? "game.resume" : "game.pause"), "Global/TogglePause"))
                .Style(ButtonStyle.Ghost);
            if (IsPlayPaused) pause.Warning();
            pause.Show();

            Origami.IconButton(paper, "btn_step", EditorIcons.ForwardStep_I,
                () => { paper.ClearFocus(); StepOneFrame(); })
                .Tooltip(Loc.Get("game.step"))
                .Style(ButtonStyle.Ghost).Show();
        }
    }

    // Smoothed perf readouts. FPS and frame time average the frames of the last few seconds, memory samples once a second.
    private const float PerfAverageSeconds = 2.5f;
    private static readonly Queue<float> s_frameTimes = new();
    private static double s_frameTimeSum;
    private static double s_perfWindow;
    private static int s_dispFps;
    private static float s_dispMs;
    private static long s_dispMemMb;

    private static void TickPerfStats(float dt)
    {
        if (dt <= 0f) return;

        s_frameTimes.Enqueue(dt);
        s_frameTimeSum += dt;
        while (s_frameTimes.Count > 1 && s_frameTimeSum - s_frameTimes.Peek() >= PerfAverageSeconds)
            s_frameTimeSum -= s_frameTimes.Dequeue();

        float averageMs = (float)(s_frameTimeSum * 1000.0 / s_frameTimes.Count);
        s_dispMs = averageMs;
        s_dispFps = Math.Min(9999, (int)MathF.Round(1000f / averageMs));

        s_perfWindow += dt;
        if (s_perfWindow >= 1.0 || s_dispMemMb == 0)
        {
            s_dispMemMb = GC.GetTotalMemory(false) / (1024 * 1024);
            s_perfWindow = 0.0;
        }
    }

    /// <summary>Right-side status cluster: FPS, editor version and project name as themed chips,
    /// then a ghost cog that opens Project Settings.</summary>
    private void DrawHeaderStatus(Paper paper, float w, float band, Prowl.Scribe.FontFile font)
    {
        float clH = HeaderChipHeight;
        float pad = EditorTheme.DockPadding;
        float blur = EditorTheme.DockedBlur;
        float rectPadX = 10f, dot = 8f;

        int fps = s_dispFps;
        string fpsNum = fps.ToString(CultureInfo.CurrentCulture);
        string msText = $"{s_dispMs:F1}ms";
        System.Drawing.Color dotColor = fps >= 50 ? EditorTheme.Green400 : (fps >= 25 ? EditorTheme.Amber400 : EditorTheme.Red400);

        string version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.1";
        int plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        string versionText = $"v{version}";
        string projectText = Project.Current?.Name ?? Loc.Get("editor.no_project");

        // Cluster pinned to the right edge and vertically centered by margins; every child auto-sizes to
        // its text, so there's no width math or MeasureText.
        using (paper.Row("hdr_status").PositionType(PositionType.SelfDirected)
            .Width(UnitValue.Auto).Height(clH)
            .Margin(UnitValue.StretchOne, UnitValue.Pixels(pad), UnitValue.StretchOne, UnitValue.StretchOne).Gap(6).Enter())
        {
            // FPS chip: [status dot + count] left-anchored, [FPS + X.Xms] right-anchored, spacer between.
            // Auto width with a 120px floor lets the count grow into the spacer without moving anything.
            using (paper.Row("hs_fps").Width(UnitValue.Auto).MinWidth(UnitValue.Pixels(120)).Height(clH).Rounded(Origami.Current.Metrics.ContainerRounding)
                .Padding(rectPadX, 0).BackdropBlur(blur)
                .BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Enter())
            {
                paper.Box("hs_fps_dot").Width(dot).Height(dot).Margin(0, 7, UnitValue.StretchOne, UnitValue.StretchOne).Rounded(dot / 2f)
                    .BackgroundColor(dotColor).IsNotInteractable();
                paper.Box("hs_fps_num").Width(UnitValue.Auto).Height(clH).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                    .Text(fpsNum, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSize)
                    .Alignment(TextAlignment.MiddleLeft);
                paper.Box("hs_fps_sp").Height(1).IsNotInteractable();
                paper.Box("hs_fps_lbl").Width(UnitValue.Auto).Height(clH).Margin(0, 4, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Text("FPS", font).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall)
                    .Alignment(TextAlignment.MiddleRight);
                paper.Box("hs_fps_ms").Width(UnitValue.Auto).MinWidth(UnitValue.Pixels(33)).Height(clH).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                    .Text(msText, font).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall)
                    .Alignment(TextAlignment.MiddleRight);
            }

            StatusChip(paper, "hs_ver", clH, versionText, font);
            StatusChip(paper, "hs_proj", clH, projectText, font);

            Origami.IconButton(paper, "hs_cog", EditorIcons.Gear_I, () => OpenPanel<ProjectSettingsPanel>())
                .Width(clH).Height(clH).Ghost().Show();
        }
    }

    // A themed glass chip that auto-sizes to its text (horizontal padding + Auto width, no MeasureText).
    private static void StatusChip(Paper paper, string id, float hRect, string text, Prowl.Scribe.FontFile font)
    {
        using (paper.Row(id).Width(UnitValue.Auto).Height(hRect).Padding(10, 0).Rounded(Origami.Current.Metrics.ContainerRounding)
            .BackdropBlur(EditorTheme.DockedBlur)
            .BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .IsNotInteractable().Enter())
        {
            paper.Box(id + "_t").Width(UnitValue.Auto).Height(hRect).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                .Text(text, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleCenter);
        }
    }

    /// <summary> Ends the editor GUI frame: draws the on-boarding guide overlay, renders Origami overlay systems (drag-drop, context menus, modals, toasts, tooltips), plays the intro animation, and pops the Origami theme. </summary>
    public override void EndGui(Paper paper)
    {
        // Play mode spotlight on the Game view (above panels, below popups/toasts).
        if (Project.Current != null && !ProjectLauncher.IsOpen && !Program.PlayMode)
        {
            // The docked window's own rect, tab bar included, so the ring sits on the window's edge.
            Vector.Rect? gameRect = _dockSpace.TryGetPanelRect(typeof(GameViewPanel), out Vector.Rect r) ? r : null;
            GUI.PlayModeSpotlight.Draw(paper, (float)Time.UnscaledDeltaTime, gameRect, EditorTheme.MenuBarHeight + EditorTheme.DockPadding);
        }

        GUI.Popups.RenameOverlay.EndFrame();

        // Render all Origami overlay systems (drag-drop, context menus, modals, toasts, tooltips)
        OrigamiUI.Origami.EndFrame(paper);
        Undo.EndFrame(OrigamiUI.TextFieldCommits.AnyFocused);

        // Intro animation overlay
        _intro.Draw(paper, Time.UnscaledDeltaTime);

        // Cycling tip strip drawn last so it sits on top of both the launcher card
        // and the intro animation bars, giving the user something to read while the
        // project loads. The strip fades out as the bars slide away to reveal the
        // editor so it never lingers over a loaded project.
        if (ProjectLauncher.IsOpen || _intro.IsPlaying)
            ProjectLauncher.DrawTipStrip(paper, (float)Time.UnscaledDeltaTime, _intro.TipAlpha);

        // Pop the editor Origami theme now that all rendering (including overlays) is done.
        _origamiScope?.Dispose();
        _origamiScope = null;
    }

    // ================================================================
    //  Menu Bar (Origami AppBar)
    // ================================================================

    private void DrawMenuBar(Paper paper, float w, float band)
    {
        float pad = EditorTheme.DockPadding;
        float barH = HeaderChipHeight;
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        // Menu labels + a Theme quick-access button, pinned to the left edge and vertically centered by
        // margins; auto width hugs the menus.
        using (paper.Row("menubar_host").PositionType(PositionType.SelfDirected)
            .Width(UnitValue.Auto).Height(barH)
            .Margin(UnitValue.Pixels(pad), UnitValue.StretchOne, UnitValue.StretchOne, UnitValue.StretchOne).Gap(4).Enter())
        {
            MenuBarBuilder bar = Origami.MenuBar(paper, "menubar").Height(barH);
            foreach (AppMenuItem root in MenuRegistry.RootMenus)
                if (root.HasSubItems)
                    bar.Menu(root.Label, ctx =>
                    {
                        // A menu-bar dropdown has no object of its own to act on, so drop any pin a
                        // panel's right-click menu left behind; GameObject/... then creates under the
                        // active selection instead of wherever that menu was last opened.
                        MenuContext.Clear();
                        BuildMenu(ctx, root.SubItems);
                    });
            bar.Show();

            // Quick-access to Preferences > Theme (theming is a big part of the editor now).
            paper.Box("hdr_theme_btn").Width(barH).Height(barH)
                .Margin(0, UnitValue.Stretch()).Rounded(EditorTheme.Roundness)
                .Hovered.BackgroundColor(EditorTheme.Hover).End()
                .Text(EditorIcons.Palette, font).TextColor(EditorTheme.Ink400)
                .Hovered.TextColor(EditorTheme.Ink500).End()
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter)
                .Tooltip(Loc.Get("header.theme_settings"))
                .OnClick(0, (_, _) => OpenPanel<PreferencesPanel>().ShowTheme());
        }
    }

    /// <summary>
    /// Translates a registered <see cref="AppMenuItem"/> subtree into Origami's ContextBuilder,
    /// which is how MenuBar dropdowns are populated. Dynamic label/enabled/checked funcs are
    /// evaluated here since the dropdown is rebuilt each frame it is open.
    /// </summary>
    private static void BuildMenu(ContextBuilder ctx, IReadOnlyList<AppMenuItem> items)
    {
        foreach (AppMenuItem item in items)
        {
            if (item.IsSeparator)
            {
                ctx.Separator();
                continue;
            }

            string label = item.DynamicLabelFunc?.Invoke() ?? item.Label;
            bool enabled = item.IsEnabledFunc?.Invoke() ?? item.IsEnabled;

            if (item.HasSubItems)
            {
                List<AppMenuItem> sub = item.SubItems;
                ctx.Submenu(label, c => BuildMenu(c, sub), item.Icon);
            }
            else
            {
                ctx.Item(label, item.OnClick ?? (() => { }), enabled, icon: item.Icon, on: item.IsCheckedFunc?.Invoke() ?? false,
                    shortcut: item.Shortcut.Length > 0 ? ShortcutManager.GetKeysText(item.Shortcut) : "");
            }
        }
    }

    // ================================================================
    //  Status Bar (Origami AppBar at bottom)
    // ================================================================

    // The status bar sources its log data from the shared ConsolePanel store; this just ensures
    // that store is subscribed to Debug.OnLog even before the Console panel is opened.
    private static void InitializeStatusBar() => ConsolePanel.EnsureSubscribed();

    // Nobody is there to see the editor's own console, so the reason goes to the terminal and to whoever started the editor.
    private static void ExitWithStartupError(string reason, int exitCode)
    {
        ConsolePanel.RestoreConsole();
        Debug.LogError(reason);
        if (Program.StartupErrorFile != null)
        {
            try { File.WriteAllText(Program.StartupErrorFile, reason); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.LogError($"Could not write {Program.StartupErrorFile}: {ex.Message}"); }
        }
        Environment.Exit(exitCode);
    }


    private static void DrawStatusBar(Paper paper, float w, float h)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        float sh = EditorTheme.StatusBarHeight;
        float fs = EditorTheme.FontSizeSmall;
        System.Drawing.Color dim = EditorTheme.Ink300;
        Scribe.FontFile mono = EditorTheme.FontMono ?? font;

        // Glyph-icon (EditorIcons/FontAwesome) + text cell.
        void GlyphCell(string id, string glyph, System.Drawing.Color glyphColor, string text,
            System.Drawing.Color textColor, string? tooltip = null)
        {
            ElementBuilder row = paper.Row(id).Width(UnitValue.Auto).Height(sh).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne);
            if (tooltip != null) row.Tooltip(tooltip);
            using (row.Enter())
            {
                paper.Box(id + "_i").Width(14).Height(sh).Margin(0, 4, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Text(glyph, font).TextColor(glyphColor).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleCenter);
                paper.Box(id + "_t").Width(UnitValue.Auto).Height(sh).IsNotInteractable()
                    .Text(text, font).TextColor(textColor).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleLeft);
            }
        }

        // Console severity icon (Origami icon) + number, for the log counters.
        void CounterCell(string id, LogSeverity sev, int n)
        {
            (IOrigamiIcon? icon, System.Drawing.Color color) = ConsolePanel.SeverityStyle(sev);
            using (paper.Row(id).Width(UnitValue.Auto).Height(sh).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            {
                paper.Box(id + "_i").Width(14).Height(sh).Margin(0, 3, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Icon(paper, icon, color, size: 12f);
                paper.Box(id + "_t").Width(UnitValue.Auto).Height(sh).IsNotInteractable()
                    .Text(n.ToString(CultureInfo.CurrentCulture), font).TextColor(dim).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleLeft);
            }
        }

        void Divider(string id) => paper.Box(id).Width(1).Height(sh).Margin(0, 5)
            .BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

        // Uniform edge padding: the footer's left/right edges and both sides of every divider
        // all use this, so the columns are evenly spaced and the dividers sit centered in the gap.
        float pad = 10f;

        using (paper.Row("statusbar").PositionType(PositionType.SelfDirected)
            .Position(0, h - sh).Size(w, sh)
            .BackgroundColor(EditorTheme.Neutral200).Enter())
        {
            // ---------- Column 1: console (last log on the left, counters on the right) ----------
            using (paper.Row("sb_console").Width(UnitValue.StretchOne).Height(sh).Padding(pad, 0).Enter())
            {
                (LogSeverity severity, string message, string? source, int count)? last = ConsolePanel.LastLog();
                if (last.HasValue)
                {
                    (LogSeverity sev, string? msg, string? src, int cnt) = last.Value;
                    (IOrigamiIcon? icon, System.Drawing.Color color) = ConsolePanel.SeverityStyle(sev);
                    paper.Box("sb_log_i").Width(16).Height(sh).Margin(0, 5, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                        .Icon(paper, icon, color, size: 13f);
                    paper.Box("sb_log_m").Width(UnitValue.StretchOne).Height(sh).Margin(0, 6, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                        .Text(msg, font).TextTruncate().TextColor(EditorTheme.Ink400).FontSize(fs)
                        .Alignment(PaperUI.TextAlignment.MiddleLeft).TextTruncate();
                    if (!string.IsNullOrEmpty(src))
                        paper.Box("sb_log_s").Width(UnitValue.Auto).Height(sh).Margin(0, 6, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                            .Text($"[{src}]", mono).TextColor(EditorTheme.InkDim).FontSize(fs - 1)
                            .Alignment(PaperUI.TextAlignment.MiddleLeft);
                    if (cnt > 1)
                        paper.Box("sb_log_c").Width(UnitValue.Auto).Height(sh).IsNotInteractable()
                            .Text($"x{cnt}", font).TextColor(EditorTheme.InkDim).FontSize(fs - 1)
                            .Alignment(PaperUI.TextAlignment.MiddleLeft);
                }

                //paper.Box("sb_console_spacer");

                (int info, int warn, int err) = ConsolePanel.LogCounts();
                CounterCell("sb_cnt_info", LogSeverity.Normal, info);
                CounterCell("sb_cnt_warn", LogSeverity.Warning, warn);
                CounterCell("sb_cnt_err", LogSeverity.Error, err);
            }

            Divider("sb_div1");

            // ---------- Column 2: current scene ----------
            string sceneName = EditorSceneManager.OpenScenes.Count == 0
                ? Loc.Get("hierarchy.no_scene_loaded")
                : string.Join(", ", EditorSceneManager.OpenScenes.Where(o => o.IsLoaded).Select(o => o.IsDirty ? o.Name + "*" : o.Name));
            using (paper.Row("sb_scene").Width(UnitValue.Auto).Height(sh).Padding(pad, 0).Enter())
                GlyphCell("sb_scene_cell", EditorIcons.Shapes, EditorTheme.Ink300, sceneName, EditorTheme.Ink400);

            Divider("sb_div2");

            // ---------- Column 3: editor stats on the left, graphics backend + Git on the right ----------
            using (paper.Row("sb_stats").Height(sh).Padding(pad, 0).Enter())
            {
                long memMb = s_dispMemMb;
                GlyphCell("sb_sel", EditorIcons.ArrowPointer, EditorTheme.Ink300, Selection.Count.ToString(CultureInfo.CurrentCulture), dim, Loc.Get("editor.stat_selected"));
                GlyphCell("sb_mem", EditorIcons.Microchip, EditorTheme.Ink300, $"{memMb} MB", dim, Loc.Get("editor.stat_memory"));

                paper.Box("sb_stats_spacer");

                DrawPackagesCell();
                GlyphCell("sb_gfx", EditorIcons.Display, EditorTheme.Ink300, Graphics.BackendName, EditorTheme.Ink400);

                Divider("sb_div3");
                DrawGitCell();
            }
        }

        // A running package change with its progress and a Cancel, and packages a pull left out of line.
        void DrawPackagesCell()
        {
            if (Packages.PackageManager.Instance is not { } packages) return;

            if (packages.ActiveOperation is { } active)
            {
                string line = string.IsNullOrEmpty(active.Status) ? active.Title : active.Status;
                using (paper.Row("sb_pkg_op").Width(UnitValue.Auto).Height(sh).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne)
                    .Padding(6, 6, 0, 0).Gap(6).Rounded(4).Enter())
                {
                    paper.Box("sb_pkg_opi").Width(14).Height(sh).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                        .Text(EditorIcons.Cubes, font).TextColor(EditorTheme.AccentText).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleCenter);
                    paper.Box("sb_pkg_opt").Width(UnitValue.Auto).Height(sh).Tooltip(line)
                        .Text(line, font).TextColor(EditorTheme.Ink400).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleLeft);
                    if (active.Progress >= 0f)
                        paper.Box("sb_pkg_opp").Width(Math.Clamp(active.Progress, 0f, 1f) * 60f + 2f).Height(3).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                            .BackgroundColor(EditorTheme.AccentText).IsNotInteractable();
                    paper.Box("sb_pkg_opx").Width(UnitValue.Auto).Height(sh).Padding(4, 4, 0, 0).Rounded(4)
                        .Hovered.BackgroundColor(EditorTheme.Hover).End()
                        .Tooltip(PackageManagerPanel.CancelTooltip(active)).Cursor(PaperCursor.Pointer)
                        .OnClick(_ => { if (active.CanCancel) active.Cancel(); })
                        .Text(Loc.Get("common.cancel"), font).TextColor(active.CanCancel ? EditorTheme.Ink400 : EditorTheme.Ink300).FontSize(fs)
                        .Alignment(PaperUI.TextAlignment.MiddleCenter);
                }
                Divider("sb_div_pkg_op");
            }

            Packages.PackageBlock block = Packages.EditorPackageHost.Blocked;
            if (PackageManagerPanel.ChangesStopped(block))
                PackageCell("sb_pkg_b", PackageManagerPanel.BlockIcon(block), PackageManagerPanel.BlockColor(block), Packages.EditorPackageHost.BlockLabel(block),
                    Loc.Get("pkg.status_blocked_tip", new { reason = packages.LoadError ?? "" }), PackageManagerPanel.Show);

            int count = Packages.EditorPackageHost.NeedingAttention;
            if (count == 0) return;
            PackageCell("sb_pkg", EditorIcons.Cubes, EditorTheme.Amber400, Loc.GetPlural("pkg.status_attention", count), Loc.Get("pkg.status_attention_tip"), () =>
            {
                if (Packages.EditorPackageHost.FirstNeedingAttention is { } first) PackageManagerPanel.Reveal(first);
                else PackageManagerPanel.Show();
            });
        }

        void PackageCell(string id, string glyph, System.Drawing.Color glyphColor, string text, string tooltip, Action onClick)
        {
            using (paper.Row(id).Width(UnitValue.Auto).Height(sh).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne)
                .Padding(6, 6, 0, 0).Rounded(4).Hovered.BackgroundColor(EditorTheme.Hover).End()
                .Tooltip(tooltip).Cursor(PaperCursor.Pointer).OnClick(_ => onClick()).Enter())
            {
                paper.Box(id + "_i").Width(14).Height(sh).Margin(0, 4, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                    .Text(glyph, font).TextColor(glyphColor).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleCenter);
                paper.Box(id + "_t").Width(UnitValue.Auto).Height(sh).IsNotInteractable()
                    .Text(text, font).TextColor(EditorTheme.Ink400).FontSize(fs).Alignment(PaperUI.TextAlignment.MiddleLeft);
            }
            Divider(id + "_div");
        }

        // Git status for the open project (branch + dirty/clean colour), far right of the footer.
        void DrawGitCell()
        {
            GitInfo.Poll();

            System.Drawing.Color iconColor = EditorTheme.InkDim;
            System.Drawing.Color textColor = EditorTheme.InkDim;
            string text, tip;
            if (!GitInfo.GitInstalled)
            {
                text = Loc.Get("editor.git_not_installed");
                tip = Loc.Get("editor.git_not_installed_tip");
            }
            else if (!GitInfo.IsRepository)
            {
                text = Loc.Get("editor.git_no_repo");
                tip = Loc.Get("editor.git_no_repo_tip");
            }
            else
            {
                text = GitInfo.Branch;
                iconColor = GitInfo.HasChanges ? EditorTheme.Amber400 : EditorTheme.Green400;
                textColor = EditorTheme.Ink400;
                tip = GitInfo.HasChanges
                    ? Loc.Get("editor.git_dirty", new { branch = GitInfo.Branch })
                    : Loc.Get("editor.git_clean", new { branch = GitInfo.Branch });
            }

            GlyphCell("sb_git", EditorIcons.CodeBranch, iconColor, text, textColor, tip);
        }
    }

    // ================================================================
    //  Editor File Dialog Helper
    // ================================================================

    private static OrigamiUI.FileDialogConfig? s_fileDialogConfig;

    /// <summary> Gets the file dialog configuration used by the editor, providing icons, quick-access directories, and drive enumeration. </summary>
    public static OrigamiUI.FileDialogConfig FileDialogConfig
    {
        get
        {
            s_fileDialogConfig ??= new OrigamiUI.FileDialogConfig
            {
                GetIcon = (ext, isDir) => isDir ? EditorIcons.Folder : EditorRegistries.GetFileIcon("file" + ext),
                QuickAccess =
                [
                    (Loc.Get("editor.dir_desktop"), EditorIcons.Desktop, Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
                    (Loc.Get("editor.dir_documents"), EditorIcons.FolderOpen, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                    (Loc.Get("editor.dir_downloads"), EditorIcons.Download, System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
                    (Loc.Get("editor.dir_user"), EditorIcons.User, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                ],
                GetDrives = () => [.. System.IO.DriveInfo.GetDrives()
                    .Where(d => d.IsReady).Select(d => (d.Name, d.Name))],
            };
            return s_fileDialogConfig;
        }
    }

    /// <summary>Open a file dialog with editor config (icons, quick access, drives).</summary>
    public static void OpenFileDialog(FileDialogMode mode, Action<string?> onComplete,
        string? startPath = null, string[]? filters = null, string[]? filterLabels = null)
        => OrigamiUI.FileDialog.Open(mode, onComplete, startPath ?? Project.Current?.RootPath, filters, filterLabels, FileDialogConfig);

    /// <summary> Reads an embedded resource file and returns its content as a string. </summary>
    public static string GetEmbeddedResourceText(string resource)
    {
        Stream? stream = GetEmbeddedResource(resource);

        string data = "";
        using (StreamReader reader = new StreamReader(stream))
        {
            data = reader.ReadToEnd();
        }

        return data;
    }

    /// <summary> Opens a stream to an embedded resource in the Prowl.Editor.Resources namespace. </summary>
    public static Stream? GetEmbeddedResource(string resource)
    {
        var assembly = Assembly.GetExecutingAssembly();

        string resourceName = "Prowl.Editor.Resources." + resource;

        Stream? stream = assembly.GetManifestResourceStream(resourceName);
        return stream;
    }

    /// <summary> Extracts an embedded resource to a temporary file on disk and returns a FileStream to it. </summary>
    public static FileStream? GetResource(string resource)
    {
        var assembly = Assembly.GetExecutingAssembly();

        string resourceName = "Prowl.Editor.Resources." + resource;

        string pathToFile = Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory) +
                          resourceName;

        using (Stream? stream = assembly.GetManifestResourceStream(resourceName))
        {
            using (FileStream fileStream = File.Create(pathToFile))
            {
                stream.Seek(0, SeekOrigin.Begin);
                stream.CopyTo(fileStream);
            }
        }
        return File.OpenRead(pathToFile);
    }

    private Scribe.FontFile? LoadFallbackFont(string resourceName)
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream == null) { Runtime.Debug.LogWarning($"Could not load font resource: {resourceName}"); return null; }
        Runtime.Debug.Log($"Loaded fallback font: {resourceName} ({stream.Length} bytes)");
        var fontFile = new Scribe.FontFile(stream);
        PaperInstance.AddFallbackFont(fontFile);
        return fontFile;
    }

    /// <summary>Adds the installed fonts that cover CJK and other scripts the bundled fonts lack as fallbacks for text.</summary>
    private void LoadSystemFallbackFonts()
    {
        // CJK and international font fallback chain. Tries common system fonts
        // in priority order. These cover Japanese, Chinese, Korean, Cyrillic,
        // Arabic, Thai, and other scripts not in the primary Latin font.
        string[] fallbackFamilies =
        [
            // Japanese
            "Yu Gothic UI",        // Windows 10+
            "Meiryo",              // Windows Vista+
            "Hiragino Sans",       // macOS

            // Chinese (Simplified)
            "Microsoft YaHei",     // Windows
            "PingFang SC",         // macOS

            // Chinese (Traditional)
            "Microsoft JhengHei",  // Windows
            "PingFang TC",         // macOS

            // Korean
            "Malgun Gothic",       // Windows
            "Apple SD Gothic Neo", // macOS

            // Universal CJK fallback
            "Noto Sans CJK SC",    // Linux / installed
            "Noto Sans CJK",       // Linux / installed

            // Cyrillic/Greek (usually covered by primary font, but just in case)
            "Noto Sans",           // Linux
        ];

        int loaded = 0;

        foreach (string family in fallbackFamilies)
        {
            Scribe.FontFile? font = SystemFonts.FirstOrDefault(f =>
                f.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase)
                && f.Style == Prowl.Scribe.FontStyle.Regular);

            if (font != null)
            {
                PaperInstance.AddFallbackFont(font);
                loaded++;
            }
        }

        if (loaded > 0)
            Runtime.Debug.Log($"Loaded {loaded} system fallback font(s) for international text.");
    }

    /// <summary>
    /// Find an open panel of the given type across all docked and floating nodes, including docked panels
    /// hidden behind a maximized one.
    /// </summary>
    public TPanel? FindOpenPanel<TPanel>() where TPanel : DockPanel
    {
        return (TPanel?)FindOpenPanel(typeof(TPanel));
    }

    /// <summary>
    /// Find an open panel of the given type across all docked and floating nodes, including docked panels
    /// hidden behind a maximized one.
    /// </summary>
    public DockPanel? FindOpenPanel(Type panelType)
    {
        return FindInNode(_panelMaximizer.LayoutRoot, panelType)
            ?? _dockSpace.FloatingWindows
                .Select(fw => FindInNode(fw.Node, panelType))
                .FirstOrDefault(p => p != null);
    }

    private static DockPanel? FindInNode(DockNode? node, Type panelType)
    {
        if (node == null) return null;
        if (node.IsLeaf)
            return node.Tabs?.FirstOrDefault(t => t.GetType() == panelType);
        return FindInNode(node.ChildA, panelType) ?? FindInNode(node.ChildB, panelType);
    }

    private void WalkEditorRoots(AssetWalker walker)
    {
        foreach (DockPanel panel in EnumerateAllPanels())
            walker.Visit(panel);

        foreach (object selected in Selection.Selected)
            walker.Visit(selected is ContentItem { Guid: var guid } && guid != Guid.Empty ? AssetDatabase.Get(guid) : selected);
    }

    /// <summary>Swaps panels a hot reload replaced into the dock tree, and removes those whose type was deleted.</summary>
    internal void ReplacePanels(IReadOnlyDictionary<object, object> replaced, IReadOnlyList<object> dropped)
    {
        var droppedSet = dropped.ToHashSet(ReferenceEqualityComparer.Instance);
        var visited = new HashSet<DockNode>(ReferenceEqualityComparer.Instance);
        ReplaceInNode(_panelMaximizer.LayoutRoot);
        ReplaceInNode(_dockSpace.Root);
        foreach (FloatingWindow fw in _dockSpace.FloatingWindows)
            ReplaceInNode(fw.Node);

        void ReplaceInNode(DockNode? node)
        {
            if (node == null || !visited.Add(node)) return;
            if (node.Tabs == null)
            {
                ReplaceInNode(node.ChildA);
                ReplaceInNode(node.ChildB);
                return;
            }
            for (int i = node.Tabs.Count - 1; i >= 0; i--)
            {
                if (droppedSet.Contains(node.Tabs[i])) node.RemoveTab(i);
                else if (replaced.TryGetValue(node.Tabs[i], out object? fresh) && fresh is DockPanel panel) node.Tabs[i] = panel;
            }
        }
    }

    /// <summary>Enumerate every open panel across the docked tree and all floating windows.</summary>
    internal IEnumerable<DockPanel> EnumerateAllPanels()
    {
        foreach (DockPanel p in EnumerateNodePanels(_panelMaximizer.LayoutRoot))
            yield return p;
        foreach (FloatingWindow fw in _dockSpace.FloatingWindows)
            foreach (DockPanel p in EnumerateNodePanels(fw.Node))
                yield return p;
    }

    private static IEnumerable<DockPanel> EnumerateNodePanels(DockNode? node)
    {
        if (node == null) yield break;
        if (node.IsLeaf)
        {
            if (node.Tabs != null)
                foreach (DockPanel tab in node.Tabs)
                    yield return tab;
            yield break;
        }
        foreach (DockPanel p in EnumerateNodePanels(node.ChildA)) yield return p;
        foreach (DockPanel p in EnumerateNodePanels(node.ChildB)) yield return p;
    }

    /// <summary>
    /// Open a panel. If it's already open, focus it. Otherwise create a new instance as a floating window.
    /// </summary>
    /// <typeparam name="TPanel">The type of panel to open.</typeparam>
    /// <param name="width">The width of the floating window a new panel opens in.</param>
    /// <param name="height">The height of the floating window a new panel opens in.</param>
    /// <returns>The open panel, or the new one.</returns>
    public TPanel OpenPanel<TPanel>(float width = 800, float height = 560) where TPanel : DockPanel, new()
    {
        // Check if already open
        TPanel? existing = FindOpenPanel<TPanel>();
        if (existing != null)
        {
            // Asking for a panel the maximized one is hiding brings the full layout back to show it.
            if (_panelMaximizer.IsHidden(existing))
                _panelMaximizer.Restore();
            FocusPanel(typeof(TPanel));
            return existing;
        }

        // Create new instance
        TPanel newPanel = Activator.CreateInstance<TPanel>();
        OpenPanelInstance(newPanel, width, height);
        return newPanel;
    }

    /// <summary>Opens a pre-created panel instance as a floating window, and gives it keyboard focus.</summary>
    /// <param name="panel">The panel to open.</param>
    /// <param name="width">The width of the floating window.</param>
    /// <param name="height">The height of the floating window.</param>
    public void OpenPanelInstance(DockPanel panel, float width = 800, float height = 560)
    {
        var node = DockNode.Leaf(panel);
        _dockSpace.FloatingWindows.Add(new FloatingWindow(node,
            new Float2(200, 200),
            new Float2(width, height)));
        _dockSpace.FocusedNode = node;
    }

    /// <summary>
    /// Check if a panel of the given type is currently open.
    /// </summary>
    public bool IsPanelOpen(Type panelType) => FindOpenPanel(panelType) != null;

    /// <summary>
    /// Check if a panel of the given type is currently open.
    /// </summary>
    public bool IsPanelOpen<TPanel>() where TPanel : DockPanel => FindOpenPanel<TPanel>() != null;

    /// <summary>
    /// Closes the panel of the given type if it is open and showing, and otherwise opens it or brings it into view, as
    /// <see cref="OpenPanel{TPanel}"/> does.
    /// </summary>
    /// <typeparam name="TPanel">The type of panel to show or close.</typeparam>
    /// <param name="width">The width of the floating window a new panel opens in.</param>
    /// <param name="height">The height of the floating window a new panel opens in.</param>
    public void TogglePanel<TPanel>(float width = 800, float height = 560) where TPanel : DockPanel, new()
    {
        if (FindOpenPanel<TPanel>() is { } panel && IsPanelShowing(panel)) ClosePanel(panel);
        else OpenPanel<TPanel>(width, height);
    }

    /// <summary>
    /// Whether a panel is in view: open, the selected tab where it is docked or floating, and not hidden behind a
    /// maximized panel.
    /// </summary>
    /// <param name="panel">The panel to check.</param>
    /// <returns><c>true</c> if the panel can be seen; otherwise <c>false</c>.</returns>
    public bool IsPanelShowing(DockPanel panel)
        => FindHostNode(panel) is { Tabs: { } tabs } node && node.ActiveTabIndex >= 0 && node.ActiveTabIndex < tabs.Count
            && tabs[node.ActiveTabIndex] == panel;

    /// <summary>Closes a panel as its tab's close button does, so the panel can still ask first.</summary>
    /// <param name="panel">The panel to close.</param>
    public void ClosePanel(DockPanel panel)
    {
        if (panel.OnCloseRequested(() => _dockSpace.Close(panel))) _dockSpace.Close(panel);
    }

    /// <summary>
    /// Prompt for a scene file path and save <paramref name="scene"/>, the active scene by default, there.
    /// <paramref name="onSaved"/> runs only if the save succeeds.
    /// </summary>
    public static void PromptSaveAs(OpenScene? scene = null, Action? onSaved = null)
    {
        if (Project.Current == null || EditorSceneManager.OpenScenes.Count == 0) return;
        scene ??= EditorSceneManager.ActiveScene;
        OpenFileDialog(FileDialogMode.Save, path =>
        {
            if (path == null || EditorAssetBackend.Instance is not { } db) return;
            string rel = db.ToRelativePath(path);
            if (!rel.EndsWith(".scene", StringComparison.Ordinal)) rel += ".scene";

            if (EditorSceneManager.SaveAs(scene, rel))
            {
                Toasts.Success(Loc.Get("save.saved"), EditorSceneManager.LabelOf(scene));
                onSaved?.Invoke();
            }
        }, Project.Current.AssetsPath,
           ["*.scene"], [Loc.Get("editor.filter_scene")]);
    }

    // ================================================================
    //  Menu Registration
    // ================================================================

    private void RegisterMenus()
    {
        string file = Loc.Get("menu.file");
        string edit = Loc.Get("menu.edit");

        // File menu. The priorities let [MenuItem("File/...")] items slot in among these: 0-9 open, 10-19 save
        // and export, 20-29 build, 30 and up exit.
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.new_scene")}", EditorSceneManager.NewWithPrompt, icon: EditorIcons.FileCirclePlus, priority: 0,
            shortcut: "Global/NewScene");
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.open_scene")}", () =>
        {
            EditorApplication.OpenFileDialog(FileDialogMode.Open, path =>
            {
                if (path != null && EditorAssetBackend.Instance is { } db) EditorSceneManager.OpenWithPrompt(db.ToRelativePath(path));
            }, Project.Current?.AssetsPath,
               ["*.scene"], [Loc.Get("editor.filter_scene")]);
        }, icon: EditorIcons.FolderOpen, priority: 1);
        MenuRegistry.RegisterSeparator(file, priority: 10);
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.save_scene")}", () =>
        {
            if (EditorSceneManager.OpenScenes.Count > 0 && !EditorSceneManager.Save(EditorSceneManager.ActiveScene))
                PromptSaveAs();
        }, icon: EditorIcons.FloppyDisk, priority: 10);
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.save_scene_as")}", () => PromptSaveAs(), icon: EditorIcons.FilePen, priority: 11,
            shortcut: "Global/SaveAs");
        // Saves everything with unsaved changes (open scenes, assets, graphs, scripts), as Ctrl+S does
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.save_all")}", () => SaveManager.RequestSave(), icon: EditorIcons.FileCircleCheck,
            priority: 12, shortcut: "Global/Save");
        MenuRegistry.RegisterSeparator(file, priority: 20);
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.build_project")}", () => OpenPanel<BuildSettingsPanel>(), icon: EditorIcons.Hammer, priority: 20);
        MenuRegistry.RegisterSeparator(file, priority: 30);
        MenuRegistry.Register($"{file}/{Loc.Get("menu.file.exit")}", () => Game.Quit(), icon: EditorIcons.RightFromBracket, priority: 30);

        // Edit menu
        MenuRegistry.Register($"{edit}/{Loc.Get("menu.edit.undo")}", () => Undo.PerformUndo(),
            isEnabled: () => Undo.CanUndo,
            dynamicLabel: () => Undo.UndoDescription, icon: EditorIcons.ArrowRotateLeft, shortcut: "Global/Undo");
        MenuRegistry.Register($"{edit}/{Loc.Get("menu.edit.redo")}", () => Undo.PerformRedo(),
            isEnabled: () => Undo.CanRedo,
            dynamicLabel: () => Undo.RedoDescription, icon: EditorIcons.ArrowRotateRight, shortcut: "Global/Redo");
        MenuRegistry.RegisterSeparator(edit);
        GUI.SceneView.SceneViewMenu.RegisterEditMenu(edit);
        MenuRegistry.RegisterSeparator(edit);
        MenuRegistry.Register($"{edit}/{Loc.Get("menu.edit.project_settings")}", () => OpenPanel<ProjectSettingsPanel>(), icon: EditorIcons.Sliders);
        MenuRegistry.Register($"{edit}/{Loc.Get("menu.edit.preferences")}", () => OpenPanel<PreferencesPanel>(), icon: EditorIcons.Gear);

        // All [MenuItem] methods: populates Assets/Create/*, Window/*, GameObject/*, and any custom roots
        MenuItemAttribute.PopulateMenuRegistry();

        // Window menu: Spacing Presets and Dock Layout go at the bottom, after the panels, which come from
        // [MenuItem("Window/...")]. It uses the same untranslated name as those, so that both end up in one menu.
        string window = "Window";
        MenuRegistry.RegisterSeparator(window);
        string spacing = $"{window}/{Loc.Get("menu.window.spacing_presets")}";
        foreach (LayoutPreset preset in ThemePresets.Layouts)
            MenuRegistry.Register($"{spacing}/{preset.Name}", () => PreferencesPanel.ApplyLayout(EditorSettings.Instance, preset),
                isChecked: () => preset.Matches(EditorSettings.Instance.Theme));
        MenuRegistry.RegisterBranchIcon(spacing, EditorIcons.ArrowsLeftRightToLine);
        string dock = $"{window}/{Loc.Get("menu.window.dock_layout")}";
        MenuRegistry.Register($"{dock}/{Loc.Get("menu.window.reset_layout")}", ResetDockLayout, isEnabled: () => !Program.PlayMode);
        // Disabled while SaveProjectState would leave the layout unsaved, so the toast never claims a save that did not happen
        MenuRegistry.Register($"{dock}/{Loc.Get("menu.window.save_layout")}", () =>
        {
            SaveProjectState();
            Toasts.Success(Loc.Get("save.saved"), Loc.Get("save.layout"));
        }, isEnabled: () => Project.Current != null && !Program.PlayMode && !Application.IsPlaying);
        MenuRegistry.RegisterBranchIcon(dock, EditorIcons.TableColumns);
        MenuRegistry.RegisterBranchIcon($"{window}/Debug", EditorIcons.Bug);

        // Remaining Assets menu items that live here due to needing OpenFileDialog or db access
        string assets = Loc.Get("menu.assets");
        // The same icon as the Project panel's Create submenu, rather than its first item's (Folder)
        MenuRegistry.RegisterBranchIcon("Assets/Create", EditorIcons.FileCirclePlus);
        MenuRegistry.RegisterSeparator(assets);
        MenuRegistry.Register($"{assets}/{Loc.Get("menu.assets.refresh")}", () =>
        {
            if (Project.Current != null)
            {
                EditorAssetBackend.Instance?.Dispose();
                var db = new EditorAssetBackend(Project.Current);
                db.Initialize();
            }
        }, icon: EditorIcons.Rotate);
        MenuRegistry.Register($"{assets}/{Loc.Get("menu.assets.reimport_all")}", () =>
        {
            EditorAssetBackend? db = EditorAssetBackend.Instance;
            if (db == null) return;
            foreach (AssetEntry? entry in db.GetAllEntries().ToList())
                db.ForceReimport(entry.Guid);
            Runtime.Debug.Log("[AssetDatabase] Reimported all assets.");
        }, icon: EditorIcons.FileImport);
        MenuRegistry.RegisterSeparator(assets);
        MenuRegistry.Register($"{assets}/{Loc.Get("menu.assets.import_package")}", () =>
        {
            EditorApplication.OpenFileDialog(FileDialogMode.Open, path =>
            {
                if (path != null && System.IO.File.Exists(path))
                    GUI.Popups.PackageImportDialog.Open(path);
            },
            startPath: Project.Current?.PackagesPath,
            filters: ["*.prowlpackage"],
            filterLabels: [Loc.Get("editor.filter_package")]);
        }, icon: EditorIcons.FileZipper);
    }

    // ================================================================
    //  Script Compilation
    // ================================================================

    /// <summary>
    /// Called by <see cref="ScriptAssemblyManager"/> right after the new script assemblies are
    /// loaded. Re-scans every registry against the fresh assemblies and reloads project settings.
    /// </summary>
    public void ReinitializeAfterReload()
    {
        ReinitializeRegistries();

        // New code, so anything reported once against the old assemblies gets to report again.
        Debug.ClearReportedOnce();
    }

    /// <summary>Transient toast shown while a script recompile is in progress.</summary>
    public void NotifyCompiling() => Toasts.Show("Compiling", "Compiling scripts...", ToastType.Info, 2f);

    /// <summary>Toast shown when scripts compiled successfully, whether rebuilt or taken from the cache.</summary>
    public void NotifyScriptsReloaded(string detail) => Toasts.Success("Scripts Reloaded", detail);

    /// <summary>Toast shown when a script recompile failed; the errors are in the console.</summary>
    public void NotifyCompileFailed() => Toasts.Error("Compile Failed", "See the console for the errors.");

    /// <summary>Toast shown when a live hot reload failed; the old code keeps running until the next reload.</summary>
    public void NotifyReloadFailed() => Toasts.Error("Hot Reload Failed", "Kept the old code running. Fix the error and save to retry.");

    private void ReinitializeRegistries()
    {
        // Scan-based registries and type caches the hot-reload walk can't re-derive: reset them so they
        // re-scan the new assemblies (picking up newly-compiled types and dropping removed ones). Runs on
        // both the migrate and initial-load paths.
        EditorRegistries.Reinitialize();
        Inspector.GameObjectInspector.ClearAddComponentCache();
        GizmoTypes.ClearCache();
        MenuRegistry.Clear();
        RegisterMenus();
    }

    // ================================================================
    //  Project Switching
    // ================================================================

    /// <summary>
    /// Saves the editor window position, size and maximization state.
    /// </summary>
    private static void SaveEditorWindowState()
    {
        EditorSettings.Instance.WindowX = Window.Position.X;
        EditorSettings.Instance.WindowY = Window.Position.Y;

        EditorSettings.Instance.WindowWidth = Window.Size.X;
        EditorSettings.Instance.WindowHeight = Window.Size.Y;

        EditorSettings.Instance.WindowMaximized = Window.State == WindowState.Maximized;

        EditorSettings.Instance.Save();
    }

    /// <summary>Clear editor caches: cached thumbnails, the saved dock layout (reset to default), and more.</summary>
    public void ClearEditorCache()
    {
        try { EditorAssetBackend.Instance?.RegenerateThumbnails(); }
        catch (Exception ex) { Runtime.Debug.LogWarning($"Failed to regenerate thumbnails: {ex.Message}"); }
        try
        {
            if (Project.Current != null && System.IO.File.Exists(Project.Current.EditorStatePath))
                System.IO.File.Delete(Project.Current.EditorStatePath);
        }
        catch (Exception ex) { Runtime.Debug.LogWarning($"Failed to clear layout: {ex.Message}"); }
        ResetDockLayout();
    }

    // ================================================================
    //  Edit commands
    // ================================================================

    // The Edit shortcuts and the commands they send to the focused panel
    private static readonly (string Id, EditCommand Command)[] s_editShortcuts =
    [
        ("Edit/Cut", EditCommand.Cut),
        ("Edit/Copy", EditCommand.Copy),
        ("Edit/Paste", EditCommand.Paste),
        ("Edit/Duplicate", EditCommand.Duplicate),
        ("Edit/Rename", EditCommand.Rename),
        ("Edit/Delete", EditCommand.Delete),
        ("Edit/FrameSelected", EditCommand.FrameSelected),
        ("Edit/SelectAll", EditCommand.SelectAll),
    ];

    /// <summary>
    /// Where the Edit menu and its shortcuts send their commands: the focused panel, if it takes them. When it does not,
    /// such as the Inspector or the Game view, this is <c>null</c> and the commands are greyed out.
    /// </summary>
    public IEditCommandTarget? EditTarget => FocusedPanel as IEditCommandTarget;

    /// <summary>
    /// The panel that takes keyboard input: the selected tab of the panel that was clicked last, with any mouse button.
    /// <c>null</c> when nothing has been clicked yet, or that panel has since closed or been hidden behind a maximized one,
    /// or the leaf that was clicked is no longer in the layout.
    /// </summary>
    public DockPanel? FocusedPanel
    {
        get
        {
            if (_dockSpace.FocusedNode is not { Tabs: { } tabs } node || node.ActiveTabIndex < 0 || node.ActiveTabIndex >= tabs.Count)
                return null;
            DockPanel panel = tabs[node.ActiveTabIndex];
            // The leaf the dock shows the panel in must be the focused leaf itself, not just hold the panel: a leaf
            // set aside by a maximize, or a maximize's stand-in once the layout is back, is not drawn.
            return FindHostNode(panel) == node ? panel : null;
        }
    }

    /// <summary>
    /// Gives a panel keyboard focus when none has it: at startup, after the layout is replaced, or once the focused
    /// panel has closed. A leaf showing the Scene view is preferred, then the first docked leaf.
    /// </summary>
    private void EnsureFocusedPanel()
    {
        if (FocusedPanel != null) return;
        DockNode? node = FindLeaf(_dockSpace.Root, leaf => leaf.Tabs![leaf.ActiveTabIndex] is SceneViewPanel)
            ?? FindLeaf(_dockSpace.Root, _ => true);
        if (node != null) _dockSpace.FocusedNode = node;
    }

    /// <summary>The first leaf, in layout order, that shows a tab and matches <paramref name="match"/>.</summary>
    private static DockNode? FindLeaf(DockNode? node, Func<DockNode, bool> match)
    {
        if (node == null) return null;
        if (node.IsLeaf)
            return node.Tabs is { Count: > 0 } tabs && node.ActiveTabIndex >= 0 && node.ActiveTabIndex < tabs.Count && match(node) ? node : null;
        return FindLeaf(node.ChildA, match) ?? FindLeaf(node.ChildB, match);
    }

    /// <summary>Whether a panel takes keyboard input, so its shortcuts should run. See <see cref="FocusedPanel"/>.</summary>
    /// <param name="panel">The panel to check.</param>
    /// <returns><c>true</c> if <paramref name="panel"/> is the focused panel; otherwise <c>false</c>.</returns>
    public static bool IsFocused(DockPanel panel) => Instance?.FocusedPanel == panel;

    /// <summary>
    /// Whether a dialog, file dialog or menu is open over the panels. It has the keys then, so the shortcuts that act on
    /// the focused panel stand down, as they did when they needed the pointer over the panel.
    /// </summary>
    private static bool PanelKeysBlocked => Modal.IsOpen || ContextMenu.IsOpen || FileDialog.IsOpen;

    /// <summary>
    /// Sends the Edit shortcuts to the focused panel, unless something claimed the key this frame or a dialog or menu
    /// is open.
    /// </summary>
    private void HandleEditShortcuts()
    {
        if (PanelKeysBlocked || EditTarget is not { } target) return;
        foreach ((string id, EditCommand command) in s_editShortcuts)
        {
            // Claimed first, as IsPressed claims the key itself
            if (ShortcutManager.IsClaimed(id) || !ShortcutManager.IsPressed(id)) continue;
            if (target.CanExecute(command)) target.Execute(command);
            return;
        }
    }

    /// <summary>
    /// Maximizes the focused panel, or brings the layout back if it is the maximized one. A panel in a floating window
    /// can't be maximized, so the key does nothing there, nor while a dialog or menu is open. The key is kept from the
    /// game, as the play keys are.
    /// </summary>
    private void HandleMaximizeShortcut()
    {
        if (PanelKeysBlocked || ShortcutManager.IsClaimed("Global/ToggleMaximize") || !ShortcutManager.TryConsume("Global/ToggleMaximize")) return;
        if (FocusedPanel is { } panel) _panelMaximizer.RequestToggle(panel);
    }

    /// <summary>Puts the panels back in the editor's default arrangement.</summary>
    public void ResetDockLayout() => SetDockLayout(CreateDefaultLayout());

    /// <summary>Replace the whole docked layout, dropping any maximized panel along with the old one.</summary>
    private void SetDockLayout(DockNode root)
    {
        _panelMaximizer.Discard();
        _dockSpace.Root = root;
    }

    public void SaveDockLayout()
    {
        if (Project.Current == null || Program.PlayMode) return;
        try
        {
            // Save the layout as the user arranged it, which a maximized panel only covers for the moment.
            var layout = new DockSpace(_panelMaximizer.LayoutRoot);
            layout.FloatingWindows.AddRange(_dockSpace.FloatingWindows);
            string json = DockSerializer.Serialize(layout);
            System.IO.File.WriteAllText(Project.Current.EditorStatePath, json);
        }
        catch (Exception ex) { Runtime.Debug.LogError($"Failed to save layout: {ex.Message}"); }
    }

    private DockNode? LoadDockLayout()
    {
        if (Project.Current == null) return null;
        string path = Project.Current.EditorStatePath;
        if (!System.IO.File.Exists(path)) return null;
        try
        {
            string json = System.IO.File.ReadAllText(path);
            return DockSerializer.Deserialize(json, _dockSpace.FloatingWindows, (typeName, state) =>
            {
                if (s_panelFactories.TryGetValue(typeName, out Func<DockPanel?>? create)) return create();
                Type? type = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    type = asm.GetType(typeName);
                    if (type != null && typeof(DockPanel).IsAssignableFrom(type)) break;
                    type = null;
                }
                if (type == null) return null;
                var panel = Activator.CreateInstance(type) as DockPanel;
                if (panel != null && state != null)
                    try { panel.RestoreState(state); } catch { }
                return panel;
            });
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"Failed to load layout: {ex.Message}");
            return null;
        }
    }

    /// <summary>Save layout and settings for the current project.</summary>
    public void SaveProjectState()
    {
        if (Project.Current == null || Program.PlayMode) return;
        SaveEditorWindowState();

        // Skip layout persistence while the game is running panel state snapshots
        // (selection, scene-view camera) would capture the transient playmode state
        // and overwrite authoring state on next open.
        if (!Application.IsPlaying)
            SaveDockLayout();

        EditorRegistries.SaveSettings();
    }

    // ================================================================
    //  Play Mode
    // ================================================================

    /// <summary>
    /// Raised when something asks to start or stop play mode, before any of it happens. A handler with
    /// work the user has to resolve first holds the transition with
    /// <see cref="PlayModeRequest.Defer"/> and asks again once they have.
    /// </summary>
    public static event Action<PlayModeRequest> PlayModeRequested;

    /// <summary>Asks to start play mode. Held if any handler has something outstanding.</summary>
    public static void RequestPlayMode()
    {
        if (Application.IsPlaying || Instance == null || IsOpeningProject) return;

        if (Held(entering: true)) return;

        Instance.EnterPlayMode();
    }

    /// <summary>Asks to stop play mode. Held if any handler has something outstanding.</summary>
    public static void RequestExitPlayMode()
    {
        if (!Application.IsPlaying || Instance == null) return;

        if (Held(entering: false)) return;

        Instance.ExitPlayMode();
    }

    /// <summary>Asks for whichever of the two is the opposite of now, which is what the play button does.</summary>
    public static void RequestTogglePlayMode()
    {
        if (Application.IsPlaying) RequestExitPlayMode();
        else RequestPlayMode();
    }

    private static bool Held(bool entering)
    {
        var request = new PlayModeRequest(entering);

        try
        {
            PlayModeRequested?.Invoke(request);
        }
        catch (Exception ex)
        {
            // A handler that throws must not leave the play button dead. Letting the transition
            // through is the safer failure: the alternative is an editor that cannot be played in
            // and does not say why.
            Runtime.Debug.LogException($"A play mode handler threw, so the transition went ahead anyway", ex);
            return false;
        }

        if (!request.IsDeferred) return false;

        Runtime.Debug.Log($"{(entering ? "Entering" : "Exiting")} play mode is waiting on {request.DeferredBy}.");
        return true;
    }

    // The preference stays a bool so saved settings still load, and on keeps the adaptive vsync it has always meant.
    private static VSyncMode EditorVSync(EditorSettings settings) => settings.VSync ? VSyncMode.Adaptive : VSyncMode.Mailbox;

    /// <summary>
    /// Puts the editor's vsync and frame rate preferences back in charge. Does nothing while the
    /// game is playing, which is what leaves play mode free to pace itself.
    /// </summary>
    internal static void ApplyFramePacing()
    {
        if (Application.IsPlaying) return;

        EditorSettings settings = EditorSettings.Instance;
        Application.VSync = EditorVSync(settings);

        int limit = settings.TargetFrameRate;
        int unfocused = settings.UnfocusedFrameRate;
        if (!Window.IsFocused && !CliServer.IsActive && unfocused > 0 && (limit == 0 || unfocused < limit))
            limit = unfocused;
        Application.TargetFrameRate = limit;
    }

    // Logs can come from any thread, so the pause itself waits for the next frame.
    private static volatile bool s_pauseRequested;

    private static void PauseOnLog(LogEvent e)
    {
        if (!Application.IsPlaying || IsPlayPaused) return;
        PauseOnLog mode = Preferences.Get<PlayModePreferences>().PauseOn;
        if (mode == GUI.Panels.PauseOnLog.ErrorsAndExceptions && e.Severity is LogSeverity.Error or LogSeverity.Exception
            || mode == GUI.Panels.PauseOnLog.ExceptionsOnly && e.Severity == LogSeverity.Exception)
            s_pauseRequested = true;
    }

    private void EnterPlayMode()
    {
        if (Application.IsPlaying) return;

        // Play copies the edit world, which is dormant under an isolated session such as prefab editing.
        if (IsolatedWorld.Current is { } isolated)
        {
            Runtime.Debug.LogWarning($"Leave editing {isolated.Name} before entering play mode.");
            return;
        }

        PlayModePreferences prefs = Preferences.Get<PlayModePreferences>();
        if (prefs.SaveSceneOnPlay && EditorSceneManager.HasDirtyScenes)
            EditorSceneManager.SaveAll();
        if (prefs.ClearConsoleOnPlay) ConsolePanel.Clear();

        // Save active tab (to restore on stop)
        SaveActiveTab();

        // Scene changes queued this frame land before the copy is made.
        EditorSceneManager.ApplyPendingNow();

        // An edit the inspector never saw is only a raw value on the objects. Record it as an override first, so the
        // play copy carries it as one.
        PrefabUtility.ReconcileOpenScene();

        // Built before anything else changes, so a failure leaves the edit world awake and the editor usable.
        Scene playWorld;
        try { playWorld = EditorSceneManager.PreparePlayWorld(); }
        catch (Exception e)
        {
            Runtime.Debug.LogException("[Play] Building the play world threw, so play mode did not start", e);
            return;
        }

        try { StartPlayMode(playWorld); }
        catch (Exception e)
        {
            Runtime.Debug.LogException("[Play] Starting play mode threw, so the editor went back to edit mode", e);
            AbandonPlayMode(playWorld);
            return;
        }

        if (prefs.GameViewOnPlay != GameViewOnPlay.Nothing)
            FocusPanel(typeof(GameViewPanel));
        // A maximized panel would hide the focused Game view behind it, so the Game view takes its place.
        // Reset first, so nothing a previous session left behind (an exit that threw) carries into this one.
        _maximizedForPlay = false;
        _maximizedBeforePlay = null;
        DockPanel? maximizedBefore = _panelMaximizer.MaximizedPanel;
        bool maximize = prefs.GameViewOnPlay == GameViewOnPlay.Maximize ||
            (prefs.GameViewOnPlay == GameViewOnPlay.Focus && maximizedBefore != null);
        if (maximize && FindOpenPanel<GameViewPanel>() is GameViewPanel gameView && _panelMaximizer.Maximize(gameView))
        {
            _maximizedForPlay = true;
            _maximizedBeforePlay = maximizedBefore;
        }

        // The editor's vsync and frame limit are its preference, not the game's, so play starts paced as the project
        // says and whatever the game's own code sets from here is what it runs at.
        Application.VSync = Application.GameVSync;
        Application.TargetFrameRate = Application.GameTargetFrameRate;

        Runtime.Debug.Log("Entered play mode.");
    }

    private void StartPlayMode(Scene playWorld)
    {
        // An edit made this frame, typed or flushed, belongs to the edit history set aside here.
        _savedEditUndo = Undo.PushContext();
        _dirtyAssetCopies = EditorUtility.CopyDirtyAssets();

        // The edit world sleeps untouched through play, so its selection comes back on exit.
        _savedSelection = Selection.TakeSnapshot();
        Selection.Clear();

        // Set play mode flags BEFORE loading so OnEnable/Start gates pass
        Application.IsPlaying = true;

        // Push play-mode input handler (only forwards input when Game View focused)
        Input.PushHandler(new GameViewInputHandler(Input.Current));

        EnteringPlayMode?.Invoke();

        // The edit world goes dormant and the play world starts in a fresh session, with OnEnable and Start.
        EditorSceneManager.EnterPlayWorld(playWorld);
    }

    // Puts everything a failed StartPlayMode may have set up back the way edit mode had it.
    private void AbandonPlayMode(Scene playWorld)
    {
        Application.IsPlaying = false;
        Guarded("Exiting play mode", () => ExitingPlayMode?.Invoke());
        if (Input.Current is GameViewInputHandler) Input.PopHandler();
        Guarded("Destroying the play world", () => EditorSceneManager.AbandonPlayWorld(playWorld));
        Guarded("Reverting assets play changed", RevertAssetsAfterPlay);
        Guarded("Restoring dirty assets", () => EditorUtility.RestoreDirtyAssets(_dirtyAssetCopies));
        _dirtyAssetCopies = [];
        EditorSceneManager.ReturnToEditWorld();
        if (_savedEditUndo != null) Undo.PopContext(_savedEditUndo);
        _savedEditUndo = null;
        if (_savedSelection is { } selection) Selection.RestoreSnapshot(selection);
        _savedSelection = null;
    }

    private void ExitPlayMode()
    {
        if (!Application.IsPlaying) return;

        // Clear flags first
        Application.IsPlaying = false;

        Guarded("Exiting play mode", () => ExitingPlayMode?.Invoke());

        // Play objects go with the play world. The edit selection comes back once the edit world is bound again.
        Selection.Clear();

        // The play history goes with the play scene, and the edit history comes back unless the preference drops it.
        OrigamiUI.TextFieldCommits.DiscardAll();
        PaperInstance?.ClearFocus();
        Undo.ClearPending();
        Undo.PopContext(_savedEditUndo);
        _savedEditUndo = null;
        if (!Preferences.Get<PlayModePreferences>().KeepUndoHistory) Undo.Clear();

        // The play world tears down in its own session, which then ends, so nothing still awaiting resumes against
        // the edit world. Assets go back to what they were before the edit world wakes again.
        // Each step guarded, so one that throws never keeps the edit world from coming back.
        Guarded("Destroying the play world", EditorSceneManager.DestroyPlayWorld);
        Guarded("Reverting assets play changed", RevertAssetsAfterPlay);
        Guarded("Restoring dirty assets", () => EditorUtility.RestoreDirtyAssets(_dirtyAssetCopies));
        _dirtyAssetCopies = [];
        EditorSceneManager.ReturnToEditWorld();
        if (_savedSelection is { } selection) Selection.RestoreSnapshot(selection);
        _savedSelection = null;

        // Don't inherit cursor state the game left behind
        Input.CursorLockState = CursorLockMode.None;
        Input.CursorVisible = true;

        // Pop play-mode input handler
        if (Input.Current is GameViewInputHandler)
            Input.PopHandler();
        GameViewInputHandler.ClearSuppressedKeys();
        SimulatedInput.Clear();
        FindOpenPanel<GameViewPanel>()?.ForgetGamePaper();

        // Undo play mode's swap: end the Game view maximize it made, then maximize again whatever the user had
        // maximized before play. Any change the user made to the maximize during play (F3, a double-click) is kept.
        bool undoSwap = _maximizedForPlay && _panelMaximizer.MaximizedPanel is GameViewPanel;
        DockPanel? maximizedBefore = _maximizedBeforePlay;
        _maximizedForPlay = false;
        _maximizedBeforePlay = null;
        if (undoSwap)
            _panelMaximizer.Restore();

        // Restore the previously active tab
        RestoreActiveTab();

        if (undoSwap && maximizedBefore != null)
            _panelMaximizer.Maximize(maximizedBefore);

        ApplyFramePacing();

        Runtime.Debug.Log("Exited play mode.");

        if (Program.PlayMode) Window.Stop(force: true);
    }

    /// <summary>Opens the project's first build scene, or the last open scenes when it has none, and plays it.</summary>
    private void StartPlayOnly()
    {
        if (ScriptAssemblyManager.LastCompile is { Success: false })
        {
            Runtime.Debug.LogError("[Play] Scripts failed to compile, so the project cannot play.");
            Environment.ExitCode = 1;
            Window.Stop(force: true);
            return;
        }

        BuildSettings build = EditorRegistries.GetSettings<BuildSettings>();
        Guid first = build.Scenes.FirstOrDefault(s => s.Enabled && s.SceneGuid != Guid.Empty)?.SceneGuid ?? Guid.Empty;
        SceneAsset startScene = AssetDatabase.Get<SceneAsset>(first);
        if (startScene.IsValid()) EditorSceneManager.Open(startScene, force: true);
        else EditorSceneManager.EnsureSceneLoaded();

        RequestPlayMode();
    }

    private static void Guarded(string what, Action step)
    {
        try { step(); }
        catch (Exception e) { Runtime.Debug.LogException($"[Play] {what} threw", e); }
    }

    // Nothing a play session does to a project asset outlives it, so every loaded one is unloaded and read again. Built-in
    // assets stay, since the editor draws with them.
    private void RevertAssetsAfterPlay()
    {
        foreach (Asset asset in AssetDatabase.All.ToList())
            if (asset.IsLoaded && !AssetDatabase.IsBuiltIn(asset))
                AssetDatabase.Reload(asset);
        AssetDatabase.Walk();
    }

    /// <summary>Whether play mode is on and its world is paused.</summary>
    internal static bool IsPlayPaused => Application.IsPlaying && Scene.HasMain && Scene.Main.Paused;

    internal static void TogglePause()
    {
        if (!Application.IsPlaying || !Scene.HasMain) return;
        Scene.Main.Paused = !Scene.Main.Paused;
    }

    /// <summary>Pauses the play world and runs exactly one frame of it.</summary>
    internal static void StepOneFrame()
    {
        if (!Application.IsPlaying || !Scene.HasMain) return;
        Scene.Main.Paused = true;
        Scene.Main.RequestStep();
    }

    // ================================================================
    //  Tab Focus Helpers
    // ================================================================

    private void SaveActiveTab()
    {
        _savedActiveTabNode = FindNodeContainingPanel(_panelMaximizer.LayoutRoot, typeof(GameViewPanel));
        if (_savedActiveTabNode == null)
        {
            foreach (FloatingWindow fw in _dockSpace.FloatingWindows)
            {
                _savedActiveTabNode = FindNodeContainingPanel(fw.Node, typeof(GameViewPanel));
                if (_savedActiveTabNode != null) break;
            }
        }
        _savedActiveTabIndex = _savedActiveTabNode?.ActiveTabIndex ?? -1;
    }

    private void RestoreActiveTab()
    {
        if (_savedActiveTabNode?.Tabs != null && _savedActiveTabIndex >= 0
            && _savedActiveTabIndex < _savedActiveTabNode.Tabs.Count)
        {
            _savedActiveTabNode.ActiveTabIndex = _savedActiveTabIndex;
        }
        _savedActiveTabNode = null;
        _savedActiveTabIndex = -1;
    }

    /// <summary>Brings the first panel of a type to the front of its leaf and gives it keyboard focus.</summary>
    private void FocusPanel(Type panelType)
    {
        // Behind a maximized panel this only picks the tab its leaf will show once the layout is back.
        DockNode? node = FindNodeContainingPanel(_panelMaximizer.LayoutRoot, panelType);
        if (node == null)
        {
            foreach (FloatingWindow fw in _dockSpace.FloatingWindows)
            {
                node = FindNodeContainingPanel(fw.Node, panelType);
                if (node != null) break;
            }
        }

        if (node?.Tabs != null)
        {
            for (int i = 0; i < node.Tabs.Count; i++)
            {
                if (node.Tabs[i].GetType() == panelType)
                {
                    node.ActiveTabIndex = i;
                    _dockSpace.FocusedNode = node;
                    return;
                }
            }
        }
    }

    /// <summary>Brings one particular panel to the front of whatever leaf holds it, and gives it keyboard focus.</summary>
    /// <param name="panel">The panel to focus.</param>
    public void FocusPanelInstance(DockPanel panel)
    {
        if (ShowPanelInstance(panel) is { } node) _dockSpace.FocusedNode = node;
    }

    /// <summary>Brings one particular panel to the front of whatever leaf holds it, leaving keyboard focus where it is.</summary>
    /// <param name="panel">The panel to show.</param>
    /// <returns>The leaf that holds the panel, or <c>null</c> if it is not open or is hidden behind a maximized panel.</returns>
    public DockNode? ShowPanelInstance(DockPanel panel)
    {
        DockNode? node = FindHostNode(panel);
        if (node?.Tabs == null) return null;

        int index = node.Tabs.IndexOf(panel);
        if (index < 0) return null;
        node.ActiveTabIndex = index;
        return node;
    }

    /// <summary>The leaf the dock shows a panel in, docked or floating. Null for a panel hidden behind a maximized one.</summary>
    private DockNode? FindHostNode(DockPanel panel)
    {
        // A plain loop rather than LINQ: this runs several times a frame, for every panel that asks whether it is focused.
        if (FindNodeContainingInstance(_dockSpace.Root, panel) is { } docked) return docked;
        foreach (FloatingWindow fw in _dockSpace.FloatingWindows)
            if (FindNodeContainingInstance(fw.Node, panel) is { } floating) return floating;
        return null;
    }

    private static DockNode? FindNodeContainingInstance(DockNode? node, DockPanel panel)
    {
        if (node == null) return null;
        if (node.IsLeaf) return node.Tabs != null && node.Tabs.Contains(panel) ? node : null;
        return FindNodeContainingInstance(node.ChildA, panel) ?? FindNodeContainingInstance(node.ChildB, panel);
    }

    private static DockNode? FindNodeContainingPanel(DockNode? node, Type panelType)
    {
        if (node == null) return null;
        if (node.IsLeaf && node.Tabs != null)
        {
            foreach (DockPanel tab in node.Tabs)
                if (tab.GetType() == panelType)
                    return node;
            return null;
        }
        return FindNodeContainingPanel(node.ChildA, panelType)
            ?? FindNodeContainingPanel(node.ChildB, panelType);
    }

    // ================================================================
    //  Scene Control Editor overrides Game's default scene lifecycle
    // ================================================================

    /// <summary>
    /// Editor does NOT auto-update the scene. SceneView handles it.
    /// </summary>
    /// <summary>
    /// Runs work on the main thread and waits for it, for a background task that has to touch the open scene or the
    /// asset database. Runs it at once on the main thread, or where no editor frame loop runs, such as a command line
    /// build or a test.
    /// </summary>
    public static void RunOnMainThread(Action work)
    {
        if (Program.BuildMode || Instance == null) work();
        else if (s_closing) throw new OperationCanceledException("The editor is closing, so the main thread no longer takes work.");
        else GameTask.Run(work);
    }

    private static volatile bool s_closing;

    internal static bool IsClosing => s_closing;

    /// <summary>
    /// Saves the scene tool settings and window state, then stops the main thread taking work and shuts down the
    /// CLI server. Runs first in the engine's shutdown, so the settings are saved before anything is torn down.
    /// </summary>
    public override void Closing()
    {
        if (!Program.PlayMode)
        {
            SceneToolManager.StoreSettings();
            if (Window.IsCreated) SaveEditorWindowState();
        }

        s_closing = true;
        CliServer.Shutdown();

        // Cancels package work that has not started changing the project, and waits for any that has.
        Packages.PackageManager.Detach();
        base.Closing();
    }

    public override void OnUpdate()
    {
        using FrameStatScope stats = FrameStats.Editor.Scope();

        Tasks.EditorTask.Poll();
        PreviewWidget.ReleaseUndrawn();
        Packages.EditorPackageHost.Tick();

        // The engine ticks the play world. The edit and prefab worlds are the editor's to tick, where only
        // [ExecuteAlways] components run.
        if (Scene.HasMain && EditorSceneManager.EditedWorld is { Mode: SceneMode.Edit, State: SceneState.Running } edited)
            edited.Tick(Runtime.Time.UnscaledDeltaTime);
    }

    public override void BeginRender()
    {
        _sceneGizmosDrawn = false;
    }

    /// <summary>Queues component gizmos once per rendered frame, on demand from a visible Scene view.</summary>
    internal void DrawSceneGizmos(Runtime.Resources.Scene scene)
    {
        if (_sceneGizmosDrawn || !scene.IsValid()) return;
        _sceneGizmosDrawn = true;

        // The scene view picks gizmos, so this pass records what each one can be clicked by.
        bool prevRecord = GizmoBuilder.RecordHitboxes;
        GizmoBuilder.RecordHitboxes = true;
        try
        {
            using FrameStatScope gizmoStats = EditorFrameStats.Gizmos.Scope();
            // Visible Scene views keep their gizmos while playing as well as while editing.
            scene.DrawGizmos();

            using Scene.SceneScope active = scene.Enter();
            if (Selection.Count > 0)
            {
                // Selected gizmos draw for the selection and everything below it, each GameObject once
                // even when a parent and its child are both selected.
                s_selectedGizmoObjects.Clear();
                foreach (GameObject go in Selection.GetSelected<GameObject>())
                    CollectSelectedGizmoObjects(go);
                foreach (GameObject go in s_selectedGizmoObjects)
                {
                    if (go.IsHiddenInSceneView) continue;
                    foreach (Component comp in go.GetComponents())
                    {
                        if (!GizmoFilter.IsEnabled(comp.GetType())) continue;
                        using GizmoBuilder.OwnerScope owner = GizmoBuilder.Owner(comp);
                        comp.DrawGizmosSelected();
                    }
                }
            }
        }
        finally
        {
            GizmoBuilder.RecordHitboxes = prevRecord;
        }
    }

    private static readonly HashSet<GameObject> s_selectedGizmoObjects = [];

    private static void CollectSelectedGizmoObjects(GameObject go)
    {
        if (go.IsNotValid() || !s_selectedGizmoObjects.Add(go)) return;
        foreach (GameObject child in go.Children)
            CollectSelectedGizmoObjects(child);
    }

    // ================================================================
    //  Default Layout
    // ================================================================

    private static DockNode CreateDefaultLayout()
    {
        // Unity-style: Inspector down the right, Hierarchy beside the viewport, Project and Console tabbed along the bottom.
        return DockNode.Split(SplitDirection.Horizontal, 0.78f,
            DockNode.Split(SplitDirection.Vertical, 0.65f,
                // Top: Hierarchy (20%) | Scene and Game tabs.
                DockNode.Split(SplitDirection.Horizontal, 0.2f,
                    DockNode.Leaf(new HierarchyPanel()),
                    DockNode.Leaf(new SceneViewPanel(), new GameViewPanel())
                ),
                // Bottom: Project and Console tabs.
                DockNode.Leaf(new ProjectPanel(), new ConsolePanel())
            ),
            // Right column: Inspector, full height.
            DockNode.Leaf(new InspectorPanel())
        );
    }
}
