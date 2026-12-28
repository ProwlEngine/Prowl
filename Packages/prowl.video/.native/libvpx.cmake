# Builds libvpx as the target vpx. It has no CMake files, so its own configure script and makefiles are run, which need
# a Unix shell, make, perl and for Intel processors nasm or yasm. On Windows the shell and make are MSYS2's.
include(ExternalProject)
include(ProcessorCount)
ProcessorCount(jobs)
if(jobs EQUAL 0)
  set(jobs 4)
endif()

set(source "${DEPS_DIR}/libvpx")
set(binary "${CMAKE_CURRENT_BINARY_DIR}/libvpx")
set(target ${PV_VPX_TARGET})
set(environment)

if(WIN32)
  # Not whichever bash is on the PATH, which may be Git's, that has no make, or WSL's.
  set(MSYS2_DIR "C:/msys64" CACHE PATH "Where MSYS2 is installed")
  find_program(PV_BASH bash PATHS "${MSYS2_DIR}/usr/bin" NO_DEFAULT_PATH)
  find_program(PV_MAKE make PATHS "${MSYS2_DIR}/usr/bin" NO_DEFAULT_PATH)
  find_program(PV_PERL perl HINTS "${MSYS2_DIR}/usr/bin" PATHS "$ENV{ProgramFiles}/Git/usr/bin")
else()
  find_program(PV_BASH bash)
  find_program(PV_MAKE NAMES gmake make)
  find_program(PV_PERL perl)
endif()
if(NOT PV_BASH OR NOT PV_MAKE)
  message(FATAL_ERROR "libvpx needs bash and make. On Windows install MSYS2 from https://www.msys2.org, run 'pacman -S make diffutils' in it, and set MSYS2_DIR if it is not in C:/msys64.")
endif()
if(NOT PV_PERL)
  message(FATAL_ERROR "libvpx needs perl. On Windows Git comes with one, or run 'pacman -S perl' in MSYS2.")
endif()

set(tools ${PV_BASH} ${PV_PERL})
if(target MATCHES "^x86")
  find_program(PV_ASSEMBLER NAMES nasm yasm PATHS "$ENV{ProgramFiles}/NASM" "$ENV{LOCALAPPDATA}/bin/NASM" "${MSYS2_DIR}/ucrt64/bin")
  if(NOT PV_ASSEMBLER)
    message(FATAL_ERROR "libvpx needs nasm or yasm for Intel processors. On Windows run 'winget install NASM.NASM', or set PV_ASSEMBLER to one.")
  endif()
  list(APPEND tools ${PV_ASSEMBLER})
endif()

# The shell's own folder has to come first, as Git's programs crash when mixed with MSYS2's.
list(REVERSE tools)
foreach(tool ${tools})
  get_filename_component(folder "${tool}" DIRECTORY)
  file(TO_NATIVE_PATH "${folder}" folder)
  list(APPEND environment --modify "PATH=path_list_prepend:${folder}")
endforeach()

if(MSVC)
  # Such as 17 for Visual Studio 2022. libvpx names its targets after it.
  if(NOT CMAKE_GENERATOR MATCHES "^Visual Studio ([0-9]+)")
    message(FATAL_ERROR "Use a Visual Studio generator, which libvpx is built with too.")
  endif()
  string(REPLACE "@VS@" "${CMAKE_MATCH_1}" target "${target}")
  # Its makefiles take the colon of a drive for one of their own.
  string(REGEX REPLACE "^([A-Za-z]):" "/\\1" source "${source}")
  set(library "${binary}/${PV_VPX_PLATFORM}/Release/vpxmt.lib")
  set(build ${CMAKE_COMMAND} -E env ${environment} "${PV_MAKE}" NO_LAUNCH_DEVENV=1
    # The compiler adds what _CL_ holds to its options.
    COMMAND ${CMAKE_COMMAND} -E env "_CL_=${PV_OLD_SDK_OPTION}" "${CMAKE_VS_MSBUILD_COMMAND}" vpx.vcxproj -m -v:minimal -p:Configuration=Release -p:Platform=${PV_VPX_PLATFORM} -p:MultiProcessorCompilation=true)
else()
  set(library "${binary}/libvpx.a")
  if(APPLE)
    set(flags "-arch ${CMAKE_OSX_ARCHITECTURES} -mmacosx-version-min=${CMAKE_OSX_DEPLOYMENT_TARGET}")
    list(APPEND environment "CC=clang ${flags}" "CXX=clang++ ${flags}")
  else()
    # CMake pays no attention to AR, which has to match when CC is Zig.
    set(ar "${CMAKE_AR}")
    if(DEFINED ENV{AR})
      set(ar "$ENV{AR}")
    endif()
    list(APPEND environment "CC=${CMAKE_C_COMPILER}" "CXX=${CMAKE_CXX_COMPILER}" "LD=${CMAKE_C_COMPILER}" "AR=${ar}")
  endif()
  set(build ${CMAKE_COMMAND} -E env ${environment} "${PV_MAKE}" -j${jobs} libvpx.a)
endif()

# Decoders only. The size limit stops a corrupt header from asking for gigabytes.
ExternalProject_Add(libvpx_build
  SOURCE_DIR "${DEPS_DIR}/libvpx"
  BINARY_DIR "${binary}"
  DOWNLOAD_COMMAND ""
  UPDATE_COMMAND ""
  CONFIGURE_COMMAND ${CMAKE_COMMAND} -E env ${environment} "${PV_BASH}" "${source}/configure" --target=${target}
    --disable-examples --disable-tools --disable-docs --disable-unit-tests --disable-install-bins
    --disable-vp8-encoder --disable-vp9-encoder --disable-webm-io --disable-libyuv
    --disable-dependency-tracking --enable-pic --enable-static --disable-shared --enable-runtime-cpu-detect
    --size-limit=8192x8192 ${PV_VPX_OPTIONS}
  BUILD_COMMAND ${build}
  INSTALL_COMMAND ""
  BUILD_BYPRODUCTS "${library}"
  USES_TERMINAL_CONFIGURE TRUE
  USES_TERMINAL_BUILD TRUE)

add_library(vpx STATIC IMPORTED)
set_target_properties(vpx PROPERTIES IMPORTED_LOCATION "${library}" INTERFACE_INCLUDE_DIRECTORIES "${DEPS_DIR}/libvpx")
add_dependencies(vpx libvpx_build)
