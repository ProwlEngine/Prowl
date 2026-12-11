// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Prowl.Runtime.Audio.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct ma_ex_native_data_format
{
    internal ma_format format; /* Sample format. If set to ma_format_unknown, all sample formats are supported. */
    internal UInt32 channels; /* If set to 0, all channels are supported. */
    internal UInt32 sampleRate; /* If set to 0, all sample rates are supported. */
    internal UInt32 flags; /* A combination of MA_DATA_FORMAT_FLAG_* flags. */
}

[StructLayout(LayoutKind.Sequential)]
internal struct ma_ex_device_info
{
    internal IntPtr pName;
    internal Int32 index;
    internal Int32 isDefault;
    internal UInt32 nativeDataFormatCount;
    internal IntPtr nativeDataFormats;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ma_ex_context_config
{
    internal ma_ex_device_info deviceInfo;
    internal UInt32 sampleRate;
    internal byte channels;
    internal UInt32 periodSizeInFrames;
    internal unsafe delegate* unmanaged[Cdecl]<ma_device_ptr, IntPtr, IntPtr, uint, void> deviceDataProc;
}

internal static partial class MiniAudioExNative
{
    private const string LIB_MINIAUDIO_EX = "miniaudioex";

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_free(IntPtr pointer);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_playback_devices_get", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_playback_devices_get(out UInt32 count);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_playback_devices_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_playback_devices_free(IntPtr pDeviceInfo, UInt32 count);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_config_init", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_ex_context_config ma_ex_context_config_init(UInt32 sampleRate, byte channels, UInt32 periodSizeInFrames, ref ma_ex_device_info pDeviceInfo);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_init", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_context_init(ref ma_ex_context_config config);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_uninit", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_context_uninit(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_set_master_volume", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_context_set_master_volume(IntPtr context, float volume);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_get_master_volume", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_context_get_master_volume(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_context_get_engine", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_context_get_engine(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_device_get_user_data", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_device_get_user_data(IntPtr pDevice);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_init", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_audio_source_init(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_uninit", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_uninit(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_play_from_callback", CallingConvention = CallingConvention.Cdecl)]
    private static extern ma_result ma_ex_audio_source_play_from_callback(IntPtr source, IntPtr callback, IntPtr pUserData);

    internal static ma_result ma_ex_audio_source_play_from_callback(IntPtr source, ma_procedural_data_source_proc callback, IntPtr pUserData)
    {
        return ma_ex_audio_source_play_from_callback(source, MarshalHelper.GetFunctionPointerForDelegate(callback), pUserData);
    }

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_play_from_file", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_result ma_ex_audio_source_play_from_file(IntPtr source, [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath, UInt32 streamFromDisk);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_play_from_memory", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_result ma_ex_audio_source_play_from_memory(IntPtr source, IntPtr data, UInt64 dataSize);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_stop", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_stop(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_apply_settings", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_apply_settings(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_volume", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_volume(IntPtr source, float value);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_volume", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_volume(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_pitch", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_pitch(IntPtr source, float value);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_pitch", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_pitch(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_pan", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_pan(IntPtr source, float value);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_pan", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_pan(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_pan_mode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_pan_mode(IntPtr source, ma_pan_mode mode);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_pan_mode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_pan_mode ma_ex_audio_source_get_pan_mode(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_pcm_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_pcm_position(IntPtr source, UInt64 position);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_pcm_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt64 ma_ex_audio_source_get_pcm_position(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_pcm_length", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt64 ma_ex_audio_source_get_pcm_length(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_clip", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_audio_source_get_clip(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_loop", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_loop(IntPtr source, UInt32 loop);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_loop", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt32 ma_ex_audio_source_get_loop(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_position(IntPtr source, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_get_position(IntPtr source, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_direction", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_direction(IntPtr source, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_direction", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_get_direction(IntPtr source, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_velocity", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_velocity(IntPtr source, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_velocity", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_get_velocity(IntPtr source, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_spatialization", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_spatialization(IntPtr source, UInt32 enabled);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_spatialization", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt32 ma_ex_audio_source_get_spatialization(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_attenuation_model", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_attenuation_model(IntPtr source, ma_attenuation_model model);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_attenuation_model", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_attenuation_model ma_ex_audio_source_get_attenuation_model(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_doppler_factor", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_doppler_factor(IntPtr source, float factor);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_doppler_factor", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_doppler_factor(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_min_distance", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_min_distance(IntPtr source, float distance);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_min_distance", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_min_distance(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_max_distance", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_source_set_max_distance(IntPtr source, float distance);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_max_distance", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float ma_ex_audio_source_get_max_distance(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_is_playing", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt32 ma_ex_audio_source_get_is_playing(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_is_at_end", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt32 ma_ex_audio_source_get_is_at_end(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_set_group", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_result ma_ex_audio_source_set_group(IntPtr source, IntPtr soundGroup);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_source_get_group", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_audio_source_get_group(IntPtr source);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_init", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_audio_listener_init(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_uninit", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_uninit(IntPtr listener);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_spatialization", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_spatialization(IntPtr listener, UInt32 enabled);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_spatialization", CallingConvention = CallingConvention.Cdecl)]
    internal static extern UInt32 ma_ex_audio_listener_get_spatialization(IntPtr listener);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_position(IntPtr listener, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_position", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_get_position(IntPtr listener, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_direction", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_direction(IntPtr listener, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_direction", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_get_direction(IntPtr listener, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_velocity", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_velocity(IntPtr listener, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_velocity", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_get_velocity(IntPtr listener, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_world_up", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_world_up(IntPtr listener, float x, float y, float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_world_up", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_get_world_up(IntPtr listener, out float x, out float y, out float z);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_set_cone", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_set_cone(IntPtr listener, float innerAngleInRadians, float outerAngleInRadians, float outerGain);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_audio_listener_get_cone", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_audio_listener_get_cone(IntPtr listener, out float innerAngleInRadians, out float outerAngleInRadians, out float outerGain);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_decode_file", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_decode_file([MarshalAs(UnmanagedType.LPUTF8Str)] string pFilePath, out UInt64 dataLength, out UInt32 channels, out UInt32 sampleRate, UInt32 desiredChannels, UInt32 desiredSampleRate);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_decode_memory", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_decode_memory(IntPtr pData, UInt64 size, out UInt64 dataLength, out UInt32 channels, out UInt32 sampleRate, UInt32 desiredChannels, UInt32 desiredSampleRate);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_engine_read_pcm_frames", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ma_result ma_engine_read_pcm_frames(IntPtr pEngine, IntPtr pFramesOut, UInt64 frameCount, out UInt64 pFramesRead);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_sound_group_init", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ma_ex_sound_group_init(IntPtr context);

    [DllImport(LIB_MINIAUDIO_EX, EntryPoint = "ma_ex_sound_group_uninit", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ma_ex_sound_group_uninit(IntPtr soundGroup);
}
