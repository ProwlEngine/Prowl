# Prowl.NamingFixer

Renames C# symbols so they follow the naming rules in `.editorconfig` (the rules behind IDE1006), across a whole solution, without breaking Echo saved data.

`dotnet format` can report naming violations but can't fix them, because each fix is a rename of every reference. This tool does those renames with Roslyn's rename engine.

## Usage

```
dotnet run --project Tools/Prowl.NamingFixer -- --solution Prowl.All.slnx --project Prowl.Runtime
```

Without `--apply` it is a dry run: it does every rename in memory, compiles the result and prints what it would change, but writes nothing.

| Option | Meaning |
| --- | --- |
| `-s`, `--solution` | The `.sln` or `.slnx` to load. Required. Renames reach every project in it, so load a solution that contains every project that uses the code you are renaming (such as `Prowl.All.slnx`). |
| `-p`, `--project` | Only fix declarations in this project, by name, file name or path. Repeat for more. Default: every project. References in other projects are still updated. |
| `-v`, `--visibility` | `NonPublic` (default): private, internal and protected symbols that code outside the assembly can't see, plus locals and parameters of such members. `Public`: symbols visible outside the assembly (public members of public types, and protected members of public types that can be inherited), with their parameters and type parameters. `All`: both. |
| `-k`, `--kinds` | Comma separated kinds, as named in `.editorconfig`: `class, struct, interface, enum, delegate, property, method, field, event, parameter, type_parameter, local, local_function`. Default: all of them. Namespaces are never renamed. |
| `--apply` | Write the changes. |
| `-n`, `--limit` | Rename at most this many symbols. Useful for reviewing changes in small batches. |
| `-f`, `--framework` | Load multi-targeted projects for one target framework only, such as `net11.0`. Faster, but code under `#if` for other frameworks won't be renamed. |
| `--no-verify` | Don't compile the changed projects (and the projects that depend on them) to check for new errors. |
| `--allow-errors` | Write the changes even if verification finds new compile errors. |
| `--ignore-string-matches` | Rename members and types even when their name appears in a string literal (see below). |

Exit codes: 0 success, 1 the renames introduce compile errors (nothing written) or writing failed, 2 bad arguments.

## Which rules it applies

It reads the `.editorconfig` files that apply to each source file, so files under `Anthology/` follow `Anthology/.editorconfig` and everything else follows the root one. It follows the IDE's rules for which naming rule wins: rules with more required modifiers first, then those with fewer accessibilities, then fewer symbol kinds.

It skips the same symbols the IDE does: overrides, interface implementations and their parameters, positional record parameters, enum members and generated code. Files where `dotnet_diagnostic.IDE1006.severity = none`, and symbols under `#pragma warning disable IDE1006` or `[SuppressMessage("...", "IDE1006...")]`, are left alone. Renaming an interface member or a virtual member also renames its implementations and overrides.

One difference from the IDE: a leading underscore never counts as part of a PascalCase or camelCase name, so a public field `_speed` becomes `Speed`.

When it fixes a name it removes a wrong prefix (`_`, `m_`, `s_`, `g_`, `t_`), adds the required one, and corrects the case of the first letter. Underscores and capitals inside the name are left alone, apart from a leading acronym in camelCase (`ID` becomes `id`, `HTTPRequest` becomes `httpRequest`).

## What it won't rename, and why

Each skipped name is printed with its reason, and the summary counts them by reason.

- **Echo saved fields** (public instance fields, `[SerializeField]` and `[DataMember]` fields, not `[SerializeIgnore]` or `[NonSerialized]`). Echo matches field names ignoring case, so a case-only change is safe. Any other change gets `[FormerlySerializedAs("oldName")]`, plus `using Prowl.Echo;` if the file needs it. The tool skips the field instead when:
  - it shares a declaration with other fields (`int a, b;`), because the attribute would apply to all of them;
  - its project doesn't reference Prowl.Echo.
- **Echo saved `[DataMember]` properties**, unless only the case changes. `[FormerlySerializedAs]` can't be put on properties.
- **Fields and properties named with `nameof()` inside an Echo `ISerializable` type**, where the name is probably a key in saved data.
- **Types Echo might save** (non-abstract classes and structs). Echo writes type names into saved data and mostly matches them case-sensitively, so every rename gets `[FormerlySerializedAs]` with the old short name (and `Outer+Inner` for nested types). Generic types, enums and partial types are skipped, as is any such type in a project that doesn't reference Prowl.Echo.
- **Members of types System.Text.Json serializes**: types passed to `JsonSerializer` or listed in `[JsonSerializable]`, and the types of their public members. System.Text.Json matches property names case-sensitively by default. Add `[JsonPropertyName("oldName")]` to keep the old key, then run again.
- **Members and types whose name is passed as a string** somewhere in the solution, where the string is likely a name lookup:
  - an argument to a `System.Reflection` or `System.Type` method (`GetField("speed")`);
  - an argument to a method outside the `System` namespaces whose name mentions a field, property, member, method, event or type;
  - an attribute argument whose parameter name mentions a member, field, property, method, event, callback, handler or condition (`[SerializeIf("IsActive")]`).

  Strings passed to other `System` APIs, such as `JsonElement.GetProperty("buffer")`, don't count. Check the location it prints, then use `--ignore-string-matches` if it is a coincidence.
- **P/Invoke declarations** (`extern`, `[DllImport]`, `[LibraryImport]`), which keep the native function's name.
- **Clashes**: the new name is already used in the same scope, the same type, a base type or a derived type.

Code that should keep names from elsewhere, such as native interop bindings that mirror C names, is best excluded in `.editorconfig`, which turns off the IDE warnings too:

```ini
[Prowl.Runtime/Audio/Native/*.cs]
dotnet_diagnostic.IDE1006.severity = none
```

## Working through a large codebase

1. Start with `--visibility NonPublic` on one project. Those renames can't affect code outside the solution.
2. Read the dry run, then run again with `--apply`, build, and commit.
3. Do `--visibility Public` last. Public renames change the engine's API, so game projects outside the solution that use those names will need updating too.
4. Running again is safe: it only finds names that still break a rule.

The tool keeps the file's line endings. After a big batch, `dotnet format whitespace` will tidy anything the rename engine reformatted.
