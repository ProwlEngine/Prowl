// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Vector;

[assembly: Prowl.Runtime.EngineModule(typeof(Prowl.Runtime.Audio.AudioModule))]

namespace Prowl.Runtime.Audio
{
    internal sealed class AudioModule : EngineModule
    {
        internal static readonly FrameStat s_stat = FrameStats.Register("Audio", Color32.FromArgb(255, 0xbd, 0xb2, 0xff));

        // Opened on another thread, as it can take a while.
        public override void Initialize()
        {
            if (Window.IsCreated) AudioContext.BeginInitialize(sampleRate: 44100, channels: 2, periodSizeInFrames: 2048);
        }

        public override void BeginFrame()
        {
            // Only in the editor, where pausing freezes everything. A shipped game that pauses itself
            // sets AudioContext.Suspended when it wants the sound to stop too.
            AudioContext.SuspendedByPause = Application.IsEditor && Application.IsPlaying && Scene.HasMain && Scene.Main.Paused;

            if (!Application.IsHeadless) AudioContext.Update();
        }

        public override void Shutdown()
        {
            if (Window.IsCreated) AudioContext.Deinitialize();
        }

        public override SceneModule CreateSceneModule(Scene scene) => new SceneAudio();

        public override string SettingsFile => PlayerSettingsFiles.Audio;

        public override void ApplySettings(EchoObject settings)
        {
            AudioContext.MasterVolume = settings.GetValue<float>("GlobalVolume", 1f);

            // Reopens the device only if the project asked for a format other than the one the game
            // loop opened it with.
            int rate = settings.GetValue<int>("SampleRate", AudioContext.SampleRate);
            int channels = settings.GetValue<int>("Channels", AudioContext.Channels);
            int buffer = settings.GetValue<int>("BufferSize", AudioContext.PeriodSizeInFrames);

            if (rate > 0 && channels > 0 && buffer > 0)
                AudioContext.Restart((uint)rate, (uint)channels, (uint)buffer);
        }
    }
}

namespace Prowl.Runtime
{
    /// <summary>The enabled audio listeners in a scene.</summary>
    public sealed class SceneAudio : SceneModule
    {
        internal readonly List<AudioListener> _listeners = [];

        public override void Dispose() => _listeners.Clear();
    }

    public static class AudioExtensions
    {
        extension(Scene scene)
        {
            /// <summary>The first enabled audio listener in this world, or null. Only Main's listeners are heard.</summary>
            public AudioListener? AudioListener
                => scene.TryGetModule(out SceneAudio? audio) && audio._listeners.Count > 0 ? audio._listeners[0] : null;
        }

        extension(FrameStats)
        {
            public static FrameStat Audio => Runtime.Audio.AudioModule.s_stat;
        }
    }
}
