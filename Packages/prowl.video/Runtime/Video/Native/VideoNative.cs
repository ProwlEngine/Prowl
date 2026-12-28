// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.Runtime.Video.Native;

/// <summary>The prowlvideo library. Mirrors .native/prowlvideo.h, so change them together.</summary>
internal static unsafe class VideoNative
{
    internal const string Library = "prowlvideo";
    internal const int AbiVersion = 3;

    internal const int Ok = 0;
    internal const int Eof = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Info
    {
        public double Duration;
        public double FrameRate;
        public int Width;
        public int Height;
        public int VideoCodec;
        public int HasAlpha;
        public int AudioCodec;
        public int SampleRate;
        public int Channels;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public double Time;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Planes
    {
        public long Size;
        public int Width;
        public int Height;
        public int ChromaWidth;
        public int ChromaHeight;
        public int HasAlpha;
        public int Reserved;
        public Float4 Red;
        public Float4 Green;
        public Float4 Blue;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_get_abi_version();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr pv_open_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int threads, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr pv_open_memory(IntPtr data, ulong size, int threads, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void pv_close(IntPtr decoder);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_get_info(IntPtr decoder, out Info info);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_decode_frame(IntPtr decoder, out Frame frame);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_copy_frame(IntPtr decoder, byte* rgba, int stride, long size, int flipY);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_copy_planes(IntPtr decoder, byte* output, long size, out Planes planes);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_set_audio_format(IntPtr decoder, int sampleRate, int channels);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_read_audio(IntPtr decoder, float* samples, int frameCount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int pv_seek(IntPtr decoder, double seconds);
}
