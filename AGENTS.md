# Prowl

## Repo layout

- `Prowl.Runtime`: the engine. It works without the editor, so it must not depend on it.
- `Prowl.Editor`: the editor.
- `Anthology/`: standalone libraries, published to NuGet. They must not depend on the engine or the editor.
- `Packages/`: optional engine features, such as terrain and navigation. Each can have runtime and editor parts.
- `Players/`: the startup code for exported games, with one project per platform family.
- `Prowl.Analyzers`: Roslyn analyzers that catch common mistakes in engine and game code.

## Performance

This is a game engine, so treat reducing per-frame CPU time and memory allocations as a high priority. Maintainability
and simplicity are also valuable, so strike a balance.

## Code style

C# naming rules are enforced in the core projects (`Prowl.Runtime`, `Prowl.Editor`, the `Anthology` libraries, and
others that set `EnforceCodeStyleInBuild`). Violations are reported as `IDE1006` and fail the build. The most important
rules are:

| Symbol | Style |
| --- | --- |
| Types, namespaces, methods, local functions, events | `PascalCase` |
| Public fields and properties | `PascalCase` |
| Constants, including private and local ones | `PascalCase` |
| Private and internal instance fields | `_camelCase` |
| Private and internal static fields, including `readonly` | `s_camelCase` |

See `.editorconfig` for the full set. Note that test method names can use underscores to separate `PascalCase` parts, such
as `AddComponent_DoesNotLeakToOtherGameObjects`.

These other `.editorconfig` rules also fail the build in most of those projects:

- Pass a culture or comparison to methods such as `ToLower()`, `StartsWith()`, `Parse()` and `ToString()`, usually
  `CultureInfo.InvariantCulture` or `StringComparison.Ordinal` (`CA1304`, `CA1305`, `CA1310`, `CA1311`).
- Use file-scoped namespaces, with `using` directives outside them (`IDE0161`, `IDE0065`).

## Null checks on engine objects

Don't use `== null`, `!= null`, `is null`, `is not null`, `?.`, `??` or `??=` on anything derived from `EngineObject`,
such as game objects, components and assets. They only test the reference, so a destroyed object still counts as not
null. Use `IsValid()` or `IsNotValid()` instead, or `object.ReferenceEquals` if you really do mean the reference.

## Unit tests

Keep unit tests focused and fast. Don't try to exhaustively check a vast range of inputs.

The tests use xUnit v3 on Microsoft.Testing.Platform, so pass the project with `--project`, and filter with options such
as `--filter-class` and `--filter-method` rather than `--filter`:

```
dotnet test --project Prowl.Runtime.Test/Prowl.Runtime.Test.csproj
dotnet test --project Prowl.Editor.Test/Prowl.Editor.Test.csproj --filter-not-trait "Category=Build"
dotnet test --project Anthology/Vector/Tests/Vector.Tests/Vector.Tests.csproj --filter-class "*.AABBTests"
```

CI skips the editor's `Category=Build` tests and the Graphite, Clay and Slang tests, as they need tools, hardware or files
that it doesn't have.

## Doc comments

Doc comments should document what a method does, not how it does it. If the implementation could change without breaking
anything, yet the doc comment would need to change too, then the comment is leaking implementation details.

## Building

In the Debug configuration, multi-targeted projects are only built for .NET 11, to speed up compilation. When a change to
an `Anthology` library might not compile on the older frameworks, such as when using a newer .NET API, build that library
for all of them by setting `ProwlAllTargetFrameworks`:

```
dotnet build Anthology/Vector/Vector/Vector.csproj -p:ProwlAllTargetFrameworks=true
```

Pass the library's project, because building from the repo root uses `Prowl.slnx`, which leaves out some libraries and
the `Anthology` tests. Release builds always include every framework. Add `-p:PackOnBuild=false` to a local Release build
to skip creating NuGet packages.

After changing anything in `Packages/`, build `Prowl.slnx` and then run the same check as CI:

```
dotnet Build/PackageTool/prowl-pkg.dll verify --strict
```

Never build with `-t:Compile`. It leaves embedded resources, such as fonts and default assets, out of the DLL, and later
builds don't notice. To repair it, delete the project's DLL from its `obj` folder and build normally.

## Trying changes in the editor

Use the `Prowl.Cli` command line tool to drive the editor, for example to run C# code, enter play mode, simulate input or
take a screenshot. Building `Prowl.Editor` puts it beside the editor, and it starts the editor if needed:

```
Build/Editor/Debug/net11.0/Prowl.Cli --project <path> command
Build/Editor/Debug/net11.0/Prowl.Cli --project <path> quit
```

- `<path>` is a Prowl project. For a throwaway one, create a folder outside the repo with an empty `Assets` folder in it.
- `command` on its own lists every command. `Prowl.Editor/Resources/Agent/Skills/prowl-cli/SKILL.md` is the full guide.
  It's written for game projects, so replace `Library/prowl` with the path above.
- A running editor doesn't pick up engine changes, and locks its files on Windows. Quit it before rebuilding, but only if
  you started it (`status` shows `startedFromCli`).

## Third-party code

Code ported or copied from another project keeps its upstream license header. List the project in
`THIRD-PARTY-NOTICES.md`, and add the files to the `file_header_template = unset` sections of `.editorconfig` so that the
Prowl header doesn't replace theirs.
