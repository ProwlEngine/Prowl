/* The implementation of minivorbis, which is libogg and libvorbis in one header. */
#define OV_EXCLUDE_STATIC_CALLBACKS
#define OGG_IMPL
#define VORBIS_IMPL
#include "minivorbis.h"
