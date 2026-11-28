if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  message(FATAL_ERROR "cmake must be invoked with the top level directory")
endif()

# 被控端可执行文件：品牌名统一为 TuPigVNCServer.exe。
# 上游叫 winvnc4，但那是 TigerVNC 的名字，用户不该在安装目录里看到别人的品牌。
add_executable(TuPigVNCServer WIN32
  ControlPanel.cxx
  ManagedListener.cxx
  QueryConnectDialog.cxx
  STrayIcon.cxx
  VNCServerService.cxx
  VNCServerWin32.cxx
  winvnc.cxx
  winvnc.rc)

# 输出名显式写死：CMake 在部分生成器下会给目标名加后缀，
# 装出来的文件名必须和 SharingService 里的常量完全一致，
# 否则 TuPigVNC 找不到被控端，共享功能直接不可用。
set_target_properties(TuPigVNCServer PROPERTIES OUTPUT_NAME "TuPigVNCServer")

target_include_directories(TuPigVNCServer PUBLIC ${CMAKE_BINARY_DIR}/src/platform/windows)
target_include_directories(TuPigVNCServer PUBLIC ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(TuPigVNCServer PRIVATE rfbserver rfb rfb_win32 network rdr)
target_link_libraries(TuPigVNCServer PRIVATE ws2_32)

install(TARGETS TuPigVNCServer
  RUNTIME DESTINATION ${CMAKE_INSTALL_FULL_BINDIR}
)
