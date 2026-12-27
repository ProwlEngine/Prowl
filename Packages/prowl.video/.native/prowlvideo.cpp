/*
 * This file is part of the Prowl Game Engine
 * Licensed under the MIT License. See the LICENSE file in the project root for details.
 */

#include "prowlvideo.h"

#include <algorithm>
#include <climits>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <new>
#include <numeric>
#include <vector>

#if defined(_WIN32)
  #define WIN32_LEAN_AND_MEAN
  #ifndef NOMINMAX
    #define NOMINMAX
  #endif
  #include <windows.h>
#endif

// Every x64 CPU has SSE2, and so does any x86 one that runs a current Windows.
#if defined(__SSE2__) || defined(_M_X64) || defined(_M_IX86)
  #define PV_X86 1
  #include <immintrin.h>
  #if defined(_MSC_VER) && !defined(__clang__)
    #include <intrin.h>
    #define PV_AVX2
  #else
    #define PV_AVX2 __attribute__((target("avx2")))
  #endif
#endif

#include "mkvparser/mkvparser.h"
#include "opus_multistream.h"
#include "vpx/vp8dx.h"
#include "vpx/vpx_decoder.h"

#define OV_EXCLUDE_STATIC_CALLBACKS
#include "minivorbis.h"

namespace {

constexpr double kPi = 3.14159265358979323846;
constexpr long long kSecond = 1000000000LL;

// Damaged frames in a row before giving up on the file.
constexpr int kMaxFailures = 120;

// Larger packets than this are taken for a damaged size field.
constexpr long kMaxPacket = 256L * 1024 * 1024;

// ---- reading ---------------------------------------------------------------------------------

// mkvparser's own cannot be deleted through.
class Reader : public mkvparser::IMkvReader {
public:
    ~Reader() override = default;
};

// mkvparser reads a byte at a time and jumps about, so small reads are served from a window.
class FileReader final : public Reader {
public:
    static std::unique_ptr<FileReader> Open(const char* utf8_path) {
        FILE* file = nullptr;
#if defined(_WIN32)
        const int length = MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, nullptr, 0);
        if (length <= 0) return nullptr;
        std::vector<wchar_t> wide(static_cast<size_t>(length));
        MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, wide.data(), length);
        file = _wfopen(wide.data(), L"rb");
#else
        file = std::fopen(utf8_path, "rb");
#endif
        if (file == nullptr) return nullptr;
        std::setvbuf(file, nullptr, _IONBF, 0);

        std::unique_ptr<FileReader> reader(new FileReader(file));
        if (!reader->Seek(0, SEEK_END)) return nullptr;
#if defined(_WIN32)
        reader->length_ = _ftelli64(file);
#else
        reader->length_ = ftello(file);
#endif
        return reader->length_ > 0 ? std::move(reader) : nullptr;
    }

    ~FileReader() override { std::fclose(file_); }

    int Read(long long pos, long len, unsigned char* buf) override {
        if (pos < 0 || len < 0 || pos > length_ || len > length_ - pos) return -1;
        if (len == 0) return 0;
        if (len >= static_cast<long>(sizeof(window_))) return ReadFile(pos, len, buf) ? 0 : -1;

        if (pos < window_start_ || pos + len > window_start_ + window_size_) {
            const long size = static_cast<long>(std::min<long long>(sizeof(window_), length_ - pos));
            window_size_ = 0;
            if (!ReadFile(pos, size, window_)) return -1;
            window_start_ = pos;
            window_size_ = size;
        }
        std::memcpy(buf, window_ + (pos - window_start_), static_cast<size_t>(len));
        return 0;
    }

    int Length(long long* total, long long* available) override {
        if (total != nullptr) *total = length_;
        if (available != nullptr) *available = length_;
        return 0;
    }

private:
    explicit FileReader(FILE* file) : file_(file) {}

    bool Seek(long long pos, int origin) {
#if defined(_WIN32)
        return _fseeki64(file_, pos, origin) == 0;
#else
        return fseeko(file_, static_cast<off_t>(pos), origin) == 0;
#endif
    }

    bool ReadFile(long long pos, long len, unsigned char* buf) {
        return Seek(pos, SEEK_SET) && std::fread(buf, 1, static_cast<size_t>(len), file_) == static_cast<size_t>(len);
    }

    FILE* file_;
    long long length_ = 0;
    long long window_start_ = 0;
    long window_size_ = 0;
    unsigned char window_[64 * 1024];
};

class MemoryReader final : public Reader {
public:
    MemoryReader(const uint8_t* data, long long length) : data_(data), length_(length) {}

    int Read(long long pos, long len, unsigned char* buf) override {
        if (pos < 0 || len < 0 || pos > length_ || len > length_ - pos) return -1;
        std::memcpy(buf, data_ + pos, static_cast<size_t>(len));
        return 0;
    }

    int Length(long long* total, long long* available) override {
        if (total != nullptr) *total = length_;
        if (available != nullptr) *available = length_;
        return 0;
    }

private:
    const uint8_t* data_;
    long long length_;
};

struct Packet {
    std::vector<uint8_t> data;
    std::vector<uint8_t> alpha;
    long long time = 0;    // Nanoseconds.
    long long discard = 0; // Nanoseconds of padding to drop from the end of the sound.
};

// ---- colour ----------------------------------------------------------------------------------

// What multiplies each component, for 16 bit multiplies that keep the high half and leave 5 fraction bits.
struct Matrix {
    int16_t offset, y, rv, gu, gv, bu;
};

// How a frame's components make colours.
struct Colours {
    double kr = 0.299, kb = 0.114; // How much red and blue count towards luma, BT.601's unless told otherwise.
    bool full = false;             // Whether they use every value, rather than 16 to 235 and 16 to 240.
    bool gbr = false;              // Not really YUV: the planes are green, blue and red.
};

// The file's own tags come before the video's, as in browsers: they can say more, and VP8 says nothing.
Colours colours_of(const vpx_image_t* img, const mkvparser::Colour* tags) {
    enum { kGbr = 0, k709 = 1, k470 = 5, k601 = 6, k240 = 7, k2020 = 9, k2020Constant = 10, kUnknown = 2 };
    long long matrix = tags != nullptr ? tags->matrix_coefficients : kUnknown;
    // Subsampled red and blue make no sense, so that tag is wrong.
    if (matrix == kGbr && img->x_chroma_shift + img->y_chroma_shift != 0) matrix = kUnknown;
    if (matrix != kGbr && matrix != k709 && matrix != k470 && matrix != k601 && matrix != k240 && matrix != k2020 && matrix != k2020Constant) {
        switch (img->cs) {
            case VPX_CS_BT_601: case VPX_CS_SMPTE_170: matrix = k601; break;
            case VPX_CS_BT_709: matrix = k709; break;
            case VPX_CS_SMPTE_240: matrix = k240; break;
            case VPX_CS_BT_2020: matrix = k2020; break;
            case VPX_CS_SRGB: matrix = kGbr; break;
            // Files rarely say, and then high definition is BT.709 by convention.
            default: matrix = img->d_h >= 720 ? k709 : k601; break;
        }
    }

    Colours c;
    if (matrix == k709) { c.kr = 0.2126; c.kb = 0.0722; }
    else if (matrix == k240) { c.kr = 0.212; c.kb = 0.087; }
    else if (matrix == k2020 || matrix == k2020Constant) { c.kr = 0.2627; c.kb = 0.0593; }
    c.gbr = matrix == kGbr;

    const long long range = tags != nullptr ? tags->range : 0;
    c.full = range == 2 || (range != 1 && img->range == VPX_CR_FULL_RANGE);
    return c;
}

