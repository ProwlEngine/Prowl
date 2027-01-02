using System;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
using Prowl.Runtime.Resources;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Network Audio Source")]
    public sealed class NetworkAudioSource : NetworkIdentity, ITick
    {
        [Tooltip("The audio source to sync")]
        [SerializeField] private AudioSource _audioSource;

        [Tooltip(
            "If true the owner has authority over this audio source, if no owner is set it is controlled by the server")]
        [SerializeField]
        private bool _ownerAuth = true;

        /// <summary>
        /// If true the owner has authority over this audio source, if no owner is set it is controlled by the server
        /// </summary>
        public bool ownerAuth => _ownerAuth;

        /// <summary>
        /// The audio source being synced
        /// </summary>
        public AudioSource audioSource => _audioSource;

        AudioDirtyFlags _dirtyFlags;

        internal uint playbackCommandsSent { get; private set; }
        internal uint playbackCommandsApplied { get; private set; }

        private void Reset()
        {
            _audioSource = GetComponent<AudioSource>();
        }

        float GetPlaybackTime()
        {
            return _audioSource.IsValid() && _audioSource.Clip.IsValid() ? _audioSource.PlaybackTime : 0f;
        }

        void SetPlaybackTime(float value)
        {
            if (_audioSource.IsValid() && _audioSource.Clip.IsValid())
                _audioSource.PlaybackTime = value;
        }

        AudioSourceState CaptureState()
        {
            return new AudioSourceState
            {
                clip = _audioSource.Clip,
                volume = _audioSource.Volume,
                pitch = _audioSource.Pitch,
                loop = _audioSource.Loop,
                spatial = _audioSource.Spatial,
                minDistance = _audioSource.MinDistance,
                maxDistance = _audioSource.MaxDistance,
                playState = GetPlayState(),
                time = GetPlaybackTime()
            };
        }

        AudioPlayState GetPlayState()
        {
            if (_audioSource.IsPlaying)
                return AudioPlayState.Playing;

            if (GetPlaybackTime() > 0f && !_audioSource.IsPlaying)
                return AudioPlayState.Paused;

            return AudioPlayState.Stopped;
        }

        void ApplyDelta(AudioSourceDelta delta)
        {
            if (_audioSource.IsNotValid()) return;

            var flags = delta.flags;

            if ((flags & AudioDirtyFlags.Clip) != 0)
                _audioSource.Clip = delta.state.clip;
            if ((flags & AudioDirtyFlags.Volume) != 0)
                _audioSource.Volume = delta.state.volume;
            if ((flags & AudioDirtyFlags.Pitch) != 0)
                _audioSource.Pitch = delta.state.pitch;
            if ((flags & AudioDirtyFlags.Loop) != 0)
                _audioSource.Loop = delta.state.loop;
            if ((flags & AudioDirtyFlags.Spatial) != 0)
                _audioSource.Spatial = delta.state.spatial;
            if ((flags & AudioDirtyFlags.MinDistance) != 0)
                _audioSource.MinDistance = delta.state.minDistance;
            if ((flags & AudioDirtyFlags.MaxDistance) != 0)
                _audioSource.MaxDistance = delta.state.maxDistance;

            if ((flags & AudioDirtyFlags.PlayState) != 0)
            {
                switch (delta.state.playState)
                {
                    case AudioPlayState.Playing:
                        if ((flags & AudioDirtyFlags.Time) != 0)
                            SetPlaybackTime(delta.state.time);
                        _audioSource.Play();
                        break;
                    case AudioPlayState.Paused:
                        _audioSource.Pause();
                        break;
                    case AudioPlayState.Stopped:
                        _audioSource.Stop();
                        break;
                }
            }
            else if ((flags & AudioDirtyFlags.Time) != 0 && _audioSource.IsPlaying)
            {
                float drift = Maths.Abs(GetPlaybackTime() - delta.state.time);
                if (drift > 0.1f)
                    SetPlaybackTime(delta.state.time);
            }

        }

        void ApplyFullState(AudioSourceState state)
        {
            if (_audioSource.IsNotValid()) return;

            _audioSource.Clip = state.clip;
            _audioSource.Volume = state.volume;
            _audioSource.Pitch = state.pitch;
            _audioSource.Loop = state.loop;
            _audioSource.Spatial = state.spatial;
            _audioSource.MinDistance = state.minDistance;
            _audioSource.MaxDistance = state.maxDistance;

            switch (state.playState)
            {
                case AudioPlayState.Playing:
                    SetPlaybackTime(state.time);
                    _audioSource.Play();
                    break;
                case AudioPlayState.Paused:
                    SetPlaybackTime(state.time);
                    _audioSource.Play();
                    _audioSource.Pause();
                    break;
                case AudioPlayState.Stopped:
                    _audioSource.Stop();
                    break;
            }

        }

        protected override void OnObserverAdded(PlayerID player, bool isSpawner)
        {
            if (_audioSource.IsNotValid() || (isServer ? player == localPlayer : !IsController(_ownerAuth)))
                return;

            if (isSpawner && _ownerAuth && owner == player)
                return;

            var state = CaptureState();

            if (isServer)
            {
                ReconcileState(player, state);
            }
            else
            {
                ForwardReconcileToServer(player, state);
            }
        }

        public void OnTick(float delta)
        {
            FlushDirtyState(false);
        }

        void FlushDirtyState(bool forceReliable)
        {
            if (_dirtyFlags == AudioDirtyFlags.None) return;

            if (!IsController(_ownerAuth))
            {
                _dirtyFlags = AudioDirtyFlags.None;
                return;
            }

            var state = CaptureState();
            var packet = new AudioSourceDelta { flags = _dirtyFlags, state = state };
            bool needsReliable = forceReliable || (_dirtyFlags & AudioDirtyFlags.ReliableMask) != 0;

            if (isServer)
            {
                if (needsReliable)
                    ApplyDeltaOnObserversReliable(packet);
                else
                    ApplyDeltaOnObservers(packet);
            }
            else
            {
                if (needsReliable)
                    ForwardDeltaToServerReliable(packet);
                else
                    ForwardDeltaToServer(packet);
            }

            _dirtyFlags = AudioDirtyFlags.None;
        }

        void SendPlaybackCommand(AudioPlaybackCommandType type, float playbackTime)
        {
            // Configuration changes made immediately before a playback action must arrive first.
            // Using the reliable lane here also keeps them ordered with the playback command.
            FlushDirtyState(true);

            var command = new AudioPlaybackCommand
            {
                type = type,
                time = playbackTime
            };

            playbackCommandsSent++;

            if (isServer)
                ApplyPlaybackCommandOnObservers(command);
            else
                ForwardPlaybackCommandToServer(command);
        }

        void ApplyPlaybackCommand(AudioPlaybackCommand command)
        {
            if (_audioSource.IsNotValid()) return;

            playbackCommandsApplied++;

            switch (command.type)
            {
                case AudioPlaybackCommandType.Play:
                    SetPlaybackTime(command.time);
                    _audioSource.Play();
                    break;
                case AudioPlaybackCommandType.Stop:
                    _audioSource.Stop();
                    break;
                case AudioPlaybackCommandType.Pause:
                    SetPlaybackTime(command.time);
                    _audioSource.Pause();
                    break;
                case AudioPlaybackCommandType.UnPause:
                    SetPlaybackTime(command.time);
                    _audioSource.Resume();
                    break;
            }
        }

        /// <summary>
        /// Whether the audio source is currently playing
        /// </summary>
        public bool isPlaying => _audioSource.IsValid() && _audioSource.IsPlaying;

        /// <summary>
        /// The audio clip to play
        /// </summary>
        public AudioClip clip
        {
            get => _audioSource.IsValid() ? _audioSource.Clip : null;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.Clip = value;
                _dirtyFlags |= AudioDirtyFlags.Clip;
            }
        }

        /// <summary>
        /// The volume of the audio source (0.0 to 1.0)
        /// </summary>
        public float volume
        {
            get => _audioSource.IsValid() ? _audioSource.Volume : 0f;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.Volume = value;
                _dirtyFlags |= AudioDirtyFlags.Volume;
            }
        }

        /// <summary>
        /// The pitch of the audio source
        /// </summary>
        public float pitch
        {
            get => _audioSource.IsValid() ? _audioSource.Pitch : 1f;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.Pitch = value;
                _dirtyFlags |= AudioDirtyFlags.Pitch;
            }
        }

        /// <summary>
        /// Whether the audio source should loop
        /// </summary>
        public bool loop
        {
            get => _audioSource.IsValid() && _audioSource.Loop;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.Loop = value;
                _dirtyFlags |= AudioDirtyFlags.Loop;
            }
        }

        /// <summary>
        /// Whether the audio source plays positioned in the world
        /// </summary>
        public bool spatial
        {
            get => _audioSource.IsValid() && _audioSource.Spatial;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.Spatial = value;
                _dirtyFlags |= AudioDirtyFlags.Spatial;
            }
        }

        /// <summary>
        /// Within the min distance the audio source will cease to grow louder in volume
        /// </summary>
        public float minDistance
        {
            get => _audioSource.IsValid() ? _audioSource.MinDistance : 1f;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.MinDistance = value;
                _dirtyFlags |= AudioDirtyFlags.MinDistance;
            }
        }

        /// <summary>
        /// The distance a sound stops attenuating at
        /// </summary>
        public float maxDistance
        {
            get => _audioSource.IsValid() ? _audioSource.MaxDistance : 500f;
            set
            {
                if (!IsController(_ownerAuth)) return;
                _audioSource.MaxDistance = value;
                _dirtyFlags |= AudioDirtyFlags.MaxDistance;
            }
        }

        /// <summary>
        /// Playback position in seconds
        /// </summary>
        public float time
        {
            get => GetPlaybackTime();
            set
            {
                if (!IsController(_ownerAuth)) return;
                SetPlaybackTime(value);
                _dirtyFlags |= AudioDirtyFlags.Time;
            }
        }

        /// <summary>
        /// Plays the audio source and sends a reliable ordered playback command.
        /// Remote observers start from zero unless <see cref="time"/> was explicitly set first.
        /// Network transit time is not added to the playback position.
        /// </summary>
        public void Play()
        {
            if (!IsController(_ownerAuth)) return;

            // Play is a new playback event. Start from zero unless the networked time property
            // was explicitly assigned immediately before this call.
            float startTime = (_dirtyFlags & AudioDirtyFlags.Time) != 0 ? GetPlaybackTime() : 0f;
            _audioSource.Play();
            SendPlaybackCommand(AudioPlaybackCommandType.Play, startTime);
        }

        /// <summary>
        /// Sets the clip and plays it from the beginning using a reliable ordered playback command.
        /// Network transit time is not added to the playback position.
        /// </summary>
        public void Play(AudioClip audioClip)
        {
            if (!IsController(_ownerAuth)) return;
            _audioSource.Clip = audioClip;
            _dirtyFlags |= AudioDirtyFlags.Clip;
            _audioSource.Play();
            SendPlaybackCommand(AudioPlaybackCommandType.Play, 0f);
        }

        /// <summary>
        /// Stops the audio source
        /// </summary>
        public void Stop()
        {
            if (!IsController(_ownerAuth)) return;
            _audioSource.Stop();
            SendPlaybackCommand(AudioPlaybackCommandType.Stop, 0f);
        }

        /// <summary>
        /// Pauses the audio source
        /// </summary>
        public void Pause()
        {
            if (!IsController(_ownerAuth)) return;
            _audioSource.Pause();
            SendPlaybackCommand(AudioPlaybackCommandType.Pause, GetPlaybackTime());
        }

        /// <summary>
        /// Resumes the audio source from a paused state
        /// </summary>
        public void UnPause()
        {
            if (!IsController(_ownerAuth)) return;
            _audioSource.Resume();
            SendPlaybackCommand(AudioPlaybackCommandType.UnPause, GetPlaybackTime());
        }

        /// <summary>
        /// Plays an AudioClip as a one-shot sound effect. Does not affect the current clip or play state.
        /// The clip must be registered in NetworkAssets. Remote observers play the full clip on receipt;
        /// network transit time is not added to the playback position.
        /// </summary>
        /// <param name="audioClip">The clip to play</param>
        /// <param name="volumeScale">Volume scale for this one-shot (default 1.0)</param>
        public void PlayOneShot(AudioClip audioClip, float volumeScale = 1f)
        {
            if (!IsController(_ownerAuth)) return;

            FlushDirtyState(true);
            _audioSource.PlayOneShot(audioClip, volumeScale);

            if (isServer)
            {
                OneShotOnObservers(audioClip, volumeScale);
            }
            else
            {
                ForwardOneShotToServer(audioClip, volumeScale);
            }
        }

        [ObserversRpc(excludeSender: true, channel: Channel.Unreliable)]
        private void ApplyDeltaOnObservers(AudioSourceDelta delta)
        {
            if (IsController(_ownerAuth)) return;
            ApplyDelta(delta);
        }

        [ServerRpc(channel: Channel.Unreliable)]
        private void ForwardDeltaToServer(AudioSourceDelta delta)
        {
            if (!_ownerAuth) return;
            ApplyDelta(delta);
            ApplyDeltaOnObservers(delta);
        }

        [ObserversRpc(excludeSender: true)]
        private void ApplyDeltaOnObserversReliable(AudioSourceDelta delta)
        {
            if (IsController(_ownerAuth)) return;
            ApplyDelta(delta);
        }

        [ServerRpc]
        private void ForwardDeltaToServerReliable(AudioSourceDelta delta)
        {
            if (!_ownerAuth) return;
            ApplyDelta(delta);
            ApplyDeltaOnObserversReliable(delta);
        }

        [TargetRpc]
        private void ReconcileState(PlayerID player, AudioSourceState state)
        {
            if (IsController(_ownerAuth)) return;
            ApplyFullState(state);
        }

        [ServerRpc]
        private void ForwardReconcileToServer(PlayerID target, AudioSourceState state)
        {
            if (!_ownerAuth) return;
            ReconcileState(target, state);
        }

        [ObserversRpc(excludeSender: true, channel: Channel.ReliableOrdered)]
        private void ApplyPlaybackCommandOnObservers(AudioPlaybackCommand command)
        {
            if (IsController(_ownerAuth)) return;
            ApplyPlaybackCommand(command);
        }

        [ServerRpc(channel: Channel.ReliableOrdered)]
        private void ForwardPlaybackCommandToServer(AudioPlaybackCommand command)
        {
            if (!_ownerAuth) return;
            ApplyPlaybackCommand(command);
            ApplyPlaybackCommandOnObservers(command);
        }

        [ObserversRpc(excludeSender: true, channel: Channel.ReliableOrdered)]
        private void OneShotOnObservers(AudioClip audioClip, float volumeScale)
        {
            if (IsController(_ownerAuth)) return;
            if (_audioSource.IsValid() && audioClip.IsValid())
                _audioSource.PlayOneShot(audioClip, volumeScale);
        }

        [ServerRpc(channel: Channel.ReliableOrdered)]
        private void ForwardOneShotToServer(AudioClip audioClip, float volumeScale)
        {
            if (!_ownerAuth) return;
            if (_audioSource.IsValid() && audioClip.IsValid())
                _audioSource.PlayOneShot(audioClip, volumeScale);
            OneShotOnObservers(audioClip, volumeScale);
        }
    }

    public enum AudioPlayState : byte
    {
        Stopped,
        Playing,
        Paused
    }

    [Flags]
    enum AudioDirtyFlags : ushort
    {
        None        = 0,
        Clip        = 1 << 0,
        Volume      = 1 << 1,
        Pitch       = 1 << 2,
        Loop        = 1 << 3,
        Spatial     = 1 << 5,
        MinDistance  = 1 << 6,
        MaxDistance  = 1 << 7,
        PlayState   = 1 << 8,
        Time        = 1 << 9,

        /// <summary>
        /// Flags that represent discrete state changes which must arrive reliably.
        /// </summary>
        ReliableMask = Clip | PlayState
    }

    struct AudioSourceState
    {
        public AudioClip clip;
        public float volume;
        public float pitch;
        public bool loop;
        public bool spatial;
        public float minDistance;
        public float maxDistance;
        public AudioPlayState playState;
        public float time;
    }

    enum AudioPlaybackCommandType : byte
    {
        Play,
        Stop,
        Pause,
        UnPause
    }

    struct AudioPlaybackCommand : IPacked
    {
        public AudioPlaybackCommandType type;
        public float time;

        public void Write(BitPacker packer)
        {
            Packer<AudioPlaybackCommandType>.Write(packer, type);
            if (type != AudioPlaybackCommandType.Stop)
                Packer<float>.Write(packer, time);
        }

        public void Read(BitPacker packer)
        {
            Packer<AudioPlaybackCommandType>.Read(packer, ref type);
            if (type != AudioPlaybackCommandType.Stop)
                Packer<float>.Read(packer, ref time);
            else
                time = 0f;
        }
    }

    struct AudioSourceDelta : IPacked
    {
        public AudioDirtyFlags flags;
        public AudioSourceState state;

        public void Write(BitPacker packer)
        {
            Packer<ushort>.Write(packer, (ushort)flags);

            if ((flags & AudioDirtyFlags.Clip) != 0)
                Packer<AudioClip>.Write(packer, state.clip);
            if ((flags & AudioDirtyFlags.Volume) != 0)
                Packer<float>.Write(packer, state.volume);
            if ((flags & AudioDirtyFlags.Pitch) != 0)
                Packer<float>.Write(packer, state.pitch);
            if ((flags & AudioDirtyFlags.Loop) != 0)
                packer.WriteBit(state.loop);
            if ((flags & AudioDirtyFlags.Spatial) != 0)
                packer.WriteBit(state.spatial);
            if ((flags & AudioDirtyFlags.MinDistance) != 0)
                Packer<float>.Write(packer, state.minDistance);
            if ((flags & AudioDirtyFlags.MaxDistance) != 0)
                Packer<float>.Write(packer, state.maxDistance);
            if ((flags & AudioDirtyFlags.PlayState) != 0)
                Packer<AudioPlayState>.Write(packer, state.playState);
            if ((flags & AudioDirtyFlags.Time) != 0)
                Packer<float>.Write(packer, state.time);
        }

        public void Read(BitPacker packer)
        {
            ushort raw = default;
            Packer<ushort>.Read(packer, ref raw);
            flags = (AudioDirtyFlags)raw;

            if ((flags & AudioDirtyFlags.Clip) != 0)
                Packer<AudioClip>.Read(packer, ref state.clip);
            if ((flags & AudioDirtyFlags.Volume) != 0)
                Packer<float>.Read(packer, ref state.volume);
            if ((flags & AudioDirtyFlags.Pitch) != 0)
                Packer<float>.Read(packer, ref state.pitch);
            if ((flags & AudioDirtyFlags.Loop) != 0)
                state.loop = packer.ReadBit();
            if ((flags & AudioDirtyFlags.Spatial) != 0)
                state.spatial = packer.ReadBit();
            if ((flags & AudioDirtyFlags.MinDistance) != 0)
                Packer<float>.Read(packer, ref state.minDistance);
            if ((flags & AudioDirtyFlags.MaxDistance) != 0)
                Packer<float>.Read(packer, ref state.maxDistance);
            if ((flags & AudioDirtyFlags.PlayState) != 0)
                Packer<AudioPlayState>.Read(packer, ref state.playState);
            if ((flags & AudioDirtyFlags.Time) != 0)
                Packer<float>.Read(packer, ref state.time);
        }
    }
}
