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
  "version": "1.0.0",
  "description": "...",
  "license": "MIT",
  "dependencies": {},
  "prowl": { "kind": "runtime", "engine": ">=4.0.0 <4.1.0", "nuget": "Prowl.Foo" }
}
```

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

To depend on another package, add `"prowl.bar": { "source": "prowl:", "range": "^1.0.0" }` to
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

To release, bump `version` for any content change and push the tag `pkg/prowl.foo/<version>`.
Do this before an engine (`v*`) or NuGet (`nuget-v*`) release, which refuse untagged packages.
