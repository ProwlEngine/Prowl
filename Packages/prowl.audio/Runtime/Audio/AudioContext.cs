// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Prowl.Runtime.Audio.Native;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Vector;

namespace Prowl.Runtime.Audio;

/// <summary>Handler for a block of mixed device output, called on the audio thread before it is played.</summary>
/// <param name="data">The interleaved output samples. Handlers may modify them in place.</param>
/// <param name="frameCount">How many frames the block holds.</param>
public delegate void DeviceDataEvent(Span<float> data, uint frameCount);

/// <summary>
/// This class is responsible for managing the audio context.
/// </summary>
/// <remarks>
/// Main thread only, like the components built on it. Opening, closing and querying the device throws
/// when called from another thread while the game loop is running. The one exception is the clip buffer
/// table, which is locked because clips are loaded on worker threads and released by finalizers.
/// </remarks>
public static class AudioContext
{
    private static IntPtr s_audioContext;
    // A device being opened on a worker thread by BeginInitialize, until the main thread takes it over.
    private static System.Threading.Tasks.Task<IntPtr> s_openingContext;
    private static unsafe delegate* unmanaged[Cdecl]<ma_device_ptr, IntPtr, IntPtr, uint, void> s_deviceDataProc;
    // Clips with identical data share one native allocation, counted so it is only freed once the last
    // clip using it is disposed (otherwise: double-free / use-after-free).
    private static readonly Dictionary<ulong, (IntPtr Handle, int RefCount)> s_clipBuffers = [];
    // Guards the dictionary above. Add/AddRef/Remove are called from the main thread during
    // normal loading, but AudioClip getting a GC finalizer means Remove can now also run on the
    // dedicated finalizer thread concurrently - a plain Dictionary would corrupt under that race.
    private static readonly object s_clipTableLock = new();
    private static AudioBuffer s_outputBuffer = new AudioBuffer(8192);

    private static uint s_sampleRate = 44100;
    private static uint s_channels = 2;
    private static long s_lastUpdateTime;
    private static float s_deltaTime;
    private static float s_masterVolume = 1.0f;
    private static uint s_periodSizeInFrames = 2048;
    private static int s_deviceIndex = -1;
    private static string s_deviceName = string.Empty;
    private static bool s_deviceProcessFailed;
    private static bool s_suspendedByGame;
    private static bool s_suspendedByPause;
    private static bool s_suspensionApplied;
    private static bool s_deviceLossReported;
    private static bool s_initializeFailed;

    /// <summary>Raised on the audio thread for every block the device is about to play. Handlers must not allocate, block or touch the scene.</summary>
    public static event DeviceDataEvent DataProcess;

    /// <summary>
    /// Raised immediately before the device is closed, while everything built from it is still valid.
    /// Release native objects here rather than after the fact: once the context is gone, so is the node
    /// graph they are attached to, and uninitializing them then is a use after free.
    /// </summary>
    public static event Action DeviceClosing;

    /// <summary>Gets the native audio context.</summary>
    internal static IntPtr NativeContext
    {
        get
        {
            FinishOpening(wait: true);
            return s_audioContext;
        }
    }

    /// <summary>
    /// Converts a world position, direction or velocity into the space the audio engine works in.
    /// </summary>
    /// <remarks>
    /// Prowl is left handed with +Z forward, the audio engine is right handed with -Z forward, so the
    /// two disagree by a mirror on one axis. Mirroring the vectors that cross the boundary is what
    /// gets all three axes right. Mirroring one of the listener's basis vectors instead (negating its
    /// world up, say) also lines left and right back up, but it does it by flipping the handedness of
    /// the basis, which leaves vertical inverted.
    /// </remarks>
    public static Float3 ToAudioSpace(Float3 vector) => new Float3(vector.X, vector.Y, -vector.Z);

    /// <summary>
    /// True once a device is up. False before <see cref="Initialize"/>, after
    /// <see cref="Deinitialize"/>, if the device failed to open, and for the whole of a headless run.
    /// Nothing may be handed to the native layer while this is false.
    /// </summary>
    /// <remarks>
    /// While <see cref="BeginInitialize"/> is still opening the device, this waits for it to finish,
    /// so anything that asks gets the answer it would have had if the device had opened up front.
    /// </remarks>
    public static bool IsInitialized
    {
        get
        {
            FinishOpening(wait: true);
            return s_audioContext != IntPtr.Zero;
        }
    }

    /// <summary>
    /// Bumped every time a device is opened or closed. Anything caching a native object built against
    /// the device compares this to know whether its handle is still the current one or a dangling
    /// pointer from a previous device.
    /// </summary>
    public static int DeviceGeneration { get; private set; }

