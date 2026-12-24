if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  message(FATAL_ERROR "cmake must be invoked with the top level directory")
endif()

add_library(core STATIC
  certpaths.cxx
  Configuration.cxx
  Exception.cxx
  LogDirMigration.cxx
  Logger.cxx
  Logger_fanout.cxx
  Logger_file.cxx
  Logger_stdio.cxx
  LogWriter.cxx
  Region.cxx
  Timer.cxx
  UpdateChecker.cxx
  string.cxx
  time.cxx
  xdgdirs.cxx)

if(WIN32)
  target_sources(core PRIVATE UpdateCheckerWin32.cxx PlatformWin32.cxx)
else()
  target_sources(core PRIVATE UpdateCheckerUnix.cxx PlatformUnix.cxx)
endif()

target_include_directories(core PUBLIC ${CMAKE_SOURCE_DIR}/src/common)
target_include_directories(core SYSTEM PUBLIC ${PIXMAN_INCLUDE_DIRS})
target_link_libraries(core PRIVATE ${PIXMAN_LIBRARIES})

if(UNIX)
  target_sources(core PRIVATE Logger_syslog.cxx)
endif()

if(WIN32)
  target_link_libraries(core PRIVATE ws2_32 winhttp bcrypt)
elseif(APPLE)
  target_link_libraries(core PRIVATE "-framework Carbon")
endif()

if(UNIX)
  target_sources(core PRIVATE Logger_syslog.cxx)
endif()

if(UNIX)
  libtool_create_control_file(core)
endif()
