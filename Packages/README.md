# Authoring a default package

A default package ships inside the editor, and a runtime one inside `Prowl.Runtime.nupkg` too.
`prowl.ocean` (runtime) and `prowl.input-editor` (editor only) are working examples.

## Layout

```
Packages/prowl.foo/
  package.json
  README.md                 required for runtime packages, NuGet packs it
  Runtime/                  sources and Prowl.Foo.asmdef
  Editor/                   sources and Prowl.Foo.Editor.asmdef (includePlatforms: Editor)
  .build/Prowl.Foo.csproj   one shim project per asmdef
```

`package.json`:

```json
{
  "name": "prowl.foo",
  "displayName": "Foo",
  "description": "...",
  "license": "MIT",
  "dependencies": {},
  "prowl": { "kind": "runtime", "nuget": "Prowl.Foo" }
}
```

- Leave out `version`, which follows `<Version>` in the root `Directory.Build.props`.
- The folder name matches `name`.
- The runtime asmdef and its shim are named exactly like `nuget`.
- An editor-only package has `"kind": "editor"`, no `nuget`, and only `Editor/`.

A shim only names its folder:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <ProwlAssemblyFolder>Runtime</ProwlAssemblyFolder>
  </PropertyGroup>
  <Import Project="../../Prowl.Package.targets" />
</Project>
```

For editor code use `Editor` and add `<ProwlEditorOnly>true</ProwlEditorOnly>`. Shims do not read
asmdefs, so repeat every asmdef reference as a `ProjectReference`.

## Register it

1. `Packages/defaults.json`: add it. `core` offers updates when a project opens, and
   `"newProjects": false` leaves it out of new projects. This is what puts it in the editor.
2. `Packages/Prowl.Packages.props`, runtime only: add a `_ProwlSource` item. This is what puts it
   in `Prowl.Runtime.nupkg` and in source builds.
3. `Prowl.slnx`: add the shims under `/Packages/`.

To depend on another package, add `"prowl.bar": { "source": "prowl:" }` to
`dependencies`, then reference its asmdef. It must be in `defaults.json` too.

## Moving a feature out of the engine

- Move its editor code in the same change. `Prowl.Editor` cannot reference a package.
- Keep namespaces, and mark each moved type `[MovedFrom("Prowl.Runtime")]` (or `"Prowl.Editor"`)
  so saved data still resolves.
- Packages only see public engine API.

Not supported yet: native libraries, third-party NuGet dependencies and embedded resources.

## Check and release

```bash
dotnet build Prowl.Editor
```

```bash
dotnet Build/PackageTool/prowl-pkg.dll verify --strict
```

```bash
dotnet pack Prowl.Runtime/Prowl.Runtime.csproj -c Release -o artifacts
```

The editor build bundles into `Build/Editor/Debug/net11.0/Packages/`, and the runtime package holds
`prowl/prowl.foo/`.

## Versions and releases

A package's version is the engine's, such as `4.1.0`. An engine (`v*`) or NuGet (`nuget-v*`) release
publishes every package not yet released at that version, so a version bump needs no edits. The tag
must match `<Version>`.

A package works with its own engine's minor version, 4.1.x here, from the version it was released
with. To narrow or widen that, set `prowl.engine`. The editor never installs or offers a version
outside it:

```json
"prowl": { "kind": "runtime", "nuget": "Prowl.Foo", "engine": ">=4.1.0 <4.2.0 !=4.1.2" }
```

To hotfix one package, branch from the engine's release tag and change only `Packages/`:

```bash
git checkout -b hotfix/prowl.foo v4.1.0
```

Add the engine's version with one more number to its `package.json` and commit:

```json
"hotfix": "4.1.0.1"
```

```bash
git tag pkg/prowl.foo/4.1.0.1
```

```bash
git push origin pkg/prowl.foo/4.1.0.1
```

- Hotfixes of a preview look like `4.1.0-preview.1.1`.
- Cherry-pick the fix to `main`, without the `hotfix` line once `main` has a newer version. CI removes a stale one.
- Once a version is released, changing a package on `main` needs the engine's version bumped.
- NuGet gets a hotfix when `Publish` is run by hand on the hotfix branch.