    /// <summary>The chosen sample rate.</summary>
    public static int SampleRate => (int)s_sampleRate;

    /// <summary>The channel count of the output device.</summary>
    public static int Channels => (int)s_channels;

    /// <summary>Controls the master volume.</summary>
    /// <remarks>This can be set before the device is initialized.</remarks>
    public static float MasterVolume
    {
        get => s_audioContext != IntPtr.Zero ? MiniAudioExNative.ma_ex_context_get_master_volume(s_audioContext) : s_masterVolume;
        set
        {
            // Remembered either way, so a volume set before the device opens (settings load) is not
            // lost, and so the getter still answers in a headless run.
            s_masterVolume = value;
            if (s_audioContext != IntPtr.Zero)
                MiniAudioExNative.ma_ex_context_set_master_volume(s_audioContext, value);
        }
    }

    /// <summary>
    /// Stops the device without closing it, freezing everything that is playing exactly where it is.
    /// Set it for a pause menu, clear it to pick every voice up where it left off.
    /// </summary>
    /// <remarks>
    /// Silencing the master volume instead would leave the mix running, so a game coming back from a
    /// pause would find its music part way past where it stopped.
    ///
    /// Play mode being paused suspends the device too, and the two are tracked apart, so the editor
    /// resuming cannot clear a suspension the game asked for or the other way round.
    /// </remarks>
    public static bool Suspended
    {
        get => s_suspendedByGame;
        set
        {
            if (s_suspendedByGame == value)
                return;

            s_suspendedByGame = value;
            ApplySuspension();
        }
    }

    /// <summary>
    /// Suspends the device for as long as play mode is paused. Driven by the game loop, which is why
    /// this is not the one game code sets: that is <see cref="Suspended"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static bool SuspendedByPause
    {
        get => s_suspendedByPause;
        set
        {
            if (s_suspendedByPause == value)
                return;

            s_suspendedByPause = value;
            ApplySuspension();
        }
    }

    /// <summary>True while the device is stopped, for either reason.</summary>
    public static bool IsSuspended => s_suspendedByGame || s_suspendedByPause;

    /// <summary>
    /// Brings the device into line with whether anything is asking for it to be suspended. Remembered
    /// either way, so a suspension asked for before the device opened still takes effect when it does.
    /// </summary>
    private static void ApplySuspension()
    {
        // Not IsInitialized, which would wait for a device still opening. It is applied once that one opens.
        if (s_audioContext == IntPtr.Zero)
            return;

        bool suspend = IsSuspended;

        if (suspend == s_suspensionApplied)
            return;

        var engine = new ma_engine_ptr(MiniAudioExNative.ma_ex_context_get_engine(s_audioContext));

        ma_result result = suspend
            ? MiniAudioNative.ma_engine_stop(engine)
            : MiniAudioNative.ma_engine_start(engine);

        if (result != ma_result.success)
        {
            Debug.LogWarning($"The audio device could not be {(suspend ? "stopped" : "started")} ({result}).");
            return;
        }

        s_suspensionApplied = suspend;
    }

    /// <summary>The elapsed time since last call to 'Update'.</summary>
    public static float DeltaTime => s_deltaTime;

    /// <summary>
    /// Initializes MiniAudioEx. Call this once at the start of your application. Consider calling
    /// <see cref="BeginInitialize"/> instead to initialize the device on a background thread.
    /// </summary>
    /// <param name="sampleRate">The sample rate to use. Typical sampling rates are 44100 and 48000.</param>
    /// <param name="channels">The number of channels to use. For most purposes 2 is the best choice (stereo audio).</param>
    /// <param name="periodSizeInFrames">Buffer size for audio processing. This value is a 'hint' so in practice it may be different than what you passed.</param>
    /// <param name="deviceInfo">If left null, a default device is used.</param>
    public static void Initialize(uint sampleRate, uint channels, uint periodSizeInFrames = 2048, DeviceInfo deviceInfo = null)
    {
        FinishOpening(wait: true);
        if (s_audioContext != IntPtr.Zero)
            return;

        ma_ex_context_config contextConfig = Configure(sampleRate, channels, periodSizeInFrames, deviceInfo);
        Adopt(MiniAudioExNative.ma_ex_context_init(ref contextConfig));
    }

