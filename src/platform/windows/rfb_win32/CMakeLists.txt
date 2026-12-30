if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  message(FATAL_ERROR "cmake must be invoked with the top level directory")
endif()

add_library(rfb_win32 STATIC
  AboutDialog.cxx
  Clipboard.cxx
  CurrentUser.cxx
  DeviceContext.cxx
  DeviceFrameBuffer.cxx
  Dialog.cxx
  DIBSectionBuffer.cxx
  EventManager.cxx
  LaunchProcess.cxx
  ListViewControl.cxx
  MonitorInfo.cxx
  MsgWindow.cxx
  RegConfig.cxx
  Registry.cxx
  SecurityPage.cxx
  SDisplayCorePolling.cxx
  SDisplayCoreWMHooks.cxx
  SDisplay.cxx
  Security.cxx
  Service.cxx
  SInput.cxx
  SocketManager.cxx
  TsSessions.cxx
  Win32Util.cxx
  WMCursor.cxx
  WMHooks.cxx
  WMNotifier.cxx
  WMPoller.cxx
  WMShatter.cxx
  WMWindowCopyRect.cxx)

if(BUILD_WINVNC)
  # 原来这里还拼了一个 ${RFB_WIN32_SOURCES}，但该变量全仓库从未定义，
  # 展开为空 —— 删掉不改变任何构建结果，只是去掉一个误导性的空引用。
  target_sources(rfb_win32 PRIVATE CleanDesktop.cxx)
endif()

target_include_directories(rfb_win32 PUBLIC ${CMAKE_SOURCE_DIR}/src/platform/windows)

target_link_libraries(rfb_win32 PRIVATE rfbserver rfb network rdr core)
target_link_libraries(rfb_win32 PRIVATE user32.lib comctl32.lib wtsapi32.lib version.lib)
