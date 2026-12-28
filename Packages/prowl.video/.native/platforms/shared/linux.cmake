# Uses the compilers CC and CXX name, which CI points at Zig to target an old glibc. Without them, another processor's
# are looked for under the names distributions give them.
cmake_host_system_information(RESULT host_processor QUERY OS_PLATFORM)
if(host_processor MATCHES "^armv7")
  set(host_processor armv7)
endif()

if(NOT host_processor STREQUAL PV_PROCESSOR)
  set(CMAKE_SYSTEM_NAME Linux)
  set(CMAKE_SYSTEM_PROCESSOR ${PV_PROCESSOR})
  if(NOT DEFINED ENV{CC})
    set(CMAKE_C_COMPILER ${PV_COMPILER_PREFIX}gcc)
  endif()
  if(NOT DEFINED ENV{CXX})
    set(CMAKE_CXX_COMPILER ${PV_COMPILER_PREFIX}g++)
  endif()
endif()