    /// <summary>
    /// Initializes MiniAudioEx asynchronously. Call this once at the start of your application.
    /// </summary>
    /// <remarks>
    /// Avoid calling any audio methods for as long as possible after calling this method, as the device may not be
    /// fully initialized.
    /// </remarks>
    /// <param name="sampleRate">The sample rate to use. Typical sampling rates are 44100 and 48000.</param>
    /// <param name="channels">The number of channels to use. For most purposes 2 is the best choice (stereo audio).</param>
    /// <param name="periodSizeInFrames">Buffer size for audio processing. This value is a 'hint' so in practice it may be different than what you passed.</param>
    /// <param name="deviceInfo">If left null, a default device is used.</param>
    public static void BeginInitialize(uint sampleRate, uint channels, uint periodSizeInFrames = 2048, DeviceInfo deviceInfo = null)
    {
        FinishOpening(wait: true);
        if (s_audioContext != IntPtr.Zero)
            return;

        ma_ex_context_config contextConfig = Configure(sampleRate, channels, periodSizeInFrames, deviceInfo);
        s_openingContext = System.Threading.Tasks.Task.Run(() => MiniAudioExNative.ma_ex_context_init(ref contextConfig));
    }

    /// <summary>
    /// Takes over the device <see cref="BeginInitialize"/> is opening, if it has opened, or, with
    /// <paramref name="wait"/>, once it has. Main thread only.
    /// </summary>
    private static void FinishOpening(bool wait, [CallerMemberName] string member = "")
    {
        MainThreadContext.AssertMainThread(member);

        System.Threading.Tasks.Task<IntPtr> opening = s_openingContext;
        if (opening == null || (!wait && !opening.IsCompleted))
            return;

        s_openingContext = null;
        Adopt(opening.GetAwaiter().GetResult());
    }

    /// <summary>Records the device settings and builds the native configuration that opens a device with them.</summary>
    private static ma_ex_context_config Configure(uint sampleRate, uint channels, uint periodSizeInFrames, DeviceInfo deviceInfo)
    {
        ma_ex_device_info pDeviceInfo = new ma_ex_device_info
        {
            index = deviceInfo == null ? -1 : deviceInfo.Index,
            pName = IntPtr.Zero,
            nativeDataFormatCount = 0,
            nativeDataFormats = IntPtr.Zero
        };

        AudioContext.s_sampleRate = sampleRate;
        AudioContext.s_channels = channels;
        AudioContext.s_periodSizeInFrames = periodSizeInFrames;
        AudioContext.s_deviceIndex = deviceInfo == null ? -1 : deviceInfo.Index;

        // Kept alongside the index because the index is only meaningful against the enumeration it
        // came from, and reopening this device later happens against a fresh one.
        AudioContext.s_deviceName = deviceInfo == null ? string.Empty : deviceInfo.Name;

        ma_ex_context_config contextConfig = MiniAudioExNative.ma_ex_context_config_init(sampleRate, (byte)channels, periodSizeInFrames, ref pDeviceInfo);

        unsafe
        {
            s_deviceDataProc = &OnDeviceDataProc;
            contextConfig.deviceDataProc = s_deviceDataProc;
        }

        return contextConfig;
    }

