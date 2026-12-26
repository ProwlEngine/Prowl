# Native miniaudioex libraries

The libraries in `Plugins/runtimes/<rid>/native/` are built from [miniaudioex](https://github.com/japajoe/miniaudioex),
a fork of [miniaudio](https://github.com/mackron/miniaudio) that adds ogg support, effect nodes and an audio source API.
The source is unmodified.

The [Build miniaudioex](../../../.github/workflows/miniaudioex.yml) workflow builds them all and commits them to the
branch it ran on. `MINIAUDIOEX_COMMIT` in that file is the commit they come from.

We build our own rather than copy the ones in [MiniAudioExNET](https://github.com/japajoe/MiniAudioExNET) because of
these settings:

| Platform | Setting | Why |
| --- | --- | --- |
| Windows | C runtime linked statically (`/MT`) | The default needs `VCRUNTIME140.dll`, so audio fails to load on a PC without the Visual C++ redistributable |
| Linux | Built with Zig against glibc 2.17 | Building against the runner's own glibc would drop older distributions |
| macOS | Deployment target 13.0 | The default is the runner's macOS version |
| Android | API level 21, 16 KB pages | Newer devices need 16 KB pages |

## Updating

1. On a branch other than `main`, set `MINIAUDIOEX_COMMIT` to the full hash of the new commit, and update the miniaudio
   version in the comment beside it.
2. Push the branch, then run the workflow on it: on the Actions tab, choose Build miniaudioex, Run workflow, and pick
   the branch. If you pushed to your fork, do this there. GitHub Actions has to be enabled in it.
3. When every platform has built, the workflow pushes a `Build miniaudioex <commit>` commit. Pull it. If any platform
   fails, nothing is committed.
4. Update the bindings, as below.
5. Copy `LICENSE` from miniaudioex over `Plugins/runtimes/MINI_AUDIO_LICENSE` if it changed.
6. Run the audio tests, then play a sound in the editor. The tests never open an audio device.

   ```
   dotnet test --project Prowl.Runtime.Test/Prowl.Runtime.Test.csproj --filter-class Prowl.Runtime.Test.AudioTests
   ```

Libraries and bindings have to change together, for every platform. A mismatch corrupts memory rather than giving a
clear error.

### Updating the bindings

`Runtime/Audio/Native/MiniAudioNative.cs` and `MiniAudioExNative.cs` are written by hand and copy struct layouts and enum
values from the C headers. To see what changed, run this in a clone of miniaudioex:

```
git diff -w <old commit> <new commit> -- include/miniaudioex/miniaudio.h include/miniaudioex/miniaudioex.h
```

Look for:

- **Struct fields** added, removed, reordered or given a new type. Structs contain each other, so a change to one can
  move the fields of another. `ma_sound_group_config` is the same C type as `ma_sound_config`, but is a separate struct
  in C#.
- **`ma_allocation_type`**, which is kept in alphabetical order, so new values shift the ones after them. Copy the whole
  list.
- **Functions** whose parameters changed, or that were removed.

`AudioTests.NativeStructs_MatchTheLibrary` compares struct sizes with the library. It can't see fields that swapped
places, and it skips most config structs and the few structs that are only partly declared, so check those by hand.
