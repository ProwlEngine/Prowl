// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

using Prowl.Echo;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Video;

namespace Prowl.Runtime;

/// <summary>
/// Plays a WebM video on a mesh renderer's material, and its sound through an audio source. Read <see cref="Texture"/>
/// to show it anywhere else, such as in a UI.
/// </summary>
[AddComponentMenu("Video/Video Player")]
[ComponentIcon("\uf03d")] // Video
public sealed class VideoPlayer : Component
{
    public const float MinSpeed = 0.1f;
    public const float MaxSpeed = 4f;

    [SerializeField, Tooltip("The video to play.")]
    private VideoClip? _clip;

    [SerializeField, ShowIf(nameof(HasNoClip)), Tooltip("A WebM file to play without a clip, relative to the game's folder unless it is a full path.")]
    private string _filePath = string.Empty;

    [SerializeField] private bool _playOnStart = true;
    [SerializeField] private bool _loop;

    [SerializeField, Range(MinSpeed, MaxSpeed), Tooltip("How fast it plays. The pitch of the sound changes with it.")]
    private float _speed = 1f;

    [SerializeField, Tooltip("Leaves the sound out.")]
    private bool _mute;

    [SerializeField, Tooltip("Shows the video on its first material, using a copy so the original is not changed. The one on this object if empty.")]
    private MeshRenderer? _targetRenderer;

    [SerializeField, Tooltip("The texture of the material the video replaces.")]
    private string _textureProperty = "base_color_map";

    [SerializeField, Tooltip("Plays the sound, and should have nothing else to play. The one on this object if empty, which is added if there is none.")]
    private AudioSource? _audioSource;

    [SerializeIgnore] private VideoStream? _stream;
    [SerializeIgnore] private VideoTexture? _texture;
    [SerializeIgnore] private bool _waitingForClip, _prepared, _started, _paused, _ended;
    [SerializeIgnore] private double _startTime;
    [SerializeIgnore] private double _clock;     // In stream time.
    [SerializeIgnore] private double _loopStart; // The stream time the showing frame's loop began at.
    [SerializeIgnore] private (int Rate, int Channels) _audioFormat;
    [SerializeIgnore] private AudioSource? _playingSource;
    [SerializeIgnore] private int _sourceDevice; // The device generation the source was started on, -1 for none.

    // The renderer's own material, and the copy standing in for it.
    [SerializeIgnore] private MeshRenderer? _boundRenderer;
    [SerializeIgnore] private Material? _originalMaterial, _material;

    /// <summary>Raised when the video has been opened, once for each time it is played from stopped.</summary>
    public event Action? Prepared;

    /// <summary>Raised after a new frame is put in <see cref="Texture"/>.</summary>
    public event Action? FrameReady;

    /// <summary>Raised when the video reaches its end and is not looping.</summary>
    public event Action? Ended;

    private bool HasNoClip => _clip.IsNotValid();

    /// <summary>The video to play. Changing it while playing starts the new one.</summary>
    public VideoClip? Clip
    {
        get => _clip;
        set
        {
            if (ReferenceEquals(_clip, value)) return;
            _clip = value;
            SourceChanged();
        }
    }