    /// <summary>Puts a newly opened device into use, or reports that it failed to open.</summary>
    private static void Adopt(IntPtr context)
    {
        s_audioContext = context;

        if (s_audioContext == IntPtr.Zero)
        {
            // Remembered so Restart knows this was a device that would not open, rather than a run
            // that never asked for audio.
            s_initializeFailed = true;

            Debug.LogError($"Failed to open an audio device at {s_sampleRate} Hz, {s_channels} channels. " +
                           "Audio is disabled for this session.");
            return;
        }

        s_initializeFailed = false;

        DeviceGeneration++;
        MiniAudioExNative.ma_ex_context_set_master_volume(s_audioContext, s_masterVolume);

        // A device opens running, so one opened while something is asking for silence has to be told.
        s_suspensionApplied = false;
        ApplySuspension();

        s_lastUpdateTime = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Reopens a running device with a different format or on a different output. Does nothing if the
    /// settings already match, and nothing at all if no device is open. Opening the first one is
    /// <see cref="Initialize"/>'s job, except that an open which was attempted and failed is tried
    /// again here with the new settings, since changing them is the natural way to fix it.
    /// </summary>
    /// <param name="sampleRate">The sample rate to use, in hertz.</param>
    /// <param name="channels">The number of output channels.</param>
    /// <param name="periodSizeInFrames">Buffer size hint for audio processing.</param>
    /// <param name="deviceInfo">The device to open, or <c>null</c> for the system default.</param>
    /// <remarks>
    /// Everything the old device owned is invalid afterwards, which is what
    /// <see cref="DeviceGeneration"/> exists to tell the rest of the engine. Decoded clip data is not
    /// device owned and survives untouched.
    ///
    /// The no device case is not an oversight. Project settings are applied from paths that never
    /// wanted audio, headless builds and dedicated servers among them, and reopening had no way to
    /// tell those apart from a real format change.
    ///
    /// Returns immediately if the new settings are the same as the old.
    /// </remarks>
    public static void Restart(uint sampleRate, uint channels, uint periodSizeInFrames = 2048, DeviceInfo deviceInfo = null)
    {
        MainThreadContext.AssertMainThread();

        // The name is compared as well, so asking for the same output after the list has been
        // renumbered is not read as a request to move to whatever now sits at that index.
        bool sameSettings =
            s_sampleRate == sampleRate &&
            s_channels == channels &&
            s_periodSizeInFrames == periodSizeInFrames &&
            s_deviceIndex == (deviceInfo == null ? -1 : deviceInfo.Index) &&
            s_deviceName == (deviceInfo == null ? string.Empty : deviceInfo.Name);

        // Configure recorded these before the open started, so a match means the device on its way is
        // already the one being asked for. Update adopts it once it is ready, so there is no reason to
        // block on it here, which at startup is the whole cost the background open was meant to hide.
        if (sameSettings && s_openingContext != null)
            return;

        if (!IsInitialized)
        {
            if (s_initializeFailed)
                Initialize(sampleRate, channels, periodSizeInFrames, deviceInfo);

            return;
        }

        if (sameSettings)
            return;

        Deinitialize();
        Initialize(sampleRate, channels, periodSizeInFrames, deviceInfo);
    }

    /// <summary>
    /// Closes the device and opens it again on the same settings. For picking a device back up after
    /// it has stopped underneath the engine, which <see cref="Restart"/> will not do because nothing
    /// about the settings has changed.
    /// </summary>
    public static void Reopen()
    {
        if (!IsInitialized)
            return;

        uint rate = s_sampleRate;
        uint channelCount = s_channels;
        uint period = s_periodSizeInFrames;
        DeviceInfo device = s_deviceIndex >= 0 ? FindDevice(s_deviceName, s_deviceIndex) : null;

        Deinitialize();
        Initialize(rate, channelCount, period, device);
    }

    /// <summary>
    /// Finds a playback device by the name it reports, falling back to a position in the list. Null
    /// if neither finds one.
    /// </summary>
    /// <remarks>
    /// Names are what survive between two runs. An index is a position in whatever the backend
    /// enumerated this time, so plugging in a headset renumbers the devices after it and a setting
    /// saved as an index quietly comes back pointing at a different output.
    /// </remarks>
    public static DeviceInfo FindDevice(string name, int index = -1)
    {
        DeviceInfo[] devices = GetDevices();
        return (string.IsNullOrEmpty(name) ? null : Array.Find(devices, d => d.Name == name))
            ?? (index >= 0 ? Array.Find(devices, d => d.Index == index) : null);
    }

    /// <summary>
    /// Notices a device that has stopped without being asked to and opens it again.
    /// </summary>
    /// <remarks>
    /// A device can go on its own: the output it was using is unplugged, the driver resets, the
    /// system moves the default elsewhere. miniaudio follows the system default on its own for a
    /// device opened without naming one, so this is the backstop for the cases where it cannot, and
    /// those used to be the rest of the session in silence with nothing logged.
    ///
    /// One attempt, then it stays quiet. A machine with no working output would otherwise reopen a
    /// device it cannot have once a frame, and every failure logs.
    /// </remarks>
    private static void RecoverFromDeviceLoss()
    {
        if (IsSuspended)
            return;

        var engine = new ma_engine_ptr(MiniAudioExNative.ma_ex_context_get_engine(s_audioContext));
        ma_device_ptr device = MiniAudioNative.ma_engine_get_device(engine);

        if (device.pointer == IntPtr.Zero)
            return;

        ma_device_state state = MiniAudioNative.ma_device_get_state(device);

        // Anything mid transition is on its way somewhere on its own account, so it is left alone.
        if (state != ma_device_state.stopped && state != ma_device_state.uninitialized)
        {
            s_deviceLossReported = false;
            return;
        }

        if (s_deviceLossReported)
            return;

        s_deviceLossReported = true;

        Debug.LogWarning("The audio device stopped on its own, which usually means the output it was " +
                         "using went away. Opening it again.");

        Reopen();
    }

    /// <summary>The buffer size the device was opened with, in frames.</summary>
    public static int PeriodSizeInFrames => (int)s_periodSizeInFrames;

    /// <summary>Index of the device in use, or -1 for the system default.</summary>
    public static int DeviceIndex => s_deviceIndex;

    /// <summary>
    /// Name of the device in use, empty when the system default was taken. This is what to persist
    /// for a "remember my output" setting, since <see cref="DeviceIndex"/> only means anything
    /// against the enumeration it came from.
    /// </summary>
    public static string DeviceName => s_deviceName;

    /// <summary>
    /// Closes the device. Clip data outlives it: those are plain allocations the clips themselves own
    /// by reference count, and freeing them here left every live AudioClip holding a dangling pointer,
    /// which is also what made reopening the device impossible.
    /// </summary>
    public static void Deinitialize()
    {
        FinishOpening(wait: true);
        if (s_audioContext == IntPtr.Zero)
            return;

        // Last moment anything built from this context can be touched, so holders get to let go while
        // their calls still mean something. After the uninit below, every one of those handles points
        // into a graph that no longer exists.
        try
        {
            DeviceClosing?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.LogException($"A handler threw while the audio device was closing", ex);
        }

        MiniAudioExNative.ma_ex_context_uninit(s_audioContext);
        s_audioContext = IntPtr.Zero;
        DeviceGeneration++;

        // The next device opens running, whatever this one was left doing.
        s_suspensionApplied = false;
    }

    /// <summary>
    /// Used to calculate delta time and move messages from the audio thread to the main thread. Call this method from within your main thread loop.
    /// </summary>
    public static void Update()
    {
        using FrameStatScope stats = AudioModule.s_stat.Scope();

        // Before the device check: a snapshot transition is a change to the mix that game code asked
        // for, and it has to run to completion whether or not there is anything to hear it on.
        AudioMixer.TickTransitions();

        FinishOpening(wait: false);
        if (s_audioContext == IntPtr.Zero)
            return;

        // Monotonic. DateTime.Now is local time, so a daylight saving shift or a clock correction
        // produced a negative or hour long delta, and this is the only clock doppler is measured on.
        long currentTime = System.Diagnostics.Stopwatch.GetTimestamp();
        s_deltaTime = (float)((currentTime - s_lastUpdateTime) / (double)System.Diagnostics.Stopwatch.Frequency);

        s_lastUpdateTime = currentTime;

        RecoverFromDeviceLoss();
    }

    /// <summary>
    /// The playback devices the system reports, empty if it reports none. Walking them asks the
    /// backend to enumerate the system's hardware and allocates an object per device and per format
    /// each one supports, so this is not something to call every frame.
    /// </summary>
    public static DeviceInfo[] GetDevices()
    {
        IntPtr pDevices = MiniAudioExNative.ma_ex_playback_devices_get(out uint count);

        // Empty rather than null. There is nothing a caller does differently for "the backend would
        // not answer" than for "there are none", and every one of them had to guard against null.
        if (pDevices == IntPtr.Zero)
            return [];

        if (count == 0)
        {
            MiniAudioExNative.ma_ex_playback_devices_free(pDevices, count);
            return [];
        }

        DeviceInfo[] devices = new DeviceInfo[count];

        for (uint i = 0; i < count; i++)
        {
            IntPtr elementPtr = IntPtr.Add(pDevices, (int)i * Marshal.SizeOf<ma_ex_device_info>());
            ma_ex_device_info deviceInfo = Marshal.PtrToStructure<ma_ex_device_info>(elementPtr);
            devices[i] = new DeviceInfo(deviceInfo.pName, deviceInfo.index, deviceInfo.isDefault > 0, deviceInfo.nativeDataFormats, deviceInfo.nativeDataFormatCount);
        }

        MiniAudioExNative.ma_ex_playback_devices_free(pDevices, count);

        return devices;
    }

    /// <summary>
    /// A key with this bit set belongs to a clip that asked for a buffer of its own. Content hashes
    /// give the bit up so the two spaces cannot meet, and a clip that asked not to share cannot be
    /// handed someone else's buffer because a hash happened to equal a counter.
    /// </summary>
    internal const ulong UniqueKeyFlag = 1UL << 63;

    /// <summary>Masks a content hash down to the space shared buffers are keyed in.</summary>
    internal const ulong ContentKeyMask = ~UniqueKeyFlag;

    private static ulong s_uniqueKeyCounter;

    /// <summary>
    /// Allocates a buffer holding a copy of <paramref name="data"/> that is never shared, and returns
    /// it along with the key it is held under. Released the same way a shared one is.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="data"/> is empty.</exception>
    /// <exception cref="OutOfMemoryException">The buffer could not be allocated.</exception>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static unsafe IntPtr AcquireUniqueClipHandle(ReadOnlySpan<byte> data, out ulong key)
    {
        key = 0;
        int length = data.Length;

        if (length == 0)
            throw new ArgumentException("A clip buffer cannot be empty.", nameof(data));

        lock (s_clipTableLock)
        {
            IntPtr handle = (IntPtr)NativeMemory.Alloc((nuint)length);
            data.CopyTo(new Span<byte>((void*)handle, length));

            // A counter rather than a hash of the data, which is the whole point: two clips holding
            // the same bytes have to come out with different keys here.
            key = UniqueKeyFlag | ++s_uniqueKeyCounter;
            s_clipBuffers[key] = (handle, 1);
            return handle;
        }
    }

    /// <summary>
    /// Takes a reference on the shared native buffer for <paramref name="hash"/>, allocating and
    /// filling it from <paramref name="data"/> if this is the first caller to ask for it. Release it
    /// with <see cref="ReleaseClipHandle"/>.
    /// </summary>
    /// <remarks>
    /// Lookup and insert are one operation on purpose. Splitting them let two clips with identical
    /// data both miss the lookup and both allocate, and it let a caller adopt an existing buffer while
    /// forgetting to count the reference, which freed the buffer out from under the other holder.
    ///
    /// <paramref name="hash"/> should not be zero. Nothing stops it, but zero is the key a clip or a
    /// voice holds when it has no buffer, so <see cref="RetainClipHandle"/> and
    /// <see cref="ReleaseClipHandle"/> both ignore it and a buffer stored under it would never be
    /// freed. <see cref="AudioClip"/>'s content hash never produces it.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="data"/> is empty.</exception>
    /// <exception cref="OutOfMemoryException">The buffer could not be allocated.</exception>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static unsafe IntPtr AcquireClipHandle(ulong hash, ReadOnlySpan<byte> data)
    {
        int length = data.Length;

        if (length == 0)
            throw new ArgumentException("A clip buffer cannot be empty.", nameof(data));

        lock (s_clipTableLock)
        {
            ref (IntPtr Handle, int RefCount) entry = ref CollectionsMarshal.GetValueRefOrAddDefault(s_clipBuffers, hash, out bool exists);
            if (exists)
            {
                entry.RefCount++;
                return entry.Handle;
            }

            IntPtr handle = (IntPtr)NativeMemory.Alloc((nuint)length);
            data.CopyTo(new Span<byte>((void*)handle, length));
            entry = (handle, 1);
            return handle;
        }
    }

    /// <summary>
    /// Takes another reference on a buffer that is already cached, without needing the bytes it was
    /// built from. Returns false when nothing is cached under <paramref name="hash"/>.
    /// </summary>
    /// <remarks>
    /// This is what lets a buffer outlive the <see cref="AudioClip"/> that loaded it. Playback hands
    /// the raw pointer to the native decoder, which reads it on the audio thread for as long as the
    /// voice sounds, and the clip is free to be disposed in the meantime: an asset reimport does
    /// exactly that, and so does a clip nothing kept a reference to being collected. Freeing the
    /// buffer while a voice is reading it is a use after free with no useful stack.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static bool RetainClipHandle(ulong hash)
    {
        if (hash == 0)
            return false;

        lock (s_clipTableLock)
        {
            ref (IntPtr Handle, int RefCount) entry = ref CollectionsMarshal.GetValueRefOrNullRef(s_clipBuffers, hash);
            if (Unsafe.IsNullRef(ref entry))
                return false;

            entry.RefCount++;
            return true;
        }
    }

    /// <summary>How many clips currently hold the shared buffer for this hash, 0 if it is not cached.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static int GetClipRefCount(ulong hash)
    {
        lock (s_clipTableLock)
            return s_clipBuffers.TryGetValue(hash, out (IntPtr Handle, int RefCount) entry) ? entry.RefCount : 0;
    }

    /// <summary>Drops one reference on a shared buffer, freeing it once the last holder lets go.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public static unsafe void ReleaseClipHandle(ulong hash)
    {
        if (hash == 0)
            return;

        lock (s_clipTableLock)
        {
            ref (IntPtr Handle, int RefCount) entry = ref CollectionsMarshal.GetValueRefOrNullRef(s_clipBuffers, hash);
            if (Unsafe.IsNullRef(ref entry))
                return;

            if (--entry.RefCount > 0)
                return;

            NativeMemory.Free((void*)entry.Handle);
            s_clipBuffers.Remove(hash);
        }
    }

    // The device thread calls this directly, so an exception leaving it is undefined behaviour rather
    // than a stack trace. A subscriber that throws must not be able to take the process with it.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void OnDeviceDataProc(ma_device_ptr pDevice, IntPtr pOutput, IntPtr pInput, uint frameCount)
    {
        IntPtr pEngine = MiniAudioExNative.ma_ex_device_get_user_data(pDevice.pointer);
        MiniAudioExNative.ma_engine_read_pcm_frames(pEngine, pOutput, frameCount, out _);

        try
        {
            Span<float> buffer = new Span<float>((void*)pOutput, (int)(frameCount * s_channels));

            DataProcess?.Invoke(buffer, frameCount);

            s_outputBuffer.Write(buffer);
        }
        catch (Exception ex)
        {
            // Latched: building this message every block would allocate on the device thread forever.
            if (!s_deviceProcessFailed)
            {
                s_deviceProcessFailed = true;
                Debug.LogException($"An audio device data handler threw, further failures are not reported", ex);
            }
        }
    }

    /// <summary>
    /// Copies the most recent block of mixed output into <paramref name="buffer"/>, for meters and
    /// spectrum displays.
    /// </summary>
    /// <param name="buffer">
    /// The span that receives the samples. One of <see cref="AudioBuffer.Capacity"/> samples always
    /// holds a whole block; a smaller one receives the start of it.
    /// </param>
    /// <returns>How many samples were written, or 0 when there is nothing new to show.</returns>
    public static int GetOutputBuffer(Span<float> buffer) => s_outputBuffer.Read(buffer);
}

/// <summary>How a source's volume falls off with distance from the listener.</summary>
public enum AttenuationModel
{
    /// <summary>No attenuation; volume is the same at any distance.</summary>
    None,
    /// <summary>Inverse distance falloff.</summary>
    Inverse,
    /// <summary>Linear falloff between the minimum and maximum distance.</summary>
    Linear,
    /// <summary>Exponential falloff.</summary>
    Exponential
}

/// <summary>How a source's stereo signal is placed when it is positioned in space.</summary>
public enum PanMode
{
    /// <summary>Balances the left and right channels against each other.</summary>
    Balance,
    /// <summary>Pans the whole signal between the speakers.</summary>
    Pan
}

/// <summary>How samples are laid out in a device's native format.</summary>
public enum AudioSampleFormat
{
    /// <summary>The device did not report a format, meaning it accepts any of them.</summary>
    Unknown = 0,
    /// <summary>Unsigned 8 bit samples.</summary>
    UInt8 = 1,
    /// <summary>Signed 16 bit samples.</summary>
    Int16 = 2,
    /// <summary>Tightly packed, three bytes per sample.</summary>
    Int24 = 3,
    /// <summary>Signed 32 bit integer samples.</summary>
    Int32 = 4,
    /// <summary>32 bit floating point samples.</summary>
    Float32 = 5,
}

/// <summary>One format a playback device reports it can run at natively.</summary>
public struct DeviceDataFormat
{
    /// <summary>Sample format, or Unknown when every format is supported.</summary>
    public AudioSampleFormat Format;
    /// <summary>Channel count, or 0 when every count is supported.</summary>
    public uint Channels;
    /// <summary>Sample rate, or 0 when every rate is supported.</summary>
    public uint SampleRate;
    /// <summary>Device specific flags reported alongside the format.</summary>
    public uint Flags;
}

/// <summary>Describes an audio output device, as reported by the audio backend.</summary>
public sealed class DeviceInfo
{
    /// <summary>The device's display name.</summary>
    public string Name { get; }

