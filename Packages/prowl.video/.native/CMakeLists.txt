# Builds prowlvideo, and libvpx, libwebm, opus and minivorbis into it. From this folder, for the platform it is for:
#
#   cmake --workflow --preset win-x64
#
# CMakePresets.json lists the platforms, each with a file in platforms/. The library goes to
# ../Plugins/runtimes/<platform>/native. ../.build/README.md says what has to be installed.
cmake_minimum_required(VERSION 3.25)
project(prowlvideo LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)

if(NOT DEFINED PV_RID)
  message(FATAL_ERROR "Pick a platform, as in: cmake --workflow --preset win-x64")
endif()

# Beside the engine's repository unless told otherwise, by the environment variable DEPS or by -DDEPS_DIR.
if(NOT DEPS_DIR)
  set(DEPS_DIR "$ENV{DEPS}")
endif()
if(NOT DEPS_DIR)
  set(DEPS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../../..")
endif()
get_filename_component(DEPS_DIR "${DEPS_DIR}" ABSOLUTE)
foreach(file libvpx/vpx/vpx_decoder.h libwebm/mkvparser/mkvparser.cc opus/CMakeLists.txt minivorbis/minivorbis.h)
  if(NOT EXISTS "${DEPS_DIR}/${file}")
    message(FATAL_ERROR "${DEPS_DIR} has no ${file}. Set DEPS to the folder holding libvpx, libwebm, opus and minivorbis.")
  endif()
endforeach()

# The headers of older Windows SDKs do not compile with the preprocessor that C11, which libvpx and opus ask for, turns on.
if(MSVC AND CMAKE_VS_WINDOWS_TARGET_PLATFORM_VERSION VERSION_LESS 10.0.19041)
  set(PV_OLD_SDK_OPTION /Zc:preprocessor-)
  add_compile_options(${PV_OLD_SDK_OPTION})
endif()

include(libvpx.cmake)
add_subdirectory("${DEPS_DIR}/opus" opus EXCLUDE_FROM_ALL)

# Its assertions name their files, which should not say where on somebody's computer they were.
if(MSVC)
  file(TO_NATIVE_PATH "${DEPS_DIR}/" trimmed)
  target_compile_options(opus PRIVATE "/d1trimfile:${trimmed}")
else()
  target_compile_options(opus PRIVATE "-fmacro-prefix-map=${DEPS_DIR}/=")
endif()

add_library(prowlvideo SHARED prowlvideo.cpp vorbis.c "${DEPS_DIR}/libwebm/mkvparser/mkvparser.cc")
target_include_directories(prowlvideo PRIVATE "${DEPS_DIR}/libwebm" "${DEPS_DIR}/minivorbis")
target_link_libraries(prowlvideo PRIVATE vpx opus)

# Only prowlvideo.cpp is ours to keep free of warnings.
if(MSVC)
  target_compile_definitions(prowlvideo PRIVATE _CRT_SECURE_NO_WARNINGS _USE_MATH_DEFINES)
  target_compile_options(prowlvideo PRIVATE /utf-8 /EHsc)
  set_source_files_properties(prowlvideo.cpp PROPERTIES COMPILE_OPTIONS "/W4")
  set_source_files_properties(vorbis.c PROPERTIES COMPILE_OPTIONS "/w")
else()
  set_source_files_properties(prowlvideo.cpp PROPERTIES COMPILE_OPTIONS "-Wall;-Wextra")
  set_source_files_properties(vorbis.c PROPERTIES COMPILE_OPTIONS "-w")
  if(APPLE)
    target_link_options(prowlvideo PRIVATE -Wl,-dead_strip -Wl,-x)
  else()
    # The C++ runtime is linked in, and nothing but the pv_ functions let out.
    target_link_options(prowlvideo PRIVATE -static-libstdc++ -Wl,--exclude-libs,ALL -Wl,--gc-sections -s)
    target_link_libraries(prowlvideo PRIVATE pthread m)
  endif()
endif()

install(TARGETS prowlvideo RUNTIME DESTINATION . LIBRARY DESTINATION .)
