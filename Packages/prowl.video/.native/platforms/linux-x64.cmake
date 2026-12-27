# 64 bit Intel and AMD Linux.
set(PV_RID linux-x64)
set(PV_VPX_TARGET x86_64-linux-gcc)
set(PV_PROCESSOR x86_64)
set(PV_COMPILER_PREFIX x86_64-linux-gnu-)
include("${CMAKE_CURRENT_LIST_DIR}/shared/linux.cmake")