    /// <summary>The device's index within the list returned by <see cref="AudioContext.GetDevices"/>.</summary>
    public int Index { get; }

    /// <summary>Whether this is the system's default output device.</summary>
    public bool IsDefault { get; }

    /// <summary>The native formats the device reports, or <c>null</c> if it reported none.</summary>
    public DeviceDataFormat[] Formats { get; }

    /// <summary>Reads a device description from the native backend's structures.</summary>
    /// <param name="pName">Pointer to the device name as a null terminated UTF-8 string, or zero for no name.</param>
    /// <param name="index">The device's index in the device list.</param>
    /// <param name="isDefault">Whether this is the system default device.</param>
    /// <param name="pFormats">Pointer to an array of native data format structures, or zero for none.</param>
    /// <param name="formatCount">How many entries <paramref name="pFormats"/> holds.</param>
    public DeviceInfo(IntPtr pName, int index, bool isDefault, IntPtr pFormats, uint formatCount)
    {
        // Miniaudio reports names in UTF-8.
        Name = pName != IntPtr.Zero ? Marshal.PtrToStringUTF8(pName) : string.Empty;
        Index = index;
        IsDefault = isDefault;

        if (formatCount > 0 && pFormats != IntPtr.Zero)
        {
            DeviceDataFormat[] formats = Formats = new DeviceDataFormat[formatCount];
            for (int i = 0; i < formats.Length; i++)
            {
                IntPtr elementPtr = IntPtr.Add(pFormats, i * Marshal.SizeOf<ma_ex_native_data_format>());
                ma_ex_native_data_format f = Marshal.PtrToStructure<ma_ex_native_data_format>(elementPtr);
                formats[i] = new DeviceDataFormat
                {
                    Channels = f.channels,
                    Flags = f.flags,
                    Format = (AudioSampleFormat)f.format,
                    SampleRate = f.sampleRate
                };
            }
        }
    }
}

/// <summary>
/// Hands the most recent block of audio from the audio thread to the game thread, for meters, scopes
/// and spectrum displays.
/// </summary>
/// <remarks>
/// One writer and one reader, and the writer never waits. Both used to take the same lock, which meant
/// the audio thread could block behind the game thread copying the whole buffer out: the game thread
/// stalling is a slow frame, the audio thread stalling is an audible dropout.
///
/// Instead the writer bumps a counter either side of the copy, odd while it is mid-write. The reader
/// takes the counter, copies, and takes it again: unchanged and even means it saw a whole block, and
/// anything else means the writer overtook it, so it retries a few times and then reports nothing new.
/// Missing an occasional block is invisible in a visualiser, which is all this feeds.
/// </remarks>
public sealed class AudioBuffer
{
    private const int ReadAttempts = 4;

