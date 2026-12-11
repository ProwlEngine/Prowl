# Default packages

A default package is an engine feature that lives in its own package. All of them ship inside the
editor, and the runtime ones inside `Prowl.Runtime.nupkg` too. `prowl.ocean` (runtime) and
`prowl.input-editor` (editor only) are working examples.

- [Where packages come from](#where-packages-come-from): released editor, source editor, NuGet, source runtime
- [Authoring a package](#authoring-a-package)
- [Versions](#versions)
- [Engine compatibility](#engine-compatibility)
- [Releasing](#releasing)
- [Hotfixes](#hotfixes)

## Where packages come from

| You use | Packages come from | Updates |
|---|---|---|
| A released editor | Zips beside the editor, in `Packages/` | Offered from the package index |
| An editor built from source | This folder | Newer releases are still offered |
| `Prowl.Runtime` from NuGet | DLLs inside `Prowl.Runtime.nupkg` | A newer `Prowl.Runtime`, or the package's own NuGet id |
| `Prowl.Runtime` from source | This folder, as project references | Pull the repository |

### Released editor

A new project lists the default packages in `Packages/manifest.json` with a range such as `^4.1.0`,
and restores them without a network. `packages-lock.json` records the exact versions, so commit
both. An older project is given any default it has not been offered before. A removed one stays
removed until **Restore Default Packages** in the Package Manager.

The editor looks for updates once when a project opens, and while the Package Manager is open. It
offers `core` updates in a dialog, and the rest in the Package Manager. Older versions can still be
installed, and are marked deprecated. Command line builds never look.

### Editor built from source

`dotnet build Prowl.Editor` bundles this folder into `Build/Editor/<Config>/net11.0/Packages/`.

- The repository's packages are used over the version a project is locked to. The project's
  manifest and lock keep what they had.
- A project keeps a package it pinned to a version, or updated past the repository's.
- A package that differs from its release tag is versioned `4.1.0+dev.<hash>`, so an edit reaches
  projects after the next build and open. A project created this way locks that version, and a
  released editor replaces it with its own.

### Runtime from NuGet

Referencing `Prowl.Runtime` references every runtime default and loads it at startup.

```xml
<!-- Leave one out. -->
<ItemGroup>
  <ProwlPackage Remove="prowl.ocean" />
</ItemGroup>
```

```xml
<!-- Leave all out, then name the ones to keep. -->
<PropertyGroup>
  <ProwlDefaultPackages>false</ProwlDefaultPackages>
</PropertyGroup>
<ItemGroup>
  <ProwlPackage Include="prowl.ocean" />
</ItemGroup>
```

```xml
<!-- Take a hotfix. This replaces the bundled copy. -->
<ItemGroup>
  <PackageReference Include="Prowl.Ocean" Version="4.1.0.1" />
</ItemGroup>
```

A library that references a package's NuGet id replaces the bundled copy for the apps using it too.
Only C# apps load packages at startup. In F# or VB, load the assembly yourself.

### Runtime from source

Referencing `Prowl.Runtime.csproj` alone gives no packages. Import both files, as
`Samples/Runtime` does:

```xml
<Import Project="path/to/Prowl/Packages/Prowl.Packages.props" />
<!-- The rest of the project, with any ProwlPackage items. -->
<Import Project="path/to/Prowl/Packages/Prowl.Packages.targets" />
```

`ProwlPackage` and `ProwlDefaultPackages` work as above.

## Authoring a package

### Layout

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

- Leave out `version`; see [Versions](#versions). `prowl.engine` is optional; see [Engine compatibility](#engine-compatibility).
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

### Register it

1. `Packages/defaults.json`: add it. `core` offers updates when a project opens, and
   `"newProjects": false` leaves it out of new projects. This is what puts it in the editor.
2. `Packages/Prowl.Packages.props`, runtime only: add a `_ProwlSource` item. This is what puts it
   in `Prowl.Runtime.nupkg` and in source builds.
3. `Prowl.slnx`: add the shims under `/Packages/`.

To depend on another package, add `"prowl.bar": { "source": "prowl:" }` to
`dependencies`, then reference its asmdef. It must be in `defaults.json` too.

### Moving a feature out of the engine

- Move its editor code in the same change. `Prowl.Editor` cannot reference a package.
- Keep namespaces, and mark each moved type `[MovedFrom("Prowl.Runtime")]` (or `"Prowl.Editor"`)
  so saved data still resolves.
- Packages only see public engine API.

Not supported yet: native libraries, third-party NuGet dependencies and embedded resources.

### Check it

Building `Prowl.Runtime` verifies every package and compiles the runtime code, and building
`Prowl.Editor` compiles the editor code too. Either fails if a package does.

```bash
dotnet build Prowl.Editor
```

Building `Prowl.slnx` also runs the analyzers, with warnings as errors. Pull requests run this,
which fails if a package changed since its version was released:

```bash
dotnet Build/PackageTool/prowl-pkg.dll verify --strict
```

To try the NuGet package:

```bash
dotnet pack Prowl.Runtime/Prowl.Runtime.csproj -c Release -o artifacts
```

## Versions

A package has no version of its own. It takes the engine's, the `<Version>` in the root
`Directory.Build.props`, so bumping the engine bumps every package and needs no edits here. Only a
[hotfix](#hotfixes) differs, by one more number:

| Engine | Package | Hotfixes |
|---|---|---|
| `4.1.0` | `4.1.0` | `4.1.0.1`, `4.1.0.2` |
| `4.1.0-preview.1` | `4.1.0-preview.1` | `4.1.0-preview.1.1` |

Once a version is released its packages are final. To change one on `main`, bump the engine version.

## Engine compatibility

By default a package works with its engine's minor version, from the version it was released with:
`4.1.0` works with every `4.1.x`. When that is wrong, say so with `prowl.engine`:

```json
"prowl": { "kind": "runtime", "nuget": "Prowl.Foo", "engine": ">=4.1.0 <4.2.0 !=4.1.2" }
```

- Parts are separated by spaces and must all hold. `>=`, `>`, `<=`, `<`, `!=`, `^` and exact versions work.
- It must include the engine it is released with, or the build fails.
- The editor doesn't list, offer or install a version outside it. One already in a project's lock still restores.
- NuGet does not check it.

## Releasing

Tag a commit. The tag must match `<Version>`, and nothing is published unless the tests pass.

| Tag | Releases |
|---|---|
| `v4.1.0` | The editor on GitHub, with all packages bundled |
| `nuget-v4.1.0` | Every library, `Prowl.Runtime` with its packages bundled, and each runtime package under its own id |
| `pkg/prowl.foo/4.1.0.1` | One package |

The first two also release every package not yet released at that version. Each package release is a
`pkg/<name>/<version>` tag with its zip, and is listed on the `package-index` branch, which editors
read. If a run fails partway, run it again.

An engine released from a branch whose workflows differ from `main`'s can't create package tags.
Push each `pkg/<name>/<version>` tag yourself first, let those runs finish, then push the engine tag.

NuGet never replaces a version, so a change to `Prowl.Runtime` or a package needs a new one.

## Hotfixes

A hotfix updates one package for an engine that is already out.

1. Branch from the engine's release tag, and change only `Packages/`. Its release fails otherwise.

   ```bash
   git checkout -b hotfix/prowl.foo v4.1.0
   ```

2. Make the fix, and add the next hotfix version to the package's `package.json`:

   ```json
   "hotfix": "4.1.0.1"
   ```

3. Commit, then tag and push:

   ```bash
   git tag pkg/prowl.foo/4.1.0.1
   ```

   ```bash
   git push origin pkg/prowl.foo/4.1.0.1
   ```

4. For a runtime package, push the branch and run the `Publish` workflow on it by hand to put the
   hotfix on NuGet. The bundled copy in `Prowl.Runtime` stays as it was until the next engine release.

5. Cherry-pick the fix to `main`. Leave out the `hotfix` line if `main` has a newer version. CI
   removes a stale one.

Editors the hotfix works with offer it as an update. Nobody is moved to it on their own.