// The same as rows for a shader, whose components are from 0 to 1.
void shader_matrix(const Colours& c, float* rows) {
    std::fill(rows, rows + 12, 0.0f);
    if (c.gbr) {
        rows[2] = rows[4] = rows[9] = 1;
        return;
    }
    const double luma = c.full ? 1.0 : 255.0 / 219.0, chroma = c.full ? 1.0 : 255.0 / 224.0;
    const double kg = 1.0 - c.kr - c.kb;
    const double u[3] = {0, chroma * -2 * (1 - c.kb) * c.kb / kg, chroma * 2 * (1 - c.kb)};
    const double v[3] = {chroma * 2 * (1 - c.kr), chroma * -2 * (1 - c.kr) * c.kr / kg, 0};
    for (int i = 0; i < 3; ++i) {
        rows[i * 4] = static_cast<float>(luma);
        rows[i * 4 + 1] = static_cast<float>(u[i]);
        rows[i * 4 + 2] = static_cast<float>(v[i]);
        rows[i * 4 + 3] = static_cast<float>(-(luma * (c.full ? 0 : 16) + (u[i] + v[i]) * 128) / 255);
    }
}

Matrix matrix_for(const Colours& c) {
    const double kr = c.kr, kb = c.kb;
    const bool full = c.full;
    const double luma = (full ? 1.0 : 255.0 / 219.0) * 32 * 512;
    const double chroma = (full ? 1.0 : 255.0 / 224.0) * 32 * 256;
    const double kg = 1.0 - kr - kb;
    auto fixed = [](double v) { return static_cast<int16_t>(std::lround(v)); };

    Matrix m;
    m.offset = full ? 0 : 16;
    m.y = fixed(luma);
    m.rv = fixed(chroma * 2 * (1 - kr));
    m.gu = fixed(chroma * -2 * (1 - kb) * kb / kg);
    m.gv = fixed(chroma * -2 * (1 - kr) * kr / kg);
    m.bu = fixed(chroma * 2 * (1 - kb));
    return m;
}

inline int16_t mulhi(int16_t a, int16_t b) { return static_cast<int16_t>((static_cast<int32_t>(a) * b) >> 16); }

inline uint8_t clamp8(int16_t v) { return static_cast<uint8_t>(v < 0 ? 0 : v > 255 ? 255 : v); }

#if defined(PV_X86)
// X
bool has_avx2() {
  #if defined(_MSC_VER) && !defined(__clang__)
    int info[4];
    __cpuid(info, 0);
    if (info[0] < 7) return false;
    // AVX, and an operating system that saves its registers.
    __cpuid(info, 1);
    if ((info[2] & (1 << 27)) == 0 || (info[2] & (1 << 28)) == 0 || (_xgetbv(0) & 6) != 6) return false;
    __cpuidex(info, 7, 0);
    return (info[1] & (1 << 5)) != 0;
  #else
    __builtin_cpu_init();
    return __builtin_cpu_supports("avx2") != 0;
  #endif
}

const bool kHasAvx2 = has_avx2();

// convert_row 32 pixels at a time, for a CPU with AVX2. Returns how many it did. Each half of a register is worked on by itself.
PV_AVX2 int convert_row_avx2(const Matrix& m, const uint8_t* ys, const uint8_t* us, const uint8_t* vs, const uint8_t* as, uint8_t* out, int width) {
    const __m256i zero = _mm256_setzero_si256(), middle = _mm256_set1_epi8(-128), round = _mm256_set1_epi16(16), offset = _mm256_set1_epi16(m.offset);
    const __m256i cy = _mm256_set1_epi16(m.y), crv = _mm256_set1_epi16(m.rv), cgu = _mm256_set1_epi16(m.gu), cgv = _mm256_set1_epi16(m.gv), cbu = _mm256_set1_epi16(m.bu);
    int x = 0;
    for (; x + 32 <= width; x += 32) {
        const __m256i y8 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(ys + x));
        const __m256i u8 = _mm256_xor_si256(_mm256_loadu_si256(reinterpret_cast<const __m256i*>(us + x)), middle);
        const __m256i v8 = _mm256_xor_si256(_mm256_loadu_si256(reinterpret_cast<const __m256i*>(vs + x)), middle);
        __m256i r[2], g[2], b[2];
        for (int half = 0; half < 2; ++half) {
            const __m256i wide = half == 0 ? _mm256_unpacklo_epi8(y8, zero) : _mm256_unpackhi_epi8(y8, zero);
            const __m256i u = half == 0 ? _mm256_unpacklo_epi8(zero, u8) : _mm256_unpackhi_epi8(zero, u8);
            const __m256i v = half == 0 ? _mm256_unpacklo_epi8(zero, v8) : _mm256_unpackhi_epi8(zero, v8);
            const __m256i y = _mm256_add_epi16(_mm256_mulhi_epi16(_mm256_slli_epi16(_mm256_sub_epi16(wide, offset), 7), cy), round);
            r[half] = _mm256_srai_epi16(_mm256_add_epi16(y, _mm256_mulhi_epi16(v, crv)), 5);
            g[half] = _mm256_srai_epi16(_mm256_add_epi16(y, _mm256_add_epi16(_mm256_mulhi_epi16(u, cgu), _mm256_mulhi_epi16(v, cgv))), 5);
            b[half] = _mm256_srai_epi16(_mm256_add_epi16(y, _mm256_mulhi_epi16(u, cbu)), 5);
        }
        const __m256i r8 = _mm256_packus_epi16(r[0], r[1]), g8 = _mm256_packus_epi16(g[0], g[1]), b8 = _mm256_packus_epi16(b[0], b[1]);
        const __m256i a8 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(as + x));
        const __m256i rg0 = _mm256_unpacklo_epi8(r8, g8), rg1 = _mm256_unpackhi_epi8(r8, g8);
        const __m256i ba0 = _mm256_unpacklo_epi8(b8, a8), ba1 = _mm256_unpackhi_epi8(b8, a8);
        const __m256i p0 = _mm256_unpacklo_epi16(rg0, ba0), p1 = _mm256_unpackhi_epi16(rg0, ba0);
        const __m256i p2 = _mm256_unpacklo_epi16(rg1, ba1), p3 = _mm256_unpackhi_epi16(rg1, ba1);
        __m256i* to = reinterpret_cast<__m256i*>(out + x * 4);
        _mm256_storeu_si256(to + 0, _mm256_permute2x128_si256(p0, p1, 0x20));
        _mm256_storeu_si256(to + 1, _mm256_permute2x128_si256(p2, p3, 0x20));
        _mm256_storeu_si256(to + 2, _mm256_permute2x128_si256(p0, p1, 0x31));
        _mm256_storeu_si256(to + 3, _mm256_permute2x128_si256(p2, p3, 0x31));
    }
    return x;
}
#endif

