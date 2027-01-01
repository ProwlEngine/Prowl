---
name: prowl-cli
description: Drive the Prowl editor from the terminal with the prowl CLI, which starts the editor if needed and can close it. Use for building or changing scenes, creating and editing assets, writing and compiling scripts, entering play mode to test, simulating input, taking screenshots, and building the game.
---

# Driving the Prowl editor

Run the CLI from the project root (from a subfolder use the path to it, such as `../../Library/prowl`):

- bash: `Library/prowl <verb> ...`
- cmd or PowerShell: `Library\prowl.cmd <verb> ...`

If no editor has the project open, every verb except `status` and `quit` starts the editor and waits for it to finish opening the project, which can take a few minutes. Pass `--no-launch` to fail instead. If the project was saved with an older version of Prowl, starting the editor fails until you pass `--migrate`, which keeps the originals of the files that change in `Backups`, or `--migrate --no-backup`, which keeps no backup. Older versions can't open the project afterwards, so ask the user before passing either. If the migration fails, the project is left as it was, and the error names the file to fix or remove. After migrating, run `command logs --level warning`, which lists anything that has to be changed by hand. `status` reports whether an editor is running without starting one.

The verbs are `status`, `quit`, `command`, `eval` and `eval_file`. `quit` closes the editor and waits for it to exit. It refuses while anything is unsaved: `quit --save` saves every changed scene and the prefab or model being edited first (stop play mode first, and give never saved scenes a path with `scene --action saveas`), and `quit --discard` loses the changes. With no editor running, `quit` does nothing and succeeds. **Every command in this guide runs as `Library/prowl command <name> ...`**, for example `Library/prowl command tree --depth 2`. `Library/prowl command` on its own lists every command with its arguments and defaults.

Arguments are positional in declared order, or `--name value`, or `--name=value`. A bool flag needs no value. Everything after `--` is positional. An argument that is just `-` is read from stdin, for example `command set /Player:Stats --values - < stats.json`. Add `--json` for raw JSON and `--timeout <seconds>` for long commands. Exit code 0 is success, 1 is an error with the reason on stderr, 130 is cancelled. Logs written while a command ran come back on stderr too.

## Refs

Every command addresses things the same way:

| Ref | Means |
| --- | --- |
| `/Player/Camera` | GameObject by hierarchy path. `/Enemy[1]` picks the second of two siblings named Enemy |
| `#3f2a...` | Scene object or asset by GUID. Results always include the id |
| `/Player:Rigidbody3D` | A component on that object. `:Type[1]` picks the second of that type |
| `@selection` | The selected GameObject, or all selected ones where a list is accepted |
| `Models/Gun.fbx` | Asset path, relative to the Assets folder |
| `Models/Gun.fbx#Fire` | Sub asset inside a file, such as an animation clip or mesh in a model |
| `scene:Level2:/Player` | Look in one open scene only, before any scene ref, such as `scene:Level2:#3f2a...` |

Results describe objects as `{id, path, name}`, plus `scene` when more than one scene is open, components as `{id, ref, type}`, assets as `{guid, path, type}`. Reuse the `path` or `id` from a result in the next command.

## Workflow

1. Orient: `status`, `tree --depth 2`, `logs --level warning`.
2. Look up the API before writing code: `api --search Rigidbody`, `api --type CharacterController`, `api --type Transform --member Rotate`, `--inherited` to include base classes. Prowl is not Unity, so do not guess signatures.
3. Write scripts as `.cs` files under `Assets` (or `script Scripts/Gun --template Component`), then `compile`. It waits for the hot reload and returns errors with file, line and column. Fix them and compile again until `ok` is true.
4. Build the scene with the commands below, then `scene --action save`, which saves every changed scene (or `scene --action saveas --path Scenes/Level.scene` for the active one).
5. Check your work: `play --action start`, `input`, `play --action wait --seconds 2`, read state with `get`, `logs --level error`, `screenshot`, then `play --action stop`.
6. If you launched the editor (`startedFromCli` is true in `status`), close it with `quit` once you are done. Otherwise leave it open.

Scene, component, field, material, import settings (`importer`), prefab and graph edits are one undo step each, and `undo` and `undo --redo` step through them outside play mode. File operations (`asset create`, `copy`, `move`, `delete`, `import`, `script`) and `eval` are not undoable, and `asset delete` is permanent.

## Scenes and objects

