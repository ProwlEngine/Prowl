/*
 * This file is part of the Prowl Game Engine
 * Licensed under the MIT License. See the LICENSE file in the project root for details.
 *
 * Plays WebM files: libwebm reads the container, libvpx decodes VP8 and VP9, and libopus and libvorbis
 * decode the sound. Runtime/Video/Native/VideoNative.cs mirrors this header, so change them together.
 *
 * A pv_decoder may be used from any thread, but only by one at a time.
 */

#ifndef PROWL_VIDEO_H_
#define PROWL_VIDEO_H_

#include <stdint.h>

#if defined(_WIN32)
  #define PV_API __declspec(dllexport)
#else
  #define PV_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Raised with every change to this header, so a mismatched library is refused rather than misread. */
#define PV_ABI_VERSION 3

typedef struct pv_decoder pv_decoder;

enum { PV_VIDEO_NONE = 0, PV_VIDEO_VP8 = 1, PV_VIDEO_VP9 = 2 };
enum { PV_AUDIO_NONE = 0, PV_AUDIO_VORBIS = 1, PV_AUDIO_OPUS = 2, PV_AUDIO_UNSUPPORTED = 3 };

enum {
    PV_OK = 0,
    PV_EOF = 1,
    PV_ERR_INVALID_ARG = -1,
    PV_ERR_OPEN = -2,        /* The file could not be read. */
    PV_ERR_FORMAT = -3,      /* It is not a WebM file, or is damaged. */
    PV_ERR_UNSUPPORTED = -4, /* It has no VP8 or VP9 video. */
    PV_ERR_DECODE = -5,
    PV_ERR_OUT_OF_MEMORY = -6,
    PV_ERR_BUFFER_TOO_SMALL = -7
};

typedef struct pv_info {
    double duration;    /* Seconds, 0 when the file does not say. */
    double frame_rate;  /* The average, measured when the file does not say. */
    int32_t width;
    int32_t height;
    int32_t video_codec;
    int32_t has_alpha;
    int32_t audio_codec;
    int32_t sample_rate; /* As stored. pv_read_audio returns the rate set with pv_set_audio_format. */
    int32_t channels;
    int32_t reserved;
} pv_info;

typedef struct pv_frame {
    double time;     /* Seconds from the start of the file. */
    int32_t width;   /* May differ from pv_info's: VP8 and VP9 can change size partway. */
    int32_t height;
} pv_frame;

/* A frame as it was compressed, for a shader to convert. */
typedef struct pv_planes {
    int64_t size;          /* Bytes pv_copy_planes writes. */
    int32_t width;
    int32_t height;
    int32_t chroma_width;  /* Of U and V, which often have fewer pixels than Y. */
    int32_t chroma_height;
    int32_t has_alpha;
    int32_t reserved;
    /* Three rows of four giving red, green and blue from Y, U, V and 1, each from 0 to 1. */
    float matrix[12];
} pv_planes;

PV_API int32_t pv_get_abi_version(void);

/* Both return NULL on failure, with the reason in out_error. threads is how many decode the video. */
PV_API pv_decoder* pv_open_file(const char* utf8_path, int32_t threads, int32_t* out_error);

/* The data is not copied, so it has to stay where it is until pv_close. */
PV_API pv_decoder* pv_open_memory(const uint8_t* data, uint64_t size, int32_t threads, int32_t* out_error);

PV_API void pv_close(pv_decoder* dec);

PV_API int32_t pv_get_info(const pv_decoder* dec, pv_info* out_info);

/*
 * Decodes the next video frame and keeps it for pv_copy_frame. Returns PV_OK, PV_EOF or an error.
 * Damaged frames are skipped, so an error means the rest of the file cannot be decoded.
 */
PV_API int32_t pv_decode_frame(pv_decoder* dec, pv_frame* out_frame);

/*
 * Writes the frame pv_decode_frame returned as RGBA8, its bottom row first when flip_y is set.
 * stride is the bytes from one row to the next, and size the whole buffer's.
 */
PV_API int32_t pv_copy_frame(pv_decoder* dec, uint8_t* rgba, int32_t stride, int64_t size, int32_t flip_y);

/*
 * Writes the frame pv_decode_frame returned without converting it: all of Y, then U, V, and alpha if it has any,
 * a byte a pixel, the top row first and with nothing between rows. With a NULL out it only describes the frame.
 */
PV_API int32_t pv_copy_planes(pv_decoder* dec, uint8_t* out, int64_t size, pv_planes* out_planes);

/*
 * Turns the sound on in this format, or off with a rate of 0. It is off until this is called, and packets
 * are not kept while it is off, so turn it on before decoding or follow it with a seek.
 */
PV_API int32_t pv_set_audio_format(pv_decoder* dec, int32_t sample_rate, int32_t channels);

/*
 * Reads up to frame_count frames of interleaved floats. The first one after opening or seeking is the sample
 * at exactly 0 or the time sought to, and none are missing after it: gaps in the file are read as silence.
 * Returns how many were read, 0 at the end, or an error.
 */
PV_API int32_t pv_read_audio(pv_decoder* dec, float* samples, int32_t frame_count);

/* Makes the next frame the one shown at this time, and the next sample the one heard at it. */
PV_API int32_t pv_seek(pv_decoder* dec, double seconds);

#ifdef __cplusplus
}
#endif

#endif /* PROWL_VIDEO_H_ */
