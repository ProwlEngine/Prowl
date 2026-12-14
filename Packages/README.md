# Default packages

Engine features that live in their own package. `prowl.ocean` (runtime) and `prowl.input-editor`
(editor only) are working examples.

## Where packages come from

| You use | Packages come from | Updates |
|---|---|---|
| Released editor | Zips bundled with the editor, already compiled | Offered when a project opens and in the Package Manager |
| Editor from source | This folder | Same |
| `Prowl.Runtime` from NuGet | DLLs inside `Prowl.Runtime.nupkg` | The next `Prowl.Runtime` |
| `Prowl.Runtime` from source | This folder | Pull the repository |

### Editor

- New projects get the defaults, with no network needed. Older projects get any they were never
  offered. Removed ones stay removed until **Restore Default Packages** in the Package Manager.
- Opening a project restores its packages before scripts compile or a scene loads. The splash screen stays
  up until then, or until **Skip**. A version the editor doesn't carry has to be downloaded, so without a
  connection it reports an error.
- Older versions can be installed, and are marked deprecated. Command line builds never check for updates.
- The packages an editor carries hold their dlls, built with that editor, so a new project doesn't compile them.
  The version it carries always comes from the editor itself. Any other version is downloaded and compiled
  once, and so is a carried package that references one. To edit a default package, give it another source.
- Updating a package also updates the default packages that can't stay at their version beside it.
- **Stay on this version** in the Package Manager stops updates being offered. Choosing a version turns it
  on; turning it off follows updates again, moving to this engine's version if the kept one doesn't support it.
- An editor built from source uses this folder over the version in a project's lock, without
  changing the lock, unless the project pinned the package or updated past it.
- Unreleased packages are versioned `4.1.0+dev.<hash>`. A released editor replaces those with its own.

### NuGet

`Prowl.Runtime` references and loads every runtime package. To choose:

```xml
<!-- Leave one out. -->
<ProwlPackage Remove="prowl.ocean" />

<!-- Or leave all out with <ProwlDefaultPackages>false</ProwlDefaultPackages>, then add some back. -->
<ProwlPackage Include="prowl.ocean" />
```

Only C# apps load packages at startup; in F# or VB, pass each assembly to `EngineModules.Register` yourself. Packages are never
published to NuGet on their own.

### Runtime from source

Import `Packages/Prowl.Packages.props` at the top of your project and `Packages/Prowl.Packages.targets`
at the bottom, as `Samples/Runtime` does. The properties above work the same.

## Authoring

A runtime package and its editor package live together in a group folder, such as `Packages/Animation/prowl.animation`
and `Packages/Animation/prowl.animation.editor`. Group folders go one level down; the layout of each package is:

```
Packages/prowl.foo/
  package.json              its name matches the folder
  Runtime/                  sources and Prowl.Foo.asmdef
  Editor/                   sources and Prowl.Foo.Editor.asmdef (includePlatforms: Editor)
  .build/Prowl.Foo.csproj   one per asmdef, named the same; copy prowl.ocean's
```

```json
{
  "name": "prowl.foo",
  "displayName": "Foo",
  "description": "...",
  "license": "MIT",
  "dependencies": { "prowl.bar": { "source": "prowl:" } },
  "prowl": { "kind": "runtime" }
}
```

An editor-only package has `"kind": "editor"` and only `Editor/`. A `.build` project doesn't read its
asmdef, so repeat the asmdef's references there as `ProjectReference`s.

A small extra that needs another package, without depending on it, goes in a bridge: its own asmdef in the
package, with `"requires": ["prowl.other"]`. It only compiles while that package is installed.

The editor's bundle compiles each package once for the editor and every player, so package code can't test
`PROWL_EDITOR`, platform symbols or another package's `PACKAGE_*` with `#if`. Verification fails on it.

Register it in:

1. `Packages/defaults.json`, to bundle it with the editor. `core` offers its updates in a dialog, and
   `"newProjects": false` leaves it out of new projects.
2. `Packages/Prowl.Packages.props`, for a runtime package, to bundle it with `Prowl.Runtime`.
3. `Prowl.slnx`, under `/Packages/`.

Packages see only public engine API, and the engine can't reference them. When moving a type out of
the engine, keep its namespace and mark it `[MovedFrom("Prowl.Runtime")]` so saved data still loads.

Building `Prowl.Runtime` or `Prowl.Editor` compiles the packages, and fails if one doesn't compile.

### NuGet dependencies

