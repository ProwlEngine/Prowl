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

## Naming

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
| Parameters and locals | `camelCase` |
| Interfaces | `IPascalCase` |
| Type parameters | `TPascalCase` |

See `.editorconfig` for the full set. Follow the same rules in projects that don't enforce them.

## Null checks on engine objects

Don't use `== null`, `!= null`, `is null`, `is not null`, `?.`, `??` or `??=` on anything derived from `EngineObject`,
such as game objects, components and assets. They only test the reference, so a destroyed object still counts as not
null. Use `IsValid()` or `IsNotValid()` instead, or `object.ReferenceEquals` if you really do mean the reference. An
analyzer reports violations as errors (`PROWLEO001` to `PROWLEO003`).

## Unit tests

Keep unit tests focused and fast. Don't try to exhaustively check a vast range of inputs.

The tests use xUnit v3 on Microsoft.Testing.Platform, so pass the project with `--project`, and filter with options such
as `--filter-class` and `--filter-method` rather than `--filter`:

```
dotnet test --project Prowl.Runtime.Test/Prowl.Runtime.Test.csproj
dotnet test --project Prowl.Editor.Test/Prowl.Editor.Test.csproj --filter-not-trait "Category=Build"
dotnet test --project Anthology/Vector/Tests/Vector.Tests/Vector.Tests.csproj --filter-class "*.AABBTests"
```

- CI skips the editor's `Category=Build` tests, which target Windows by default. Some also need C++ build tools.
- CI also skips some library tests: Graphite needs a GPU, Clay needs model files that aren't in the repo, and Slang needs
  native binaries that are fetched separately.

## Doc comments

Doc comments should document what a method does, not how it does it. If the implementation could change without breaking
anything, yet the doc comment would need to change too, then the comment is leaking implementation details.

## Building

In the Debug configuration, multi-targeted projects are only built for .NET 11, to speed up compilation. To build every
target framework in Debug, set `ProwlAllTargetFrameworks`:

```
dotnet build -p:ProwlAllTargetFrameworks=true
```

Do this when a change might not compile on the older frameworks, such as when using a newer .NET API in an `Anthology`
library. Release builds always include every framework.

Never build with `-t:Compile`. In projects with embedded resources, such as `Prowl.Editor`, `Prowl.Runtime` and
`Origami`, it leaves behind a DLL without them, which the next normal build treats as up to date. The result is missing
fonts, icons or default assets at run time; the editor, for example, opens to a black screen. To repair it, delete the
project's DLL from its `obj` folder and build normally.

## Third-party code

Code ported or copied from another project keeps its upstream license header. List the project in
`THIRD-PARTY-NOTICES.md`, and add the files to the `file_header_template = unset` sections of `.editorconfig` so that the
Prowl header doesn't replace theirs.
