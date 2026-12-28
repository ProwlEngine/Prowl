# 32 bit ARM Linux.
set(PV_RID linux-arm)
set(PV_VPX_TARGET armv7-linux-gcc)
set(PV_VPX_OPTIONS --disable-neon-asm)
set(PV_PROCESSOR armv7)
set(PV_COMPILER_PREFIX arm-linux-gnueabihf-)
include("${CMAKE_CURRENT_LIST_DIR}/shared/linux.cmake")
