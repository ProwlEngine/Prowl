# 64 bit ARM Linux.
set(PV_RID linux-arm64)
set(PV_VPX_TARGET arm64-linux-gcc)
set(PV_PROCESSOR aarch64)
set(PV_COMPILER_PREFIX aarch64-linux-gnu-)
include("${CMAKE_CURRENT_LIST_DIR}/shared/linux.cmake")
