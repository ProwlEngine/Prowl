# Networking

Multiplayer networking ported from [PurrNet](https://github.com/PurrNet/PurrNet) (MIT, see `LICENSE.PurrNet`).
The code keeps PurrNet's structure under the `Prowl.Networking` namespaces.

## Layout

```
Runtime/    network manager, transports (UDP, Local, Composite), BitPacker, RPCs, sync types,
            identities, ownership, scenes, spawning, ticks, components (transform, rigidbody,
            animator, audio, state machine, collider rollback, LOD, visibility)
Editor/     inspectors, the Network Manager create menu, the prefab list generator and the
            Networking project settings page
.weaver/    the IL weaver that generates RPC senders and receivers, synced module setup and serializers
Weavers/    the built weaver, from .weaver/ (build output)
```

## Weaving

RPCs, sync vars and serializers are generated after compiling. The weaver in `Weavers/` runs on every
assembly compiled against `Prowl.Networking`, the package's own included. The package build weaves its
assembly itself, and prowl-pkg weaves it in the bundle the same way.

## Differences from PurrNet

- Scenes are `SceneSection`s loaded from `SceneAsset`s. Loads name the asset, not a build index.
- Network prefabs are `PrefabAsset`s. `GameObject.Instantiate` of one in game code goes through `SpawnProxy`.
- `NetworkAnimator` syncs Prowl's `Animator`: graph parameters, the playing clip, speed and root motion.
- Collider rollback queries take lists and a `LayerMask`.
- RPCs return `void`, `Task` or `Task<T>`. Coroutine and UniTask RPCs are gone.
- Namespaces and `Purr` prefixed types are renamed: `PurrNet` is `Prowl.Networking`, `PurrEquality` is
  `NetworkEquality`, `PurrCompilerFlags` is `LocalExecution` and so on.
