// The PBR material axes as booleans, whether a pass declares one as a constant axis, as a define or not at all, and the
// switches made from them. Library code tests every one with if, so a constant axis compiles once for all its values.
// PBR_HAS_<AXIS> is defined where the pass declares the axis, or asks for the lobe's inputs, so the shader has the
// lobe's properties to read.
#pragma once

#if defined(GRAPHITE_CONSTANT_PBR_THIN_WALLED)
    #define PBR_HAS_THIN_WALLED
#elif defined(PBR_THIN_WALLED)
    #define PBR_HAS_THIN_WALLED
    #undef PBR_THIN_WALLED
    #define PBR_THIN_WALLED true
#else
    #define PBR_THIN_WALLED false
#endif

#if defined(GRAPHITE_CONSTANT_PBR_TRANSMISSION)
    #define PBR_HAS_TRANSMISSION
#elif defined(PBR_TRANSMISSION)
    #define PBR_HAS_TRANSMISSION
    #undef PBR_TRANSMISSION
    #define PBR_TRANSMISSION true
#else
    #define PBR_TRANSMISSION false
#endif

#if defined(GRAPHITE_CONSTANT_PBR_SUBSURFACE) || defined(PBR_SUBSURFACE_INPUTS)
    #define PBR_HAS_SUBSURFACE
#endif
#if !defined(GRAPHITE_CONSTANT_PBR_SUBSURFACE) && defined(PBR_SUBSURFACE)
    #define PBR_HAS_SUBSURFACE
    #undef PBR_SUBSURFACE
    #define PBR_SUBSURFACE true
#elif !defined(GRAPHITE_CONSTANT_PBR_SUBSURFACE)
    #define PBR_SUBSURFACE false
#endif

#if defined(GRAPHITE_CONSTANT_PBR_COAT) || defined(PBR_COAT_INPUTS)
    #define PBR_HAS_COAT
#endif
#if !defined(GRAPHITE_CONSTANT_PBR_COAT) && defined(PBR_COAT)
    #define PBR_HAS_COAT
    #undef PBR_COAT
    #define PBR_COAT true
#elif !defined(GRAPHITE_CONSTANT_PBR_COAT)
    #define PBR_COAT false
#endif

#if defined(GRAPHITE_CONSTANT_PBR_FUZZ) || defined(PBR_FUZZ_INPUTS)
    #define PBR_HAS_FUZZ
#endif
#if !defined(GRAPHITE_CONSTANT_PBR_FUZZ) && defined(PBR_FUZZ)
    #define PBR_HAS_FUZZ
    #undef PBR_FUZZ
    #define PBR_FUZZ true
#elif !defined(GRAPHITE_CONSTANT_PBR_FUZZ)
    #define PBR_FUZZ false
#endif

#if defined(GRAPHITE_CONSTANT_PBR_ANISOTROPY)
    #define PBR_HAS_ANISOTROPY
#elif defined(PBR_ANISOTROPY)
    #define PBR_HAS_ANISOTROPY
    #undef PBR_ANISOTROPY
    #define PBR_ANISOTROPY true
#else
    #define PBR_ANISOTROPY false
#endif

#ifdef PBR_TIER_LITE
    #define PBR_LITE true
#else
    #define PBR_LITE false
#endif

// A lobe's inputs are read while the closure has the lobe, or while a surface model lighting it itself asks with
// PBR_COAT_INPUTS, PBR_FUZZ_INPUTS or PBR_SUBSURFACE_INPUTS
#ifdef PBR_COAT_INPUTS
    #define PBR_READS_COAT true
#else
    #define PBR_READS_COAT PBR_COAT
#endif
#ifdef PBR_FUZZ_INPUTS
    #define PBR_READS_FUZZ true
#else
    #define PBR_READS_FUZZ PBR_FUZZ
#endif
#ifdef PBR_SUBSURFACE_INPUTS
    #define PBR_READS_SUBSURFACE true
#else
    #define PBR_READS_SUBSURFACE PBR_SUBSURFACE
#endif

#define PBR_TRANSMITS (PBR_THIN_WALLED || PBR_TRANSMISSION)
#define PBR_SHEET (PBR_SUBSURFACE && PBR_THIN_WALLED)
#define PBR_WRAP (PBR_SUBSURFACE && !PBR_THIN_WALLED)

// LITE lights the coat and fuzz lobes from the surroundings only and has no anisotropy
#define PBR_DIRECT_COAT (PBR_COAT && !PBR_LITE)
#define PBR_DIRECT_FUZZ (PBR_FUZZ && !PBR_LITE)
#define PBR_ANISOTROPIC (PBR_ANISOTROPY && !PBR_LITE)