// Chroma has to be spread to one per pixel already.
void convert_row(const Matrix& m, const uint8_t* ys, const uint8_t* us, const uint8_t* vs, const uint8_t* as, uint8_t* out, int width) {
    int x = 0;

#if defined(PV_X86)
    if (kHasAvx2) x = convert_row_avx2(m, ys, us, vs, as, out, width);

    // The same as below, 16 at a time.
    const __m128i zero = _mm_setzero_si128(), middle = _mm_set1_epi8(-128), round = _mm_set1_epi16(16), offset = _mm_set1_epi16(m.offset);
    const __m128i cy = _mm_set1_epi16(m.y), crv = _mm_set1_epi16(m.rv), cgu = _mm_set1_epi16(m.gu), cgv = _mm_set1_epi16(m.gv), cbu = _mm_set1_epi16(m.bu);
    for (; x + 16 <= width; x += 16) {
        const __m128i y8 = _mm_loadu_si128(reinterpret_cast<const __m128i*>(ys + x));
        // Flipping the top bit takes 128 away, and unpacking above zeroes multiplies by 256.
        const __m128i u8 = _mm_xor_si128(_mm_loadu_si128(reinterpret_cast<const __m128i*>(us + x)), middle);
        const __m128i v8 = _mm_xor_si128(_mm_loadu_si128(reinterpret_cast<const __m128i*>(vs + x)), middle);
        __m128i r[2], g[2], b[2];
        for (int half = 0; half < 2; ++half) {
            const __m128i wide = half == 0 ? _mm_unpacklo_epi8(y8, zero) : _mm_unpackhi_epi8(y8, zero);
            const __m128i u = half == 0 ? _mm_unpacklo_epi8(zero, u8) : _mm_unpackhi_epi8(zero, u8);
            const __m128i v = half == 0 ? _mm_unpacklo_epi8(zero, v8) : _mm_unpackhi_epi8(zero, v8);
            const __m128i y = _mm_add_epi16(_mm_mulhi_epi16(_mm_slli_epi16(_mm_sub_epi16(wide, offset), 7), cy), round);
            r[half] = _mm_srai_epi16(_mm_add_epi16(y, _mm_mulhi_epi16(v, crv)), 5);
            g[half] = _mm_srai_epi16(_mm_add_epi16(y, _mm_add_epi16(_mm_mulhi_epi16(u, cgu), _mm_mulhi_epi16(v, cgv))), 5);
            b[half] = _mm_srai_epi16(_mm_add_epi16(y, _mm_mulhi_epi16(u, cbu)), 5);
        }
        const __m128i r8 = _mm_packus_epi16(r[0], r[1]), g8 = _mm_packus_epi16(g[0], g[1]), b8 = _mm_packus_epi16(b[0], b[1]);
        const __m128i a8 = _mm_loadu_si128(reinterpret_cast<const __m128i*>(as + x));
        const __m128i rg0 = _mm_unpacklo_epi8(r8, g8), rg1 = _mm_unpackhi_epi8(r8, g8);
        const __m128i ba0 = _mm_unpacklo_epi8(b8, a8), ba1 = _mm_unpackhi_epi8(b8, a8);
        __m128i* to = reinterpret_cast<__m128i*>(out + x * 4);
        _mm_storeu_si128(to + 0, _mm_unpacklo_epi16(rg0, ba0));
        _mm_storeu_si128(to + 1, _mm_unpackhi_epi16(rg0, ba0));
        _mm_storeu_si128(to + 2, _mm_unpacklo_epi16(rg1, ba1));
        _mm_storeu_si128(to + 3, _mm_unpackhi_epi16(rg1, ba1));
    }
#endif

    for (; x < width; ++x) {
        const int16_t y = mulhi(static_cast<int16_t>((ys[x] - m.offset) * 128), m.y);
        const int16_t u = static_cast<int16_t>((us[x] - 128) * 256);
        const int16_t v = static_cast<int16_t>((vs[x] - 128) * 256);
        out[x * 4 + 0] = clamp8(static_cast<int16_t>((y + mulhi(v, m.rv) + 16) >> 5));
        out[x * 4 + 1] = clamp8(static_cast<int16_t>((y + mulhi(u, m.gu) + mulhi(v, m.gv) + 16) >> 5));
        out[x * 4 + 2] = clamp8(static_cast<int16_t>((y + mulhi(u, m.bu) + 16) >> 5));
        out[x * 4 + 3] = as[x];
    }
}

// Writes one more than the width when that is odd.
void spread_row(const uint8_t* in, uint8_t* out, int width) {
    const int count = (width + 1) / 2;
    int x = 0;
#if defined(PV_X86)
    for (; x + 16 <= count; x += 16) {
        const __m128i from = _mm_loadu_si128(reinterpret_cast<const __m128i*>(in + x));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(out + x * 2), _mm_unpacklo_epi8(from, from));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(out + x * 2 + 16), _mm_unpackhi_epi8(from, from));
    }
#endif
    for (; x < count; ++x) out[x * 2] = out[x * 2 + 1] = in[x];
}

// ---- sound -----------------------------------------------------------------------------------

