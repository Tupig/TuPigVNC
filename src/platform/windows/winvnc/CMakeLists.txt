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

# manifest 是 RC 的附属文件，ninja/MSBuild 只跟踪 .rc 本身，
# 改了 manifest 内容不会触发重编——增量构建会留下旧品牌名。
# 显式声明依赖，保证改了清单文件就重编资源。
set_source_files_properties(winvnc.rc PROPERTIES
  OBJECT_DEPENDS
  "${CMAKE_CURRENT_SOURCE_DIR}/TuPigVNCServer.exe.manifest;${CMAKE_CURRENT_SOURCE_DIR}/TuPigVNCServer.exe.manifest64")

# 只有被控端需要「窄字符串按 GBK 编码」。
#
# 为什么：它的界面文字最终交给 Win32 的 A 版 API（ListView_InsertColumn、
# SetWindowTextA 等），这些 API 把 char* 当系统 ANSI 代码页解释，
# 简体中文 Windows 就是 GBK（CP936）。如果窄字符串是 UTF-8，
# 中文界面会显示成「鎺у埗闈㈡澘」这种乱码，而且编译期完全看不出来。
#
# 为什么不能全局设：TuPigVNC.Core 把中文错误信息通过 LPUTF8Str
# 传给 C#，全局设 GBK 会让那些信息变成乱码。所以只在本目标开。
#
# 两个编译器的写法不同：
#   · MinGW 用 -fexec-charset=GBK
#   · MSVC 的 /utf-8 等价于 source+execution 都用 UTF-8（错），
#     必须拆开，用 /execution-charset:.936（点+代码页是 MSVC 的语法）
if(MSVC)
  target_compile_options(TuPigVNCServer PRIVATE /execution-charset:.936)
else()
  target_compile_options(TuPigVNCServer PRIVATE -fexec-charset=GBK)
endif()

target_include_directories(TuPigVNCServer PUBLIC ${CMAKE_BINARY_DIR}/src/platform/windows)
target_include_directories(TuPigVNCServer PUBLIC ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(TuPigVNCServer PRIVATE rfbserver rfb rfb_win32 network rdr)
target_link_libraries(TuPigVNCServer PRIVATE ws2_32)

install(TARGETS TuPigVNCServer
  RUNTIME DESTINATION ${CMAKE_INSTALL_FULL_BINDIR}
)
