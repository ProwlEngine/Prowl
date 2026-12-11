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

        private readonly AudioRuntimeImporter _importer = new();

        // Opened on another thread, as it can take a while, in the format the project asks for.
        public override void Initialize()
        {
            RuntimeImporters.Register(_importer);
            EchoObject? settings = PlayerSettingsLoader.Read("AudioSettings");
            if (settings != null) AudioContext.MasterVolume = settings.GetValue<float>("GlobalVolume", 1f);
            if (!Window.IsCreated) return;

            int rate = settings?.GetValue<int>("SampleRate", 44100) ?? 44100;
            int channels = settings?.GetValue<int>("Channels", 2) ?? 2;
            int buffer = settings?.GetValue<int>("BufferSize", 2048) ?? 2048;
            if (rate <= 0 || channels <= 0 || buffer <= 0) (rate, channels, buffer) = (44100, 2, 2048);
            AudioContext.BeginInitialize((uint)rate, (uint)channels, (uint)buffer);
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
            RuntimeImporters.Unregister(_importer);
            if (Window.IsCreated) AudioContext.Deinitialize();
        }

        public override SceneModule CreateSceneModule(Scene scene) => new SceneAudio();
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
