# Native prowlvideo libraries

The video package needs a library in `Plugins/runtimes/<rid>/native/`, which is not in the repository. [Build it
yourself](#building-one-yourself), or have the workflow below do it. It is made from `.native/`, a small C API over these,
whose source is unmodified:

| Library | For | License |
| --- | --- | --- |
| [libvpx](https://github.com/webmproject/libvpx) | VP8 and VP9 | BSD-3-Clause |
| [libwebm](https://github.com/webmproject/libwebm) | Reading WebM files | BSD-3-Clause |
| [Opus](https://github.com/xiph/opus) | Opus sound | BSD-3-Clause |
| [minivorbis](https://github.com/edubart/minivorbis) | Vorbis sound: libogg and libvorbis in one file | BSD-3-Clause |

The [Build prowlvideo](../../../.github/workflows/prowlvideo.yml) workflow builds them all and commits them to the
branch it ran on. The commits they come from are at the top of that file.

They are built like the [miniaudioex](../../prowl.audio/.build/README.md) ones: the C runtime linked in on Windows,
against glibc 2.17 on Linux, and for macOS 13. libvpx is built without its encoders, and without 10 bit colour, which
would slow down 8 bit video.

## Updating

1. On a branch other than `main`, change a commit in the workflow, or the code in `.native/`, and push. It runs in your
   fork if that is where you push, once GitHub Actions is enabled there.
2. When every platform has built, the workflow pushes a commit with the libraries. Pull it.
3. If a license changed, update `Plugins/runtimes/PROWL_VIDEO_LICENSES` and `THIRD-PARTY-NOTICES.md`.
4. Run the tests, then play a video in the editor. The tests never open an audio device.

   ```
   dotnet test --project Prowl.Runtime.Test/Prowl.Runtime.Test.csproj --filter-class Prowl.Runtime.Test.VideoTests
   ```

A change to `prowlvideo.h` needs a new `PV_ABI_VERSION`, and the same change in `Runtime/Video/Native/VideoNative.cs`.
A library of another version is refused with an error.

## Building one yourself

Get the four libraries, beside this repository or in a folder that the environment variable `DEPS` names. These are the
versions the workflow uses:

```
git clone https://github.com/webmproject/libvpx
git -C libvpx checkout 58d53b38c782b67b774b31a4701cfb0890aa6c40
git clone https://github.com/webmproject/libwebm
git -C libwebm checkout 3def93969e733172978969357049a56e9100667c
git clone https://github.com/xiph/opus
git -C opus checkout ddbe48383984d56acd9e1ab6a090c54ca6b735a6
git clone https://github.com/edubart/minivorbis
git -C minivorbis checkout 4e40a167726effb0ae9d3065452a9ee2bb80a84f
```

On Windows, turn off line ending conversion for them with `git clone -c core.autocrlf=false`, or libvpx's scripts do not
run. Then, with CMake 3.25 or newer:

```
cd Packages/prowl.video/.native
cmake --workflow --preset win-x64
```

The library is copied to `Plugins/runtimes/<preset>/native/`. Build Prowl again to pick it up. Delete `.native/build/` to start over, such as after
updating libvpx.

| Preset | Built on | Needs |
| --- | --- | --- |
| `win-x64`, `win-x86` | Windows | Visual Studio with C++, [MSYS2](https://www.msys2.org) with `pacman -S make diffutils`, Git or another Perl, and NASM (`winget install NASM.NASM`) |
| `linux-x64` | Linux | GCC or Clang, make, Perl, Ninja and NASM |
| `linux-arm64`, `linux-arm` | Linux | The same without NASM, and a cross compiler such as `g++-aarch64-linux-gnu` or `g++-arm-linux-gnueabihf` |
| `osx-x64`, `osx-arm64` | macOS | The Xcode command line tools, Ninja and NASM |

A Linux library built like this needs a glibc as new as the one it was built on. The workflow compiles with Zig, through
`CC`, `CXX`, `LD` and `AR`, to reach older ones.

What is particular to a platform is in its file in `.native/platforms/`. `CMakeLists.txt` builds the library and
`libvpx.cmake` runs libvpx's own build.