- `scene` lists the open scenes with whether each is loaded, active and dirty. Several can be open at once: `scene --action openadditive --path Scenes/Lighting.scene` adds one, then `load`, `unload`, `remove` and `setactive` take `--scene <name>`. New objects go into the active scene, or into the scene of their parent, or `go create --scene <name>`. `tree` groups roots under their scene. A reference field never points into another scene: moving an object to another scene clears such references.
- `scene --action new` makes a scene with a Main Camera (configured with `VolumeProfile.CreateCameraDefault("Main Camera Profile")`: `TonemappingMode.ACES` and `AutoExposure` enabled), a Directional Light, and Floor, Cube and Cube (1), none of which have colliders. Delete what you do not need.
- `go create --name Gun --parent /Player --position '[0,1,0]' --components Rigidbody3D,BoxCollider`. Quote JSON arrays, unquoted brackets are a shell glob.
- `go create --prefab Models/Gun.fbx --parent /Player/Hand` instantiates a prefab or model
- `go rename|delete|duplicate|active|transform|parent --target <ref> ...`. Rotation is euler degrees. Positions are local unless `--world`. `go active --target /X --active false` deactivates.
- `component add /Player --type CharacterController --values '{"Height": 1.8}'`
- `component remove /Player:BoxCollider`, `component list /Player`
- `get /Player:CharacterController` shows every saved field and its current value. Always `get` first to learn the real field names.
- `set /Player:CharacterController Height 1.8`, or several at once with `--values '{"Height": 1.8, "Radius": 0.4}'`
- Field paths go inside: `Settings.Radius`, `Points[2]`, `Materials[0]`. Vectors and colors are arrays `[1, 2, 3]`.
- A string sets a reference: `set /Gun:Weapon Muzzle /Gun/Muzzle` for a scene object, `set /Cube:MeshRenderer "Materials[0]" Materials/Red.mat` for an asset.
- `menu --list --path GameObject` lists editor menu items. `menu --path "GameObject/3D Object/Cube"` runs one and returns the new selection. Without `--context`, create items parent the new object under the current selection, so run `select` with no refs first to create at the root. `GameObject/3D Object/*` primitives include a `MeshRenderer` and a matching collider (`BoxCollider`, `SphereCollider`, `CapsuleCollider`, `CylinderCollider`, `ConeCollider`, `MeshCollider`), whereas bare objects from `go create` do not. `--context /Player` runs it on an object, for example `menu --path "GameObject/Empty Child" --context /Player`.
- `select /Player --frame` selects and frames an object so the person watching can see it.

## Assets

- `asset find --type AnimationClip --query Run`, `asset info --path Models/Gun.fbx` (shows sub assets and dependencies)
- `asset create --path Materials/Metal --type Material` (`asset types` lists creatable types, plus `Folder`)
- After writing files into Assets yourself: `asset import --path <file>` or `asset refresh`
- `asset copy --path Materials/Metal.mat --to Materials/Red.mat` copies a file, folder or sub asset (`Models/Gun.fbx#Metal`) under a fresh GUID with the same import settings. Use it rather than copying a file together with its `.meta`, which reuses the original's GUID.
- `asset move --path A.mat --to B.mat`, `asset delete --path A.mat --confirm`, `asset reimport --path ...`
- `material Materials/Metal.mat` lists shader properties. `--values '{"base_color": [1, 0, 0, 1], "specular_roughness": 0.3, "base_color_map": "Textures/Metal.png"}'` sets them. `--shader <ref>` swaps the shader.
- `importer Models/Gun.fbx` shows import settings and sub assets. `--values` merges dotted keys and nested JSON objects into existing settings (preserving sibling keys), validates values against importer defaults when present, and reimports. Values keep their JSON type, so pass numbers as numbers: `--values '{"animation.rigType": 2}'` (0 none, 1 generic, 2 humanoid). Animation import settings are in the prowl-animation skill.
- `prefab create /Gun --path Prefabs/Gun`, then `prefab apply|revert|unpack|overrides --target <instance>`. `overrides` lists changed values and additions (components and objects the instance has and the prefab does not). `apply` writes both into the prefab.

`package` lists the installed packages. `package --action add --name prowl.xr` adds an engine package by name (or any source, such as a git url), `--action remove` removes one. Both wait for the scripts to compile.

Animation graphs are built with the `graph` command. See the prowl-animation skill.

## Play mode and testing

