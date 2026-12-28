# The C runtime is linked in, so players don't need the Visual C++ redistributable.
set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
set(OPUS_STATIC_RUNTIME ON)
set(PV_VPX_OPTIONS --enable-static-msvcrt)