// Channels are in the Vorbis order, which Opus shares, and speakers in the usual one: FL FR C LFE BL BR SL SR.
void mix_channels(const float* in, int in_channels, float* out, int out_channels, int frames) {
    // How much of each input channel goes to the left. The right takes them mirrored.
    static const float kLeft[9][8] = {
        {0}, {1}, {1, 0},
        {1, .707f, 0},
        {1, 0, .707f, 0},
        {1, .707f, 0, .707f, 0},
        {1, .707f, 0, .707f, 0, 0},
        {1, .707f, 0, .707f, 0, .5f, 0},
        {1, .707f, 0, .707f, 0, .707f, 0, 0},
    };
    static const float kRight[9][8] = {
        {0}, {1}, {0, 1},
        {0, .707f, 1},
        {0, 1, 0, .707f},
        {0, .707f, 1, 0, .707f},
        {0, .707f, 1, 0, .707f, 0},
        {0, .707f, 1, 0, .707f, .5f, 0},
        {0, .707f, 1, 0, .707f, 0, .707f, 0},
    };
    static const int kSurround51[6] = {0, 2, 1, 5, 3, 4};
    static const int kSurround71[8] = {0, 2, 1, 7, 5, 6, 3, 4};

    if (in_channels == out_channels) {
        const int* order = in_channels == 6 ? kSurround51 : in_channels == 8 ? kSurround71 : nullptr;
        if (order == nullptr) {
            std::memcpy(out, in, sizeof(float) * static_cast<size_t>(frames) * in_channels);
            return;
        }
        for (int i = 0; i < frames; ++i)
            for (int c = 0; c < in_channels; ++c)
                out[i * out_channels + c] = in[i * in_channels + order[c]];
        return;
    }

    float left[8] = {1}, right[8] = {0, 1};
    const int mixed = std::min(in_channels, 8);
    if (in_channels <= 8) {
        float total = 0;
        for (int c = 0; c < mixed; ++c) total += kLeft[in_channels][c];
        for (int c = 0; c < mixed; ++c) {
            left[c] = kLeft[in_channels][c] / total;
            right[c] = kRight[in_channels][c] / total;
        }
    }

    for (int i = 0; i < frames; ++i) {
        const float* from = in + i * in_channels;
        float* to = out + i * out_channels;
        float l = 0, r = 0;
        for (int c = 0; c < mixed; ++c) {
            l += from[c] * left[c];
            r += from[c] * right[c];
        }
        if (out_channels == 1) {
            to[0] = (l + r) * .5f;
            continue;
        }
        to[0] = l;
        to[1] = r;
        for (int c = 2; c < out_channels; ++c) to[c] = 0;
    }
}

// Windowed sinc, with exact ratios so it never drifts. Sample 0 out is sample 0 in.
class Resampler {
public:
    void Init(int in_rate, int out_rate, int channels) {
        const int common = std::gcd(in_rate, out_rate);
        step_ = in_rate / common;
        unit_ = out_rate / common;
        channels_ = channels;
        same_ = in_rate == out_rate;

        const double cutoff = same_ ? 1.0 : std::min(1.0, static_cast<double>(out_rate) / in_rate) * 0.95;
        half_ = same_ ? 0 : static_cast<int>(std::ceil(16 / cutoff));
        phases_ = same_ ? 0 : static_cast<int>(std::min<long long>(unit_, 1024));
        table_.resize(static_cast<size_t>(phases_) * half_ * 2);

        for (int p = 0; p < phases_; ++p) {
            float* taps = table_.data() + static_cast<size_t>(p) * half_ * 2;
            double total = 0;
            for (int t = 0; t < half_ * 2; ++t) {
                const double x = t - half_ + 1 - static_cast<double>(p) / phases_;
                const double w = x / half_;
                const double window = std::fabs(w) >= 1 ? 0 : 0.42 + 0.5 * std::cos(kPi * w) + 0.08 * std::cos(2 * kPi * w);
                const double sinc = x == 0 ? cutoff : std::sin(kPi * cutoff * x) / (kPi * x);
                taps[t] = static_cast<float>(sinc * window);
                total += sinc * window;
            }
            for (int t = 0; t < half_ * 2; ++t) taps[t] = static_cast<float>(taps[t] / total);
        }
        Reset();
    }

    void Reset() {
        buffer_.assign(static_cast<size_t>(half_) * channels_, 0.f);
        position_ = static_cast<size_t>(half_);
        fraction_ = 0;
    }

    // Room for more input, valid until the next call.
    float* Append(int frames) {
        const size_t used = buffer_.size();
        buffer_.resize(used + static_cast<size_t>(frames) * channels_);
        return buffer_.data() + used;
    }

    // Lets the last samples out, which wait for what follows them.
    void Finish() { std::memset(Append(half_), 0, sizeof(float) * static_cast<size_t>(half_) * channels_); }

    int Read(float* out, int frames) {
        const size_t available = buffer_.size() / channels_;
        int done = 0;

        if (same_) {
            done = static_cast<int>(std::min<size_t>(frames, available - position_));
            std::memcpy(out, buffer_.data() + position_ * channels_, sizeof(float) * static_cast<size_t>(done) * channels_);
            position_ += static_cast<size_t>(done);
        } else {
            for (; done < frames && position_ + half_ < available; ++done) {
                const float* taps = table_.data() + static_cast<size_t>(fraction_ * phases_ / unit_) * half_ * 2;
                const float* in = buffer_.data() + (position_ - half_ + 1) * channels_;
                for (int c = 0; c < channels_; ++c) {
                    float sum = 0;
                    for (int t = 0; t < half_ * 2; ++t) sum += in[t * channels_ + c] * taps[t];
                    *out++ = sum;
                }
                fraction_ += step_;
                position_ += static_cast<size_t>(fraction_ / unit_);
                fraction_ %= unit_;
            }
        }

        // What no later sample needs is dropped once there is enough of it to be worth moving the rest.
        const size_t keep = std::min(position_ > static_cast<size_t>(half_) ? position_ - half_ : 0, available);
        if (keep > 8192 || keep == available) {
            buffer_.erase(buffer_.begin(), buffer_.begin() + static_cast<std::ptrdiff_t>(keep * channels_));
            position_ -= keep;
        }
        return done;
    }

private:
    bool same_ = true;
    int channels_ = 1, half_ = 0, phases_ = 0;
    long long step_ = 1, unit_ = 1, fraction_ = 0;
    size_t position_ = 0;
    std::vector<float> table_, buffer_;
};

class AudioDecoder {
public:
    virtual ~AudioDecoder() = default;
    virtual void Reset() = 0;

    // Decodes a packet to interleaved floats and returns its frames, 0 for none or a damaged packet.
    virtual int Decode(const std::vector<uint8_t>& packet, std::vector<float>& out) = 0;

    int rate = 0;
    int channels = 0;
};

class OpusAudio final : public AudioDecoder {
public:
    static std::unique_ptr<AudioDecoder> Create(const uint8_t* head, size_t size) {
        if (head == nullptr || size < 19 || std::memcmp(head, "OpusHead", 8) != 0) return nullptr;

        const int channels = head[9];
        int streams = 1, coupled = channels == 2 ? 1 : 0;
        unsigned char mapping[256] = {0, 1};
        if (head[18] != 0) {
            if (size < 21u + channels) return nullptr;
            streams = head[19];
            coupled = head[20];
            std::memcpy(mapping, head + 21, static_cast<size_t>(channels));
        } else if (channels > 2) {
            return nullptr;
        }
        if (channels < 1) return nullptr;

        int error = OPUS_OK;
        OpusMSDecoder* decoder = opus_multistream_decoder_create(48000, channels, streams, coupled, mapping, &error);
        if (decoder == nullptr || error != OPUS_OK) return nullptr;
        opus_multistream_decoder_ctl(decoder, OPUS_SET_GAIN(static_cast<int16_t>(head[16] | head[17] << 8)));

        std::unique_ptr<OpusAudio> audio(new OpusAudio());
        audio->decoder_ = decoder;
        audio->rate = 48000;
        audio->channels = channels;
        return audio;
    }