- `play --action start|stop|pause|resume|step|wait|status`. Each returns the errors logged meanwhile.
- `input --action key --keys W,ShiftLeft --seconds 1` holds keys, `input --action mouse --button 0`, `input --action mouse --position '[640,360]'` clicks at that point in game view pixels, as measured on a game screenshot, which presses UI buttons there, `input --action look --delta '[5,0]' --seconds 0.5`. Key names are listed in the prowl-scenes skill.
- `ui` reads and drives the game's Paper UI without measuring a screenshot. `ui tree --depth 4` and `ui query "Play"` list elements with their id, key, text and `[x, y, width, height]`. `ui click --query "Play"` clicks one, `ui scroll --query inventory --delta -3` turns the wheel over one (negative is down), and either takes `--id` when several match. `ui overflow` lists what the viewport or a clipping parent cuts off, with the pixels lost on each side, at the Game view's current resolution.
- `screenshot --view scene` or `--view game` saves a PNG and returns its path. Open the view first if it is not open with `menu --path Window/Game`; the Window items toggle, so running one on a panel that is already showing closes it.
- `logs --since <nextSeq>` returns only what is new since the last call.
- `status` lists `notices`, which are problems that need attention, such as script errors or packages to restore, and `tasks`, which is work running or waiting in the background, with `elapsedSeconds` for those running. Tell notices apart by `id`, as the text is in the editor's language. To wait for the editor to settle, repeat `status` until `compiling` is false and `tasks` is empty. Neither says how a task went, so check `lastCompile` and `logs` for that.
- `snapshot --action capture`, `snapshot_dump` and `snapshot_replay` inspect how a frame was rendered and write images of pass outputs. See the prowl-profiler skill.

## Building

`build --out Builds/Windows [--run] --timeout 1800` builds with the selected pipeline and waits. Each build goes into a new folder under `--out` named after the project, numbered when one exists already, such as `Builds/Windows/Game (1)`, so the last build stays runnable. The result's `output` is the folder. Without a larger `--timeout` the CLI gives up after 120 seconds while the build keeps running. The same goes for a first `compile` that restores NuGet packages and for long `play --action wait` calls. The build scene list must not be empty (see the eval recipes below). `compile` defines `PROWL_EDITOR` for every script, so editor only code that is not guarded with `#if PROWL_EDITOR` only fails in a build.

## eval

`eval '<C#>'` runs code on the editor main thread and returns the value. Statements with `return`, leading `using` lines and `await` work. For multi line code pipe it in with `eval -`. Use it for anything no command covers. It can be turned off in Editor Preferences. Changes made with eval mark modified scenes dirty and are not undoable, so run `scene --action save` to write them to disk. Recipes for things with no command:

```csharp
// prowl eval: add a tag and name layer 8
using Prowl.Editor.Projects.Settings;
var settings = EditorRegistries.GetSettings<TagsAndLayersSettings>();
if (!settings.Tags.Contains("Enemy")) settings.Tags.Add("Enemy");
settings.Layers[8] = "Weapon";
settings.Apply();
EditorRegistries.SaveSettings();
```

```csharp
// prowl eval: add the open scenes to the build scene list
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Projects.Settings;
var build = EditorRegistries.GetSettings<BuildSettings>();
foreach (OpenScene open in EditorSceneManager.OpenScenes)
    if (open.Scene.IsValid() && open.Path is { } path && !build.Scenes.Exists(s => s.SceneGuid == open.Scene.AssetID))
        build.Scenes.Add(new SceneBuildEntry { Path = path, SceneGuid = open.Scene.AssetID });
EditorRegistries.SaveSettings();
```

```csharp
// prowl eval: bake the first nav mesh surface in the scene
var surface = Scene.Main.GetAll<NavMeshSurface>(includeDisabled: true)[0]!;
return Prowl.Editor.Navigation.NavMeshBakeService.Instance.Start(surface);
```

## Gotchas

- Scene changes made in play mode are lost when play stops, and the CLI warns once per play session. Asset edits (`material`, `set` on an asset, `graph`, `importer`, `asset`) are saved to disk at once and stay. Stop play mode before making lasting scene edits.
- Entering or leaving play mode, every `compile`, and opening or creating a scene clear the undo history.
- `scene --action open`, `new`, `unload` and `remove` refuse to drop unsaved changes unless `--force`. Save first. The last loaded scene cannot be unloaded or removed, only replaced with `open`.
- A new script type exists only after `compile` succeeds. Add the component after that.
- Shell quoting: in bash wrap JSON in single quotes. Windows PowerShell 5.1 strips double quotes from arguments, so escape each one as \" inside single quotes, for example `--values '{\"Height\": 1.8}'`, or pipe a here string into `eval -`. PowerShell 7.3 and later pass single quoted JSON unchanged.
