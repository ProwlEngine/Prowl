![NuGet Version](https://img.shields.io/nuget/v/Prowl.Ember?style=flat-square)

# Prowl.Ember

**In-place assembly state migration for hot reload**, for .NET.

When you recompile code at runtime, the new assembly is loaded alongside the previous one. Ember walks the live object graph from watched static fields and caller supplied roots, and for every object whose type was replaced it produces a replacement, carries its state across, and repoints every reference to it - **preserving reference identity and cycles**. Both assemblies stay loaded, correctness never depends on the previous one unloading.

This idea, and some of its implementation, is based on the work by s&box engine. Parts of Ember are ported from s&box's hotload code, used under its MIT license (Copyright (c) 2025 Facepunch Studios Ltd); see THIRD-PARTY-NOTICES.md in the Prowl repository root.

## What it migrates

- **Objects and cycles** - fields carried across the swap, references repointed, identity and cycles preserved. The walk is a worklist rather than a recursion, so graph depth cannot exhaust the stack.
- **Delegates** - single and multicast, including compiler generated **lambdas, closures, local functions, and state machines**, matched across the swap by reading the replaced IL with [Mono.Cecil](https://github.com/jbevain/cecil).
- **Generic and anonymous types** - reconstructed against the current assembly; anonymous types re-matched by property name.
- **Collections** - lists, arrays (multidimensional and jagged), the dictionary and set families, concurrent and immutable containers, `ConditionalWeakTable`, `WeakReference`, and **your own subclasses of any of them**, rebuilt so comparers and hash codes stay valid and the subclass's own state survives.
- **Reflection handles** - `Assembly`, `Type`, `MemberInfo`, `ParameterInfo`.
- **New fields** - get their declared initializer value, replayed from the field initializer IL with no constructor side effects.
- **System.Text.Json** metadata caches are cleared around the reload.

## Usage

```csharp
using Prowl.Ember;

// Long lived: scope, migrators, and root providers.
var engine = ReloadEngine.Create(options =>
{
    // Ember reads the replaced IL with Cecil, so hand it the bytes each assembly was loaded from.
    options.AssemblyBytes = assembly => LoadedBytesFor(assembly);
    options.Diagnostics = new DelegateDiagnosticSink(d => Console.WriteLine($"{d.Id} {d.Message}"));

    options.Scope.Include(gameAssembly);   // walk its statics to find live instances
    options.Scope.ExcludePrefix("Silk.NET"); // never descend into native or third party internals
});

// Per reload: an immutable description of what changed and where to start.
var report = engine.Apply(ReloadRequest.Create()
    .Replace(previousAssembly, currentAssembly)
    .Roots(scene.AllComponents)
    .Build());

foreach (var diagnostic in report.Errors)
    Console.Error.WriteLine(diagnostic);

scene.Rebind(report.Replaced, report.Dropped);
```

`ReloadReport` carries every diagnostic with a stable code, the old to new map for every replaced object (not just the roots), the objects whose type was removed, and per phase counts and timings.

### Opting out and lifecycle hooks

Everything user code touches lives in `Prowl.Ember.Contracts`, which has no dependencies and is AOT safe.

- `[ReloadIgnore]` on a field, auto property, or type leaves it out of the migration. On a replacement the field gets what a freshly constructed instance would have, not null.
- `[ReloadInitializer("Method")]` on a newly added field runs the named method to initialize it, once every other field is populated.
- `IReloadAware` gives you `OnReloadDetach` on the outgoing instance and `OnReloadAttach` on the incoming one, with a typed `ReloadState` carried between them, for tearing down and re-establishing registrations, native handles, or event subscriptions.
- `IReloadObserver` gives you `OnReloadPreserved` and `OnReloadDropped`, the two outcomes that are not a replacement.
- `ReloadCache<TKey, TValue>` is a cache that empties itself across a reload, for the type keyed maps that would otherwise pin what they were derived from.

### Renames

Ember matches types, fields and methods across the swap by name, so on its own a rename looks like a removal plus an addition:

- **Fields**: a renamed field is treated as new, so it gets its declared initializer and the old value is lost. To keep the value, carry it across in `IReloadAware`'s `ReloadState`.
- **Methods**: a delegate bound to a renamed method can't be rebound, so `BrokenDelegates` decides what happens to it. By default the delegate becomes null.
- **Types**: a renamed type counts as removed, and every reference to its instances becomes null, unless `RenamedTypes` maps it. That callback receives each type whose name is gone and returns its new type from the replacement assembly, or null if the type really was removed:

```csharp
options.RenamedTypes = (previous, current) => current.GetTypes().FirstOrDefault(type =>
    type.GetCustomAttribute<FormerNameAttribute>()?.Name == previous.FullName);
```

A mapped type then carries over like any other, along with its nested types, lambdas and state machines. Each mapping is reported as `TypeRenamed`. Ember rejects an answer from outside the replacement assembly, and one the previous build already had under its own name, with `TypeSubstitutionRejected`. If the callback throws, Ember reports `RenamedTypesThrew` and treats the type as removed.

## Thread Safety

Run one reload at a time, and keep the rest of the program away from the objects being migrated while it runs.

**Safe to call concurrently**

- `ReloadCache<TKey, TValue>`: lookups, `Set` and `TryAdd` from any number of threads. When two threads miss the same key at once, the factory can run for both, and only one result is kept.

**Not safe to call concurrently**

- Two `Apply` calls on the same engine. The second throws `InvalidOperationException`.
- `Apply` or `Explain` on different engines at the same time, or `Explain` while an `Apply` is running. Engines share a cache per assembly that isn't synchronized.
- Code on other threads that reads or changes the objects being migrated (anything reachable from the roots and the watched statics) during `Apply`. Ember rewrites fields and repoints references in place, so pause those threads first.

**Your own code**

- Everything Ember calls back runs on the thread that called `Apply` or `Explain`: `AssemblyBytes`, `RenamedTypes`, the diagnostics sink, migrators, `IReloadAware` and `IReloadObserver` hooks, and `[ReloadInitializer]` methods.

## Weavers

`Prowl.Ember.Weavers` is the one seam for IL weavers: a weaver implements `IWeaver`, is marked `[Weaver]`, and gets the compiled assembly through a `WeaveContext`, as a Mono.Cecil `ModuleDefinition` in memory or as a file for tools. The host runs every weaver in `Order`, hands the assembly between the two forms, and keeps the embedded PDB.

```csharp
[Weaver]
public sealed class LogCalls : IWeaver
{
    public void Execute(WeaveContext context)
    {
        foreach (TypeDefinition type in context.Module.Types) { /* plain Cecil */ }
    }
}
```

Ship the DLL in a package's `weavers/` folder (`Weavers/` in a Prowl package), built against this package and nothing else of Prowl. The host's own copies of the contract and Mono.Cecil are always the ones used, so build against Cecil 0.11.x.

The Prowl editor adds two weavers on the same interface: one runs Fody weavers through the Fody package's own task, without MSBuild, and one runs the MSBuild targets packages ship after the compile, through the user's .NET SDK.

## License

MIT - part of the [Prowl Anthology](https://github.com/ProwlEngine/Prowl/tree/main/Anthology).
