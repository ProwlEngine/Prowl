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

- Leave out `version` and `engine`. Both follow `<Version>` in the root `Directory.Build.props`.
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

A package's version is the engine's, such as `4.0.0`. An engine (`v*`) or NuGet (`nuget-v*`) release
publishes every package that has no `pkg/<name>/<version>` tag yet, so a version bump needs no edits.

To hotfix one package, add the full version to its `package.json`, commit, and push the matching tag:

```json
"hotfix": "4.0.0.1"
```

```bash
git tag pkg/prowl.foo/4.0.0.1
```

```bash
git push origin pkg/prowl.foo/4.0.0.1
```

- A change to a released package needs a new hotfix, or the next engine or NuGet release fails.
- A hotfix only counts while the engine is at its version. CI removes it from `main` after a bump.
- For an older engine, branch from its release and tag from that branch.
- NuGet gets a hotfix on the next `Publish` run (a `nuget-v*` tag, or started by hand).