    private readonly float[] _buffer;
    private volatile int _sequence;
    private volatile int _currentLength;
    private bool _truncationReported;

    /// <summary>The most samples one written block can hold, and so the size of destination that always fits a whole one.</summary>
    public int Capacity => _buffer.Length;

    /// <summary>Creates a buffer that holds up to a fixed number of samples.</summary>
    /// <param name="capacityPowerOfTwo">The capacity in samples. Must be a positive power of two.</param>
    /// <exception cref="ArgumentException"><paramref name="capacityPowerOfTwo"/> is not a positive power of two.</exception>
    public AudioBuffer(int capacityPowerOfTwo)
    {
        if (!BitOperations.IsPow2(capacityPowerOfTwo))
            throw new ArgumentException("capacityPowerOfTwo must be power of two");
        _buffer = new float[capacityPowerOfTwo];
    }

    /// <summary>
    /// Copies as much of <paramref name="src"/> as fits and returns how much that was. Anything past
    /// the capacity is dropped rather than written past the end of the array, which is what happened
    /// when the destination was sized from the source and so bounds-checked itself.
    /// </summary>
    public int Write(ReadOnlySpan<float> src)
    {
        int count = Math.Min(src.Length, _buffer.Length);

        // Latched: this runs on the audio thread, where formatting a message per block is worse
        // than the truncation it is reporting.
        if (src.Length > _buffer.Length && !_truncationReported)
        {
            _truncationReported = true;
            Debug.LogWarning($"AudioBuffer was handed {src.Length} samples but holds {_buffer.Length}. The remainder is dropped.");
        }

        // Odd for the duration of the copy, so a reader can tell it caught a half written block.
        _sequence++;

        // A volatile write only keeps earlier stores ahead of it, not later ones behind it. Without a
        // full fence the copy below can become visible before the odd count does on a weakly ordered
        // CPU such as ARM64, and a reader would accept a half written block as a whole one.
        Interlocked.MemoryBarrier();

        src.Slice(0, count).CopyTo(_buffer);

        _currentLength = count;
        _sequence++;
        return count;
    }

