// This file is part of the Prowl Game Engine
// The grid is libtiff's uvcode.h (https://gitlab.com/libtiff/libtiff), from the LogLuv codec, under this notice:
//
// Copyright (c) 1997 Greg Ward Larson
// Copyright (c) 1997 Silicon Graphics, Inc.
//
// Permission to use, copy, modify, distribute, and sell this software and
// its documentation for any purpose is hereby granted without fee, provided
// that (i) the above copyright notices and this permission notice appear in
// all copies of the software and related documentation, and (ii) the names of
// Sam Leffler, Greg Larson and Silicon Graphics may not be used in any
// advertising or publicity relating to the software without the specific,
// prior written permission of Sam Leffler, Greg Larson and Silicon Graphics.
//
// THE SOFTWARE IS PROVIDED "AS-IS" AND WITHOUT WARRANTY OF ANY KIND,
// EXPRESS, IMPLIED OR OTHERWISE, INCLUDING WITHOUT LIMITATION, ANY
// WARRANTY OF MERCHANTABILITY OR FITNESS FOR A PARTICULAR PURPOSE.
//
// IN NO EVENT SHALL SAM LEFFLER, GREG LARSON OR SILICON GRAPHICS BE LIABLE
// FOR ANY SPECIAL, INCIDENTAL, INDIRECT OR CONSEQUENTIAL DAMAGES OF ANY KIND,
// OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
// WHETHER OR NOT ADVISED OF THE POSSIBILITY OF DAMAGE, AND ON ANY THEORY OF
// LIABILITY, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE
// OF THIS SOFTWARE.

namespace Prowl.Aperture.Decoders.Tiff;

/// <summary>
/// The chromaticity grid the twenty four bit log luminance form indexes into. The grid is not
/// regular, so each row states where it starts, how many cells it holds and how many came before.
/// </summary>
internal static class LogLuvTable
{
    /// <summary>The side of one cell, in chromaticity.</summary>
    public const double CellSize = 0.003500;

    /// <summary>Where the first row sits.</summary>
    public const double FirstRow = 0.016940;

    /// <summary>How many cells the whole grid holds.</summary>
    public const int Cells = 16289;

    /// <summary>Where each row starts across, how many cells it holds, and how many precede it.</summary>
    public static ReadOnlySpan<double> Starts =>
    [
        0.247663, 0.243779, 0.241684, 0.237874, 0.235906, 0.232153,
        0.228352, 0.226259, 0.222371, 0.220410, 0.214710, 0.212714,
        0.210721, 0.204976, 0.202986, 0.199245, 0.195525, 0.193560,
        0.189878, 0.186216, 0.186216, 0.182592, 0.179003, 0.175466,
        0.172001, 0.172001, 0.168612, 0.168612, 0.163575, 0.158642,
        0.158642, 0.158642, 0.153815, 0.153815, 0.149097, 0.149097,
        0.142746, 0.142746, 0.142746, 0.138270, 0.138270, 0.138270,
        0.132166, 0.132166, 0.126204, 0.126204, 0.126204, 0.120381,
        0.120381, 0.120381, 0.120381, 0.112962, 0.112962, 0.112962,
        0.107450, 0.107450, 0.107450, 0.107450, 0.100343, 0.100343,
        0.100343, 0.095126, 0.095126, 0.095126, 0.095126, 0.088276,
        0.088276, 0.088276, 0.088276, 0.081523, 0.081523, 0.081523,
        0.081523, 0.074861, 0.074861, 0.074861, 0.074861, 0.068290,
        0.068290, 0.068290, 0.068290, 0.063573, 0.063573, 0.063573,
        0.063573, 0.057219, 0.057219, 0.057219, 0.057219, 0.050985,
        0.050985, 0.050985, 0.050985, 0.050985, 0.044859, 0.044859,
        0.044859, 0.044859, 0.040571, 0.040571, 0.040571, 0.040571,
        0.036339, 0.036339, 0.036339, 0.036339, 0.032139, 0.032139,
        0.032139, 0.032139, 0.027947, 0.027947, 0.027947, 0.023739,
        0.023739, 0.023739, 0.023739, 0.019504, 0.019504, 0.019504,
        0.016976, 0.016976, 0.016976, 0.016976, 0.012639, 0.012639,
        0.012639, 0.009991, 0.009991, 0.009991, 0.009016, 0.009016,
        0.009016, 0.006217, 0.006217, 0.005097, 0.005097, 0.005097,
        0.003909, 0.003909, 0.002340, 0.002389, 0.001068, 0.001653,
        0.000717, 0.001614, 0.000270, 0.000484, 0.001103, 0.001242,
        0.001188, 0.001011, 0.000709, 0.000301, 0.002416, 0.003251,
        0.003246, 0.004141, 0.005963, 0.008839, 0.010490, 0.016994,
        0.023659,
    ];

