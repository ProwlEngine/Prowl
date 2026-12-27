# Apple silicon Macs. Any Mac can build it.
set(PV_RID osx-arm64)
set(PV_VPX_TARGET arm64-darwin22-gcc)
set(PV_ARCHITECTURE arm64)
set(PV_PROCESSOR aarch64)
include("${CMAKE_CURRENT_LIST_DIR}/shared/macos.cmake")