List each in `package.json`, under its id in lowercase, and repeat it in the `.build` project:

```json
"jitter2": { "source": "nuget:Jitter2", "version": "2.15.0" },
"prowl.recast": { "source": "nuget:Prowl.Recast" }
```

```xml
<PackageReference Include="Jitter2" Version="2.15.0" />
<ProjectReference Include="$(ProwlRoot)Anthology/Recast/Recast/Prowl.Recast.csproj" />
```

A library in `Anthology/` takes no version. Its assembly goes into the package's `Plugins/` when packed, unless the
engine already ships it. The editor carries the others, and what they depend on, to install with no network.
`Prowl.Runtime.nupkg` depends on those of every runtime package, even ones an app leaves out.

### Native libraries

Put them in `Plugins/runtimes/<rid>/native/`, such as `linux-x64` or `osx-arm64`, and use `[DllImport]`. A library
that does its own loading needs `NativeLibrary.Load("openxr_loader", assembly, null)` first, with the package's assembly.

### Embedded resources

Files in `Embedded/` beside an asmdef are compiled into that assembly, and aren't assets or scripts. A resource's
name is its path in that folder, with forward slashes: `Runtime/Embedded/Shaders/Foo.shader` is

```csharp
typeof(Foo).Assembly.GetManifestResourceStream("Shaders/Foo.shader")
```

### Modules

A package that needs to run with the engine names an `EngineModule` in its runtime assembly:

```csharp
[assembly: EngineModule(typeof(FooModule))]

public sealed class FooModule : EngineModule
{
    public override void Initialize() => BuiltInAssets.Register<Shader>("Shader", "Foo", typeof(FooModule).Assembly, "Foo.shader");
    public override SceneModule CreateSceneModule(Scene scene) => new FooWorld();
}
```

Editors, players and apps find it as they load the assembly. Scenes get their own `FooWorld`, from
`scene.GetModule<FooWorld>()`. A hot reload calls `Shutdown` then `Initialize`, and keeps each scene's `FooWorld`.

## Versions

A package takes the engine's version from `Directory.Build.props`; only a hotfix adds a number:

| Engine | Package | Hotfix |
|---|---|---|
| `4.1.0` | `4.1.0` | `4.1.0.1` |
| `4.1.0-preview.1` | `4.1.0-preview.1` | `4.1.0-preview.1.1` |

Released versions are final. CI fails if a package changes after its version was released, so bump the
engine version first.

A package works with the engine it shipped with and later ones of the same minor version, such as
`4.1.x`. Each editor has one engine version, so this covers editor packages too. To change that, set a range that includes the current engine:

```json
"prowl": { "kind": "runtime", "engine": ">=4.1.0 <4.2.0 !=4.1.2" }
```

Editors don't offer or install a version outside its range. One already in a project's lock still restores.

## Releasing

Push a tag. Nothing is published unless the tests pass.

| Tag | Releases |
|---|---|
| `v1.0-preview-6` | The editor, under its own version, and any unreleased packages |
| `nuget-v4.1.0` | `Prowl.Runtime` and the Anthology libraries, and any unreleased packages |
| `pkg/prowl.foo/4.1.0` | One package |

The engine version is the runtime's, `<Version>` in `Directory.Build.props`. The first editor or NuGet release
with it tags the commit `engine/4.1.0`. Later ones fail if the runtime or Anthology has changed since, or
for an editor release the editor, so bump `<Version>` first. NuGet can skip versions that only the editor
released. A change that breaks packages, in the runtime or the editor, needs a new minor version.

Package releases are listed on the `package-index` branch, which editors read. If a run fails, rerun it.

If the tagged commit's workflows differ from `main`'s, push the `engine/` tag, then the `pkg/` tags,
yourself first and wait for them to finish.

## Hotfixes

1. Branch from the engine version's tag, and change only `Packages/`:

   ```bash
   git checkout -b hotfix/prowl.foo engine/4.1.0
   ```

2. Make the fix, add `"hotfix": "4.1.0.1"` to its `package.json`, and commit.

3. Tag and push:

   ```bash
   git tag pkg/prowl.foo/4.1.0.1
   ```

   ```bash
   git push origin pkg/prowl.foo/4.1.0.1
   ```

4. Cherry-pick the fix to `main`. CI removes the `hotfix` line once the engine version moves past it.

Editors offer the hotfix as an update. NuGet apps get the fix with the next `Prowl.Runtime`.
