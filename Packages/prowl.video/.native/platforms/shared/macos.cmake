# Either kind of Mac builds for both, so the processor is named, or opus would take its code for the building Mac's.
set(CMAKE_SYSTEM_NAME Darwin)
set(CMAKE_SYSTEM_PROCESSOR ${PV_PROCESSOR})
set(CMAKE_OSX_ARCHITECTURES ${PV_ARCHITECTURE})
set(CMAKE_OSX_DEPLOYMENT_TARGET 13.0)