    ~OpusAudio() override { opus_multistream_decoder_destroy(decoder_); }

    void Reset() override { opus_multistream_decoder_ctl(decoder_, OPUS_RESET_STATE); }

    int Decode(const std::vector<uint8_t>& packet, std::vector<float>& out) override {
        constexpr int kLongest = 5760; // 120 ms.
        out.resize(static_cast<size_t>(kLongest) * channels);
        return std::max(0, opus_multistream_decode_float(decoder_, packet.data(), static_cast<opus_int32>(packet.size()), out.data(), kLongest, 0));
    }

private:
    OpusAudio() = default;
    OpusMSDecoder* decoder_ = nullptr;
};

class VorbisAudio final : public AudioDecoder {
public:
    // The three headers are laced together: a count, all sizes but the last, then the headers.
    static std::unique_ptr<AudioDecoder> Create(const uint8_t* data, size_t size) {
        if (data == nullptr || size < 3 || data[0] != 2) return nullptr;
        size_t at = 1, sizes[3] = {0, 0, 0};
        for (int i = 0; i < 2; ++i) {
            uint8_t part;
            do {
                if (at >= size) return nullptr;
                part = data[at++];
                sizes[i] += part;
            } while (part == 255);
        }
        if (sizes[0] + sizes[1] > size - at) return nullptr;
        sizes[2] = size - at - sizes[0] - sizes[1];

        std::unique_ptr<VorbisAudio> audio(new VorbisAudio());
        for (int i = 0; i < 3; ++i) {
            ogg_packet packet = MakePacket(data + at, sizes[i], i);
            packet.b_o_s = i == 0;
            if (vorbis_synthesis_headerin(&audio->info_, &audio->comment_, &packet) != 0) return nullptr;
            at += sizes[i];
        }
        if (audio->info_.channels < 1 || audio->info_.rate < 1000 || audio->info_.rate > 384000) return nullptr;
        if (vorbis_synthesis_init(&audio->state_, &audio->info_) != 0) return nullptr;
        vorbis_block_init(&audio->state_, &audio->block_);
        audio->ready_ = true;
        audio->rate = static_cast<int>(audio->info_.rate);
        audio->channels = audio->info_.channels;
        return audio;
    }

    ~VorbisAudio() override {
        if (ready_) {
            vorbis_block_clear(&block_);
            vorbis_dsp_clear(&state_);
        }
        vorbis_comment_clear(&comment_);
        vorbis_info_clear(&info_);
    }

    void Reset() override { vorbis_synthesis_restart(&state_); }

    int Decode(const std::vector<uint8_t>& data, std::vector<float>& out) override {
        ogg_packet packet = MakePacket(data.data(), data.size(), 3);
        if (vorbis_synthesis(&block_, &packet) != 0) return 0;
        vorbis_synthesis_blockin(&state_, &block_);

        int total = 0;
        float** pcm = nullptr;
        for (int frames; (frames = vorbis_synthesis_pcmout(&state_, &pcm)) > 0; total += frames) {
            out.resize(static_cast<size_t>(total + frames) * channels);
            float* to = out.data() + static_cast<size_t>(total) * channels;
            for (int i = 0; i < frames; ++i)
                for (int c = 0; c < channels; ++c) *to++ = pcm[c][i];
            vorbis_synthesis_read(&state_, frames);
        }
        return total;
    }

private:
    VorbisAudio() {
        vorbis_info_init(&info_);
        vorbis_comment_init(&comment_);
    }

    static ogg_packet MakePacket(const uint8_t* data, size_t size, int number) {
        ogg_packet packet{};
        packet.packet = const_cast<uint8_t*>(data);
        packet.bytes = static_cast<long>(size);
        packet.granulepos = -1;
        packet.packetno = number;
        return packet;
    }

    vorbis_info info_{};
    vorbis_comment comment_{};
    vorbis_dsp_state state_{};
    vorbis_block block_{};
    bool ready_ = false;
};

// ---- video -----------------------------------------------------------------------------------

// One stream of VP8 or VP9. A file with transparency has a second for the alpha.
class VideoDecoder {
public:
    ~VideoDecoder() { Close(); }

    bool Open(int codec, int threads) {
        Close();
        vpx_codec_dec_cfg_t config{};
        config.threads = static_cast<unsigned>(threads);
        open_ = vpx_codec_dec_init(&context_, codec == PV_VIDEO_VP9 ? vpx_codec_vp9_dx() : vpx_codec_vp8_dx(), &config, 0) == VPX_CODEC_OK;
        // Lets threads share the rows of a tile, as small videos have only one or two tiles.
        if (open_ && codec == PV_VIDEO_VP9) vpx_codec_control(&context_, VP9D_SET_ROW_MT, 1);
        return open_;
    }

    bool IsOpen() const { return open_; }

    // The image is the decoder's, until the next packet. Null when the packet shows nothing.
    vpx_codec_err_t Decode(const std::vector<uint8_t>& packet, const vpx_image_t** out) {
        *out = nullptr;
        const vpx_codec_err_t error = vpx_codec_decode(&context_, packet.data(), static_cast<unsigned>(packet.size()), nullptr, 0);
        vpx_codec_iter_t iterator = nullptr;
        while (const vpx_image_t* image = vpx_codec_get_frame(&context_, &iterator)) *out = image;
        return error;
    }

private:
    void Close() {
        if (open_) vpx_codec_destroy(&context_);
        open_ = false;
    }

    vpx_codec_ctx_t context_{};
    bool open_ = false;
};

} // namespace

// ---- decoder ---------------------------------------------------------------------------------

struct pv_decoder {
    ~pv_decoder() { delete segment; }

    std::unique_ptr<Reader> reader;
    mkvparser::Segment* segment = nullptr;
    pv_info info{};

