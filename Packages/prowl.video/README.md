# Video

Plays WebM videos in Prowl: VP9 or VP8 pictures, with transparency if the file has it, and Opus or Vorbis sound.
All of these are free of royalties, and everything that decodes them is under a BSD license.

`Prowl.Runtime` bundles it.

**The native library is not in the repository.** Until you [build it](.build/README.md#building-one-yourself), videos do
not import or play, and `VideoTests` are skipped. Everything else works without it.

## Playing a video

Drop a `.webm` file into the project, add a **Video Player** to an object with a Mesh Renderer, and give it the clip.
**GameObject > Video > Video Player** makes one with a screen to play on.

```csharp
VideoPlayer player = screen.AddComponent<VideoPlayer>();
player.Clip = clip;             // Or player.FilePath = "Videos/intro.webm" to read it from disk as it plays.
player.Loop = true;
player.Ended += () => Debug.Log("Done");
player.Play();

player.PlaybackTime = 12.5;     // Seconds, exact to the frame.
```

- It replaces `base_color_map` on a copy of the renderer's first material. Set `TextureProperty` for another texture,
  such as `emission_color_map`, or read `Texture` to show the video somewhere else. Paper draws
  textures from their other end, so turn it over in a UI: `paper.Box("video").ScaleY(-1).Image(player.Texture)`.
- Sound plays through the `AudioSource` on the same object, for its volume, mixer group and 3D settings. One is added
  if there is none. The picture follows the sound, so they stay together.
- An imported clip is held in memory, compressed. Use `FilePath` or `new VideoClip(path)` for long videos.
- Frames are turned into colour on the GPU, as limited or full range BT.601, BT.709 or BT.2020. The file's tags say
  which, then the video itself. If neither does, it is limited, and BT.709 from 720 lines up.
- `VideoDecoder` decodes frames and sound without a player, for thumbnails and tools.

## Encoding a VP9 video

With [FFmpeg](https://ffmpeg.org), which only makes the file and isn't part of the game:

```
ffmpeg -i input.mp4 -c:v libvpx-vp9 -crf 32 -b:v 0 -pix_fmt yuv420p -g 60 -row-mt 1 -c:a libopus -b:a 128k output.webm
```

A lower `-crf` looks better and makes a larger file. `-g` is the most frames between keyframes, and a lower one makes
seeking faster. For transparency, use `-pix_fmt yuva420p` with a source that has it.

10 bit and HDR video can't be played.