    /// <summary>A WebM file to play when there is no <see cref="Clip"/>, relative to <see cref="Application.DataPath"/> unless it is a full path.</summary>
    public string FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath == value) return;
            _filePath = value ?? string.Empty;
            if (HasNoClip) SourceChanged();
        }
    }

    public bool PlayOnStart { get => _playOnStart; set => _playOnStart = value; }

    /// <summary>Whether it starts again on reaching the end, with no gap.</summary>
    public bool Loop
    {
        get => _loop;
        set
        {
            _loop = value;
            if (_stream != null) _stream.Loop = value;
        }
    }

    /// <summary>How fast it plays, from <see cref="MinSpeed"/> to <see cref="MaxSpeed"/>. The pitch of the sound changes with it.</summary>
    public float Speed
    {
        get => _speed;
        set
        {
            _speed = float.IsFinite(value) ? Math.Clamp(value, MinSpeed, MaxSpeed) : 1f;
            if (_playingSource.IsValid()) _playingSource!.Pitch = _speed;
        }
    }

    /// <summary>Leaves the sound out. For its volume and everything else, use the <see cref="AudioSource"/>.</summary>
    public bool Mute { get => _mute; set => _mute = value; }

    /// <summary>The renderer showing the video. The one on this object if null.</summary>
    public MeshRenderer? TargetRenderer
    {
        get => _targetRenderer;
        set
        {
            RestoreMaterial();
            _targetRenderer = value;
            BindMaterial();
        }
    }

    /// <summary>The texture of the renderer's material that the video replaces.</summary>
    public string TextureProperty
    {
        get => _textureProperty;
        set
        {
            RestoreMaterial();
            _textureProperty = value ?? string.Empty;
            BindMaterial();
        }
    }

    /// <summary>What plays the sound. The one on this object if null, which is added if there is none. Takes effect on the next play.</summary>
    public AudioSource? AudioSource { get => _audioSource; set => _audioSource = value; }

    /// <summary>The last frame shown, null before the first. A new texture replaces it if the video's size changes.
    /// The GPU fills it as the game draws, so its pixels can't be read before then. Its bottom row is first, as with any image, so turn it over to draw it with Paper.</summary>
    public Texture2D? Texture => _texture?.Texture;

    /// <summary>Whether the video is open, so that <see cref="Info"/> is known.</summary>
    public bool IsPrepared => _prepared;

    /// <summary>Whether it is playing. True from <see cref="Play"/>, even while the video is still opening.</summary>
    public bool IsPlaying => (_stream != null || _waitingForClip) && !_paused && !_ended;

    public bool IsPaused => _paused;

    /// <summary>What the video holds, empty until it is known.</summary>
    public VideoInfo Info => _stream?.Info ?? (_clip.IsValid() && _clip!.IsLoaded ? _clip.Info : default);

    /// <summary>Length in seconds, 0 until it is known.</summary>
    public double Duration => Info.Duration;

    /// <summary>Where it is in the video, in seconds. Set it to go somewhere else, playing or paused.</summary>
    public double PlaybackTime
    {
        get
        {
            if (_stream == null) return _startTime;
            double time = Math.Max(0, _clock - _loopStart);
            return Duration > 0 ? Math.Min(time, Duration) : time;
        }
        set
        {
            if (!double.IsFinite(value)) return;
            double time = Math.Max(0, value);
            if (Duration > 0) time = Math.Min(time, Duration);
            if (_stream == null)
            {
                _startTime = time;
                return;
            }
            _stream.Seek(time);
            RestartClock(time);
        }
    }

    /// <summary>Plays from the start, from where it was paused, or from a <see cref="PlaybackTime"/> set while stopped.</summary>
    public void Play()
    {
        _paused = false;

        if (_stream != null)
        {
            if (_ended) PlaybackTime = 0;
            return;
        }

        // Nothing can be seen or heard, so nothing is decoded.
        if (Application.IsHeadless) return;

        if (_clip.IsValid())
        {
            // Without blocking the game. Update carries on once it has loaded.
            _waitingForClip = !_clip!.IsLoaded && !_clip.IsMissing && _clip.State != AssetState.Failed;
            if (_waitingForClip) _clip.RequestLoad();
            else Open(_clip.Opener());
        }
        else if (!string.IsNullOrWhiteSpace(_filePath))
        {
            string path = Path.Combine(Application.DataPath, _filePath);
            Open(threads => new VideoDecoder(path, threads));
        }
        else
        {
            Debug.LogWarning($"[{Name}] The video player has no video to play.");
        }
    }

    /// <summary>Holds the frame it is on until <see cref="Play"/>.</summary>
    public void Pause()
    {
        if (!IsPlaying) return;
        _paused = true;
        if (_stream != null) _stream.Running = false;
    }

    /// <summary>Stops and closes the video. The last frame stays on show, and <see cref="Play"/> starts from the beginning.</summary>
    public void Stop()
    {
        if (_playingSource is { } source)
        {
            source.Read -= OnReadAudio;
            if (source.IsValid()) source.Stop();
            _playingSource = null;
        }

        _stream?.Dispose();
        _stream = null;
        _waitingForClip = _prepared = _started = _paused = _ended = false;
        _startTime = _clock = _loopStart = 0;
    }

    /// <inheritdoc/>
    public override void OnEnable()
    {
        BindMaterial();
        if (_playOnStart) Play();
    }

    /// <inheritdoc/>
    public override void OnDisable()
    {
        Stop();
        RestoreMaterial();
    }

    /// <inheritdoc/>
    protected override void OnDispose()
    {
        Stop();
        RestoreMaterial();
        _texture?.Dispose();
        _texture = null;
        base.OnDispose();
    }

    /// <inheritdoc/>
    public override void OnValidate()
    {
        Speed = _speed;
        Loop = _loop;
    }

    /// <inheritdoc/>
    public override void Update()
    {
        if (_waitingForClip)
        {
            if (_clip.IsValid() && _clip!.State is AssetState.Unloaded or AssetState.Loading) return;
            _waitingForClip = false;
            bool paused = _paused;
            Play();
            _paused = paused;
        }

        if (_stream is not { } stream) return;

        if (stream.Error is { } error)
        {
            Debug.LogError($"[{Name}] Could not play {(_clip.IsValid() ? _clip!.Name : _filePath)}. {error}");
            Stop();
            return;
        }

        if (!_prepared)
        {
            if (stream.Info is not { } info) return;
            _prepared = true;
            if (info.HasAudio && _audioFormat.Rate > 0) ConnectAudio();
            Prepared?.Invoke();
            // A handler may have stopped it, or played something else.
            if (!ReferenceEquals(_stream, stream)) return;
        }

        UpdateAudioFormat(stream);
        AdvanceClock(stream);

        // Paused too, for the frame sought to.
        if (stream.TakeFrame(_clock) is { } frame)
        {
            _loopStart = frame.LoopStart;
            Show(frame);
            stream.Recycle(frame);
            FrameReady?.Invoke();
            if (!ReferenceEquals(_stream, stream)) return;
        }

        if (!_ended && !_paused && stream.EndTime is { } end && _clock >= end)
        {
            _ended = true;
            _clock = end;
            stream.Running = false;
            Ended?.Invoke();
        }
    }

    private void Open(Func<int, VideoDecoder> open)
    {
        _audioFormat = _mute ? default : (AudioContext.SampleRate, AudioContext.Channels);
        _stream = new VideoStream(open, _loop, _startTime, _audioFormat.Rate, _audioFormat.Channels);
        _prepared = false;
        RestartClock(_startTime);
        BindMaterial();
    }

    private void SourceChanged()
    {
        bool playing = IsPlaying;
        Stop();
        if (playing) Play();
    }

    private void RestartClock(double time)
    {
        _startTime = 0;
        _clock = time;
        _loopStart = 0;
        _started = _ended = false;
    }

    // Follows what is heard, smoothly, as the sound is handed over in blocks. Without sound it follows the scene's time.
    private void AdvanceClock(VideoStream stream)
    {
        if (_paused || _ended) return;

        if (!_started)
        {
            // Waits for the first frame, rather than starting behind.
            if (!stream.IsReady) return;
            _started = true;
            stream.Running = true;
            return;
        }

        stream.Running = true;
        StartSource();

        if (stream.TryGetAudioTime(_speed, out double heard))
        {
            _clock += Time.UnscaledDeltaTime * _speed;
            double off = heard - _clock;
            _clock = Math.Abs(off) > 0.15 ? heard : _clock + (off * Math.Min(1, Time.UnscaledDeltaTime * 5));
        }
        else
        {
            _clock += Time.DeltaTime * _speed;
            stream.SkipAudio(_clock);
        }
    }

    #region Sound

    private void ConnectAudio()
    {
        AudioSource? source = _audioSource.IsValid() ? _audioSource : GetComponent<AudioSource>();
        if (source.IsNotValid())
        {
            source = GameObject.AddComponent<AudioSource>();
            source.Spatial = false;
        }

        _playingSource = source;
        _sourceDevice = -1;
        source!.Pitch = _speed;
        source.Read += OnReadAudio;
    }

    // Starts it on each new device whatever it says, as a source that was never started says it is playing.
    private void StartSource()
    {
        if (_playingSource.IsNotValid() || !AudioContext.IsInitialized) return;
        if (_sourceDevice == AudioContext.DeviceGeneration && _playingSource!.IsPlaying) return;

        _playingSource!.PlayProcedural();
        // It has nothing to play on until it has caught up with the device itself.
        if (_playingSource.IsPlaying) _sourceDevice = AudioContext.DeviceGeneration;
    }

    // On the audio thread.
    private void OnReadAudio(Span<float> output, ulong frames, int channels)
    {
        if (_stream is { } stream) stream.ReadAudio(output, channels);
        else output.Clear();
    }

    // For when the game reopens the audio device in another format, or mutes the video.
    private void UpdateAudioFormat(VideoStream stream)
    {
        (int Rate, int Channels) format = _mute ? default : (AudioContext.SampleRate, AudioContext.Channels);
        if (format == _audioFormat) return;
        _audioFormat = format;
        if (stream.Info is not { HasAudio: true }) return;

        double time = PlaybackTime;
        stream.SetAudioFormat(format.Rate, format.Channels, time);
        RestartClock(time);
        if (_playingSource.IsNotValid() && format.Rate > 0) ConnectAudio();
    }

    #endregion

    #region Picture

    private void Show(VideoStream.Frame frame)
    {
        if (_texture == null || _texture.Texture.Width != frame.Planes.Width || _texture.Texture.Height != frame.Planes.Height)
        {
            VideoTexture? old = _texture;
            _texture = new VideoTexture(frame.Planes.Width, frame.Planes.Height);
            BindMaterial();
            old?.Dispose();
        }
        _texture.Set(frame.Pixels, frame.Planes);
    }

    // Swaps in a copy of the renderer's material once there is a frame for it, so an asset is never changed.
    private void BindMaterial()
    {
        if (_texture == null || !EnabledInHierarchy) return;

        if (_material.IsNotValid())
        {
            MeshRenderer? renderer = _targetRenderer.IsValid() ? _targetRenderer : GetComponent<MeshRenderer>();
            if (renderer.IsNotValid()) return;

            Material? original = renderer!.Material;
            Material copy = original.IsValid() ? original!.Clone() : new Material(Shader.LoadDefault(DefaultShader.Unlit));
            if (!copy.HasProperty(_textureProperty))
            {
                Debug.LogWarningOnce($"VideoPlayer.Property.{_textureProperty}",
                    $"[{Name}] The material {copy.Name} has no texture called '{_textureProperty}' to show the video on.");
                copy.Dispose();
                return;
            }

            (_boundRenderer, _originalMaterial, _material) = (renderer, original, copy);
            renderer.Material = copy;
        }
        _material!.SetTexture(_textureProperty, _texture.Texture);
    }

    private void RestoreMaterial()
    {
        if (_material.IsNotValid()) return;
        // Unless the game has given it another since.
        if (_boundRenderer.IsValid() && ReferenceEquals(_boundRenderer!.Material, _material)) _boundRenderer.Material = _originalMaterial;
        _material!.Dispose();
        _boundRenderer = null;
        _originalMaterial = _material = null;
    }

    #endregion
}