    int32_t Open(std::unique_ptr<Reader> from, int threads) {
        reader = std::move(from);

        long long pos = 0;
        mkvparser::EBMLHeader header;
        if (header.Parse(reader.get(), pos) != 0) return PV_ERR_FORMAT;
        if (mkvparser::Segment::CreateInstance(reader.get(), pos, segment) != 0 || segment == nullptr) return PV_ERR_FORMAT;
        // One cut short still plays as far as it goes.
        if (segment->Load() < 0 && segment->GetCount() == 0) return PV_ERR_FORMAT;
        const mkvparser::Tracks* tracks = segment->GetTracks();
        if (tracks == nullptr || segment->GetInfo() == nullptr) return PV_ERR_FORMAT;

        const mkvparser::AudioTrack* audio_track = nullptr;
        for (unsigned long i = 0; i < tracks->GetTracksCount(); ++i) {
            const mkvparser::Track* track = tracks->GetTrackByIndex(i);
            if (track == nullptr || track->GetCodecId() == nullptr) continue;
            if (track->GetType() == mkvparser::Track::kVideo && video_track == nullptr)
                video_track = static_cast<const mkvparser::VideoTrack*>(track);
            else if (track->GetType() == mkvparser::Track::kAudio && audio_track == nullptr)
                audio_track = static_cast<const mkvparser::AudioTrack*>(track);
        }

        // Matroska can compress or encrypt a track, which WebM does not allow.
        if (video_track == nullptr || video_track->GetContentEncodingCount() > 0) return PV_ERR_UNSUPPORTED;
        if (std::strcmp(video_track->GetCodecId(), "V_VP9") == 0) info.video_codec = PV_VIDEO_VP9;
        else if (std::strcmp(video_track->GetCodecId(), "V_VP8") == 0) info.video_codec = PV_VIDEO_VP8;
        else return PV_ERR_UNSUPPORTED;

        const long long width = video_track->GetWidth(), height = video_track->GetHeight();
        if (width < 1 || height < 1 || width > 16384 || height > 16384) return PV_ERR_FORMAT;
        info.width = static_cast<int32_t>(width);
        info.height = static_cast<int32_t>(height);
        if (!video.Open(info.video_codec, std::clamp(threads, 1, 16))) return PV_ERR_DECODE;

        if (audio_track != nullptr) OpenAudio(audio_track);

        long long duration = segment->GetDuration();
        if (duration <= 0 && segment->GetLast() != nullptr) duration = segment->GetLast()->GetLastTime();
        info.duration = std::max(0LL, duration) / 1e9;

        // The first packets say whether there is alpha, and the frame rate when the header does not.
        Seek(0);
        while (video_packets.size() < 60 && Demux() == PV_OK) {}
        for (const Packet& packet : video_packets) info.has_alpha |= packet.alpha.empty() ? 0 : 1;
        if (video_track->GetDefaultDuration() > 0) {
            info.frame_rate = 1e9 / static_cast<double>(video_track->GetDefaultDuration());
        } else if (video_packets.size() > 1 && video_packets.back().time > video_packets.front().time) {
            info.frame_rate = 1e9 * static_cast<double>(video_packets.size() - 1) / static_cast<double>(video_packets.back().time - video_packets.front().time);
        } else {
            info.frame_rate = 30;
        }
        return Seek(0);
    }

    // ---- video ----

    int32_t DecodeFrame(pv_frame* out) {
        image = alpha = nullptr;
        while (true) {
            const int32_t result = NextPacket(video_packets);
            if (result != PV_OK) return result;
            const Packet packet = std::move(video_packets.front());
            video_packets.pop_front();

            const vpx_image_t* decoded = nullptr;
            const vpx_codec_err_t error = video.Decode(packet.data, &decoded);
            if (error == VPX_CODEC_UNSUP_BITSTREAM && !decoded_any) return PV_ERR_UNSUPPORTED;
            if (error != VPX_CODEC_OK) {
                if (++failures >= kMaxFailures) return PV_ERR_DECODE;
                continue;
            }
            failures = 0;

            // Opened at the first alpha, so that files without it have one decoder.
            const vpx_image_t* decoded_alpha = nullptr;
            if (!packet.alpha.empty() && (alpha_video.IsOpen() || alpha_video.Open(info.video_codec, 1)))
                alpha_video.Decode(packet.alpha, &decoded_alpha);

            if (decoded == nullptr) continue;
            decoded_any = true;

            // While seeking, a frame replaced before the time sought to is never shown. The last one always is.
            if (packet.time < seek_time && NextPacket(video_packets) == PV_OK && video_packets.front().time <= seek_time) continue;

            image = decoded;
            alpha = decoded_alpha;
            out->time = static_cast<double>(packet.time) / 1e9;
            out->width = static_cast<int32_t>(decoded->d_w);
            out->height = static_cast<int32_t>(decoded->d_h);
            return PV_OK;
        }
    }

    int32_t CopyFrame(uint8_t* rgba, int32_t stride, int64_t size, bool flip) {
        if (image == nullptr) return PV_ERR_INVALID_ARG;
        if ((image->fmt & VPX_IMG_FMT_HIGHBITDEPTH) != 0) return PV_ERR_UNSUPPORTED;
        const int width = static_cast<int>(image->d_w), height = static_cast<int>(image->d_h);
        if (stride / 4 < width || size / stride < height) return PV_ERR_BUFFER_TOO_SMALL;

        const Colours colours = colours_of(image, video_track->GetColour());
        const Matrix matrix = matrix_for(colours);
        const bool has_alpha = alpha != nullptr && alpha->d_w == image->d_w && alpha->d_h == image->d_h;
        const size_t spread = static_cast<size_t>(width) + 1;
        row.assign(spread * 3, 255);
        uint8_t* opaque = row.data() + spread * 2;

        for (int y = 0; y < height; ++y) {
            const uint8_t* planes[3];
            for (int p = 0; p < 3; ++p) {
                const int line = p == 0 ? y : y >> image->y_chroma_shift;
                planes[p] = image->planes[p] + static_cast<std::ptrdiff_t>(line) * image->stride[p];
            }
            const uint8_t* a = has_alpha ? alpha->planes[0] + static_cast<std::ptrdiff_t>(y) * alpha->stride[0] : opaque;
            uint8_t* out = rgba + static_cast<std::ptrdiff_t>(flip ? height - 1 - y : y) * stride;

            if (colours.gbr) {
                for (int x = 0; x < width; ++x, out += 4) {
                    out[0] = planes[2][x];
                    out[1] = planes[0][x];
                    out[2] = planes[1][x];
                    out[3] = a[x];
                }
                continue;
            }

            if (image->x_chroma_shift != 0) {
                // Rows of chroma cover several lines, so they are only spread when they change.
                if (y == 0 || image->y_chroma_shift == 0 || (y & 1) == 0) {
                    spread_row(planes[1], row.data(), width);
                    spread_row(planes[2], row.data() + spread, width);
                }
                planes[1] = row.data();
                planes[2] = row.data() + spread;
            }
            convert_row(matrix, planes[0], planes[1], planes[2], a, out, width);
        }
        return PV_OK;
    }

