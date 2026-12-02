if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  message(FATAL_ERROR "cmake must be invoked with the top level directory")
endif()

include(GoogleTest)

# Google Test requires a new C++ standard
if(MSVC)
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} /std:c++17")
else()
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -std=gnu++17")
endif()

enable_testing()

include_directories(${CMAKE_SOURCE_DIR}/src/vncviewer)

add_executable(configargs configargs.cxx)
target_link_libraries(configargs PRIVATE rfb GTest::gtest_main)
gtest_discover_tests(configargs)

add_executable(conv conv.cxx)
target_link_libraries(conv PRIVATE rfb GTest::gtest_main)
gtest_discover_tests(conv)

add_executable(convertlf convertlf.cxx)
target_link_libraries(convertlf PRIVATE core GTest::gtest_main)
gtest_discover_tests(convertlf)

add_executable(clientscuttext clientscuttext.cxx)
target_link_libraries(clientscuttext PRIVATE core GTest::gtest_main)
gtest_discover_tests(clientscuttext)

add_executable(gesturehandler gesturehandler.cxx ${CMAKE_SOURCE_DIR}/src/vncviewer/GestureHandler.cxx)
target_link_libraries(gesturehandler PRIVATE core GTest::gtest_main)
gtest_discover_tests(gesturehandler)

add_executable(hostport hostport.cxx)
target_link_libraries(hostport PRIVATE network GTest::gtest_main)
gtest_discover_tests(hostport)

add_executable(parameters parameters.cxx)
target_link_libraries(parameters PRIVATE core GTest::gtest_main)
gtest_discover_tests(parameters)

add_executable(pixelformat pixelformat.cxx)
target_link_libraries(pixelformat PRIVATE rfb GTest::gtest_main)
gtest_discover_tests(pixelformat)

add_executable(shortcuthandler shortcuthandler.cxx ${CMAKE_SOURCE_DIR}/src/vncviewer/ShortcutHandler.cxx)
target_link_libraries(shortcuthandler PRIVATE core GTest::gtest_main)
gtest_discover_tests(shortcuthandler)

add_executable(unicode unicode.cxx)
target_link_libraries(unicode PRIVATE core GTest::gtest_main)
gtest_discover_tests(unicode)

add_executable(emulatemb emulatemb.cxx ${CMAKE_SOURCE_DIR}/src/vncviewer/EmulateMB.cxx)
target_link_libraries(emulatemb PRIVATE core GTest::gtest_main)
gtest_discover_tests(emulatemb)

# 被控端界面汉化：直接读 TuPigVNCServer.exe 的字节，
# 断言中文按正确编码进了二进制、没有英文残留、品牌一致。
# 依赖服务端目标，否则首次构建时文件还不存在。
if(BUILD_WINVNC AND WIN32)
  add_executable(serverresources serverresources.cxx)
  target_link_libraries(serverresources PRIVATE GTest::gtest_main)
  add_dependencies(serverresources TuPigVNCServer TuPigVNC.Core)
  target_compile_definitions(serverresources PRIVATE
    TUPIGVNC_SERVER_EXE="$<TARGET_FILE:TuPigVNCServer>"
    TUPIGVNC_CORE_DLL="$<TARGET_FILE:TuPigVNC.Core>")
  gtest_discover_tests(serverresources)
endif()

if(ENABLE_H264)
  add_executable(h264decoder h264decoder.cxx)
  target_link_libraries(h264decoder PRIVATE rfbclient GTest::gtest_main)
  gtest_discover_tests(h264decoder)
endif()