    public static ReadOnlySpan<short> Counts =>
    [
        4, 6, 7, 9, 10, 12, 14, 15, 17, 18, 21, 22, 23, 26, 27, 29,
        31, 32, 34, 36, 36, 38, 40, 42, 44, 44, 46, 46, 49, 52, 52, 52,
        55, 55, 58, 58, 62, 62, 62, 65, 65, 65, 69, 69, 73, 73, 73, 77,
        77, 77, 77, 82, 82, 82, 86, 86, 86, 86, 91, 91, 91, 95, 95, 95,
        95, 100, 100, 100, 100, 105, 105, 105, 105, 110, 110, 110, 110, 115, 115, 115,
        115, 119, 119, 119, 119, 124, 124, 124, 124, 129, 129, 129, 129, 129, 134, 134,
        134, 134, 138, 138, 138, 138, 142, 142, 142, 142, 146, 146, 146, 146, 150, 150,
        150, 154, 154, 154, 154, 158, 158, 158, 161, 161, 161, 161, 165, 165, 165, 168,
        168, 168, 170, 170, 170, 173, 173, 175, 175, 175, 177, 177, 177, 170, 164, 157,
        150, 143, 136, 129, 123, 115, 109, 103, 97, 89, 82, 76, 69, 62, 55, 47,
        40, 31, 21,
    ];

    public static ReadOnlySpan<short> Running =>
    [
        0, 4, 10, 17, 26, 36, 48, 62, 77, 94, 112, 133,
        155, 178, 204, 231, 260, 291, 323, 357, 393, 429, 467, 507,
        549, 593, 637, 683, 729, 778, 830, 882, 934, 989, 1044, 1102,
        1160, 1222, 1284, 1346, 1411, 1476, 1541, 1610, 1679, 1752, 1825, 1898,
        1975, 2052, 2129, 2206, 2288, 2370, 2452, 2538, 2624, 2710, 2796, 2887,
        2978, 3069, 3164, 3259, 3354, 3449, 3549, 3649, 3749, 3849, 3954, 4059,
        4164, 4269, 4379, 4489, 4599, 4709, 4824, 4939, 5054, 5169, 5288, 5407,
        5526, 5645, 5769, 5893, 6017, 6141, 6270, 6399, 6528, 6657, 6786, 6920,
        7054, 7188, 7322, 7460, 7598, 7736, 7874, 8016, 8158, 8300, 8442, 8588,
        8734, 8880, 9026, 9176, 9326, 9476, 9630, 9784, 9938, 10092, 10250, 10408,
        10566, 10727, 10888, 11049, 11210, 11375, 11540, 11705, 11873, 12041, 12209, 12379,
        12549, 12719, 12892, 13065, 13240, 13415, 13590, 13767, 13944, 14121, 14291, 14455,
        14612, 14762, 14905, 15041, 15170, 15293, 15408, 15517, 15620, 15717, 15806, 15888,
        15964, 16033, 16095, 16150, 16197, 16237, 16268,
    ];
}