    int32_t CopyPlanes(uint8_t* out, int64_t size, pv_planes* planes) {
        if (image == nullptr) return PV_ERR_INVALID_ARG;
        if ((image->fmt & VPX_IMG_FMT_HIGHBITDEPTH) != 0) return PV_ERR_UNSUPPORTED;
        *planes = {};
        planes->width = static_cast<int32_t>(image->d_w);
        planes->height = static_cast<int32_t>(image->d_h);
        planes->chroma_width = (planes->width + static_cast<int32_t>(image->x_chroma_shift)) >> image->x_chroma_shift;
        planes->chroma_height = (planes->height + static_cast<int32_t>(image->y_chroma_shift)) >> image->y_chroma_shift;
        planes->has_alpha = alpha != nullptr && alpha->d_w == image->d_w && alpha->d_h == image->d_h ? 1 : 0;
        const int64_t luma = static_cast<int64_t>(planes->width) * planes->height;
        planes->size = luma * (1 + planes->has_alpha) + static_cast<int64_t>(planes->chroma_width) * planes->chroma_height * 2;
        shader_matrix(colours_of(image, video_track->GetColour()), planes->matrix);
        if (out == nullptr) return PV_OK;
        if (size < planes->size) return PV_ERR_BUFFER_TOO_SMALL;

        auto copy = [&out](const uint8_t* from, std::ptrdiff_t stride, int32_t width, int32_t height) {
            for (int32_t y = 0; y < height; ++y, from += stride, out += width) std::memcpy(out, from, static_cast<size_t>(width));
        };
        copy(image->planes[0], image->stride[0], planes->width, planes->height);
        copy(image->planes[1], image->stride[1], planes->chroma_width, planes->chroma_height);
        copy(image->planes[2], image->stride[2], planes->chroma_width, planes->chroma_height);
        if (planes->has_alpha != 0) copy(alpha->planes[0], alpha->stride[0], planes->width, planes->height);
        return PV_OK;
    }

    // ---- sound ----

    int32_t SetAudioFormat(int32_t rate, int32_t channels) {
        if (rate == 0) {
            out_channels = 0;
            audio_packets.clear();
            return PV_OK;
        }
        if (rate < 1000 || rate > 768000 || channels < 1 || channels > 32) return PV_ERR_INVALID_ARG;
        if (audio == nullptr) return PV_OK;
        out_channels = channels;
        resampler.Init(audio->rate, rate, channels);
        ResetAudio();
        return PV_OK;
    }

    int32_t ReadAudio(float* samples, int32_t count) {
        if (audio == nullptr || out_channels == 0) return 0;

        int32_t done = 0;
        while (true) {
            done += resampler.Read(samples + static_cast<std::ptrdiff_t>(done) * out_channels, count - done);
            if (done >= count) return done;

            if (silence > 0) {
                const int frames = static_cast<int>(std::min(silence, 4096LL));
                std::memset(resampler.Append(frames), 0, sizeof(float) * static_cast<size_t>(frames) * out_channels);
                silence -= frames;
                if (silence == 0) AppendHeld();
                continue;
            }

            if (NextPacket(audio_packets) != PV_OK) {
                if (audio_finished) return done;
                audio_finished = true;
                resampler.Finish();
                continue;
            }
            const Packet packet = std::move(audio_packets.front());
            audio_packets.pop_front();
            DecodeAudio(packet);
        }
    }

    // ---- seeking ----

    int32_t Seek(double seconds) {
        // Beyond this the arithmetic would overflow, and no file is that long.
        const double at = std::isfinite(seconds) ? std::clamp(seconds, 0.0, 1e8) : 0.0;
        seek_time = static_cast<long long>(at * 1e9);
        video_packets.clear();
        audio_packets.clear();
        image = alpha = nullptr;
        failures = 0;
        ResetAudio();

        cluster = segment->GetFirst();
        entry = nullptr;
        demux_end = cluster == nullptr || cluster->EOS();
        if (demux_end || seek_time == 0) return PV_OK;

        const mkvparser::BlockEntry* key = nullptr;
        if (const mkvparser::Cues* cues = segment->GetCues()) {
            while (!cues->DoneParsing()) cues->LoadCuePoint();
            const mkvparser::CuePoint* point = nullptr;
            const mkvparser::CuePoint::TrackPosition* position = nullptr;
            if (cues->GetCount() > 0 && cues->Find(seek_time, video_track, point, position)) key = cues->GetBlock(point, position);
        }
        if (!IsKeyframe(key) && (video_track->Seek(seek_time, key) != 0 || !IsKeyframe(key))) return PV_OK; // From the start, then.

        cluster = key->GetCluster();
        entry = key;
        entry_unread = true;
        return PV_OK;
    }

private:
    void OpenAudio(const mkvparser::AudioTrack* track) {
        info.audio_codec = PV_AUDIO_UNSUPPORTED;
        info.sample_rate = static_cast<int32_t>(std::clamp(track->GetSamplingRate(), 0.0, 1e6));
        info.channels = static_cast<int32_t>(std::clamp(track->GetChannels(), 0LL, 255LL));
        if (track->GetContentEncodingCount() > 0) return;

        size_t size = 0;
        const unsigned char* setup = track->GetCodecPrivate(size);
        if (std::strcmp(track->GetCodecId(), "A_OPUS") == 0) audio = OpusAudio::Create(setup, size);
        else if (std::strcmp(track->GetCodecId(), "A_VORBIS") == 0) audio = VorbisAudio::Create(setup, size);
        if (audio == nullptr) return;

        info.audio_codec = std::strcmp(track->GetCodecId(), "A_OPUS") == 0 ? PV_AUDIO_OPUS : PV_AUDIO_VORBIS;
        info.sample_rate = audio->rate;
        info.channels = audio->channels;
        audio_number = track->GetNumber();
        audio_delay = static_cast<long long>(std::min<unsigned long long>(track->GetCodecDelay(), kSecond));
    }

    bool IsKeyframe(const mkvparser::BlockEntry* at) const {
        return at != nullptr && !at->EOS() && at->GetBlock() != nullptr && at->GetBlock()->IsKey()
            && at->GetBlock()->GetTrackNumber() == video_track->GetNumber() && at->GetBlock()->GetTime(at->GetCluster()) <= seek_time;
    }

    // Reads until the queue has a packet.
    int32_t NextPacket(const std::deque<Packet>& queue) {
        while (queue.empty())
            if (Demux() != PV_OK) return PV_EOF;
        return PV_OK;
    }

    // Reads the next block into its track's queue. A file that breaks off ends there.
    int32_t Demux() {
        if (demux_end) return PV_EOF;

        if (entry_unread) {
            entry_unread = false;
        } else {
            long status = entry == nullptr ? cluster->GetFirst(entry) : cluster->GetNext(entry, entry);
            while (status >= 0 && (entry == nullptr || entry->EOS())) {
                cluster = segment->GetNext(cluster);
                if (cluster == nullptr || cluster->EOS()) break;
                status = cluster->GetFirst(entry);
            }
            if (status < 0 || entry == nullptr || entry->EOS()) {
                demux_end = true;
                return PV_EOF;
            }
        }

        const mkvparser::Block* block = entry->GetBlock();
        const bool is_video = block->GetTrackNumber() == video_track->GetNumber();
        const bool is_audio = out_channels > 0 && block->GetTrackNumber() == audio_number;
        if (!is_video && !is_audio) return PV_OK;

        for (int i = 0; i < block->GetFrameCount(); ++i) {
            const mkvparser::Block::Frame& frame = block->GetFrame(i);
            if (frame.len <= 0 || frame.len > kMaxPacket) continue;

            Packet packet;
            packet.data.resize(static_cast<size_t>(frame.len));
            if (frame.Read(reader.get(), packet.data.data()) != 0) {
                demux_end = true;
                return PV_EOF;
            }
            // Laced frames share a time. Sound counts on from the first, and video is hardly ever laced.
            packet.time = block->GetTime(cluster);

            if (is_audio) {
                packet.time -= audio_delay;
                if (i == block->GetFrameCount() - 1) packet.discard = std::max(0LL, block->GetDiscardPadding());
                audio_packets.push_back(std::move(packet));
                continue;
            }

            for (long a = 0; a < block->GetAdditionCount(); ++a) {
                const mkvparser::Block::Addition* addition = block->GetAddition(a);
                if (addition != nullptr && addition->id == 1 && addition->data != nullptr && addition->len > 0)
                    packet.alpha.assign(addition->data, addition->data + addition->len);
            }
            video_packets.push_back(std::move(packet));
        }
        return PV_OK;
    }