    /// <summary>
    /// Copies the samples written by the last <see cref="Write"/> into <paramref name="output"/>.
    /// A destination shorter than the block receives the start of it.
    /// </summary>
    /// <param name="output">The span that receives the samples. <see cref="Capacity"/> samples always fit a whole block.</param>
    /// <returns>
    /// How many samples were copied. 0 when nothing has been written, or when the writer kept
    /// overtaking the read, meaning there is nothing consistent to show.
    /// </returns>
    public int Read(Span<float> output)
    {
        for (int attempt = 0; attempt < ReadAttempts; attempt++)
        {
            int before = _sequence;

            // Odd means a write is in progress, so there is no point copying yet.
            if ((before & 1) != 0)
                continue;

            int length = Math.Min(_currentLength, output.Length);

            if (length > 0)
            {
                // Only the written span, not the whole capacity. Everything past it is stale and
                // the caller is told not to read it by the return value.
                _buffer.AsSpan(0, length).CopyTo(output);
            }

            // The mirror of the fence in Write. A volatile read only keeps later loads behind it, so
            // without this the copy could still be reading after the check that is meant to vouch for it.
            Interlocked.MemoryBarrier();

            // Unchanged means no write started or finished while the copy was happening, so what was
            // copied is one whole block rather than two halves of different ones.
            if (_sequence == before)
                return length;
        }

        return 0;
    }
}