    void ResetAudio() {
        silence = 0;
        held.clear();
        audio_finished = false;
        audio_following = false;
        if (audio == nullptr) return;
        audio->Reset();
        if (out_channels > 0) resampler.Reset();
        audio_next = static_cast<long long>(std::llround(static_cast<double>(seek_time) / 1e9 * audio->rate));
    }

    // Decodes a packet and appends the part after the last sample appended, filling any gap before it.
    void DecodeAudio(const Packet& packet) {
        int frames = audio->Decode(packet.data, pcm);
        if (frames <= 0) return;

        // Times are rounded to the millisecond, so they only count when they are well away from where the last one ended.
        long long start = static_cast<long long>(std::llround(static_cast<double>(packet.time) / 1e9 * audio->rate));
        if (audio_following && std::llabs(start - audio_position) < audio->rate / 12) start = audio_position;
        audio_following = true;
        audio_position = start + frames;

        const long long padding = static_cast<long long>(static_cast<double>(packet.discard) / 1e9 * audio->rate);
        if (padding < frames) frames -= static_cast<int>(padding);

        const long long skip = std::max(0LL, audio_next - start);
        if (skip >= frames) return;
        silence = std::max(0LL, start - audio_next);
        audio_next = start + frames;

        const int count = frames - static_cast<int>(skip);
        held.resize(static_cast<size_t>(count) * out_channels);
        mix_channels(pcm.data() + skip * audio->channels, audio->channels, held.data(), out_channels, count);
        if (silence == 0) AppendHeld();
    }

    void AppendHeld() {
        if (held.empty()) return;
        std::memcpy(resampler.Append(static_cast<int>(held.size() / out_channels)), held.data(), held.size() * sizeof(float));
        held.clear();
    }

    const mkvparser::VideoTrack* video_track = nullptr;
    const mkvparser::Cluster* cluster = nullptr;
    const mkvparser::BlockEntry* entry = nullptr;
    bool entry_unread = false;
    bool demux_end = false;
    std::deque<Packet> video_packets, audio_packets;
    long long seek_time = 0; // Nanoseconds.

    VideoDecoder video, alpha_video;
    const vpx_image_t* image = nullptr;
    const vpx_image_t* alpha = nullptr;
    bool decoded_any = false;
    int failures = 0;
    std::vector<uint8_t> row;

    std::unique_ptr<AudioDecoder> audio;
    long long audio_number = -1;
    long long audio_delay = 0;
    int out_channels = 0;
    Resampler resampler;
    std::vector<float> pcm;  // As decoded.
    std::vector<float> held; // Mixed, waiting for the silence before it.
    long long silence = 0;
    long long audio_next = 0;     // The first sample not yet appended, in the track's own rate.
    long long audio_position = 0; // Where the last packet ended.
    bool audio_following = false;
    bool audio_finished = false;
};

namespace {

// Nothing may be thrown into the caller, which is not C++.
template <typename Body>
int32_t guarded(Body body) {
    try {
        return body();
    } catch (const std::bad_alloc&) {
        return PV_ERR_OUT_OF_MEMORY;
    } catch (...) {
        return PV_ERR_DECODE;
    }
}

template <typename MakeReader>
pv_decoder* open(MakeReader make_reader, int32_t threads, int32_t* out_error) {
    pv_decoder* dec = nullptr;
    const int32_t result = guarded([&]() -> int32_t {
        std::unique_ptr<Reader> reader = make_reader();
        if (reader == nullptr) return PV_ERR_OPEN;
        dec = new pv_decoder();
        return dec->Open(std::move(reader), threads);
    });
    if (out_error != nullptr) *out_error = result;
    if (result == PV_OK) return dec;
    delete dec;
    return nullptr;
}

} // namespace

extern "C" {

int32_t pv_get_abi_version(void) { return PV_ABI_VERSION; }

pv_decoder* pv_open_file(const char* utf8_path, int32_t threads, int32_t* out_error) {
    return open([&] { return utf8_path == nullptr ? nullptr : FileReader::Open(utf8_path); }, threads, out_error);
}

pv_decoder* pv_open_memory(const uint8_t* data, uint64_t size, int32_t threads, int32_t* out_error) {
    return open([&]() -> std::unique_ptr<MemoryReader> {
        if (data == nullptr || size == 0 || size > static_cast<uint64_t>(LLONG_MAX)) return nullptr;
        return std::make_unique<MemoryReader>(data, static_cast<long long>(size));
    }, threads, out_error);
}

void pv_close(pv_decoder* dec) { delete dec; }

int32_t pv_get_info(const pv_decoder* dec, pv_info* out_info) {
    if (dec == nullptr || out_info == nullptr) return PV_ERR_INVALID_ARG;
    *out_info = dec->info;
    return PV_OK;
}

int32_t pv_decode_frame(pv_decoder* dec, pv_frame* out_frame) {
    if (dec == nullptr || out_frame == nullptr) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->DecodeFrame(out_frame); });
}

int32_t pv_copy_planes(pv_decoder* dec, uint8_t* out, int64_t size, pv_planes* out_planes) {
    if (dec == nullptr || out_planes == nullptr) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->CopyPlanes(out, size, out_planes); });
}

int32_t pv_copy_frame(pv_decoder* dec, uint8_t* rgba, int32_t stride, int64_t size, int32_t flip_y) {
    if (dec == nullptr || rgba == nullptr || stride <= 0 || size <= 0) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->CopyFrame(rgba, stride, size, flip_y != 0); });
}

int32_t pv_set_audio_format(pv_decoder* dec, int32_t sample_rate, int32_t channels) {
    if (dec == nullptr) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->SetAudioFormat(sample_rate, channels); });
}

int32_t pv_read_audio(pv_decoder* dec, float* samples, int32_t frame_count) {
    if (dec == nullptr || samples == nullptr || frame_count < 0) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->ReadAudio(samples, frame_count); });
}

int32_t pv_seek(pv_decoder* dec, double seconds) {
    if (dec == nullptr) return PV_ERR_INVALID_ARG;
    return guarded([&] { return dec->Seek(seconds); });
}

} // extern "C"
