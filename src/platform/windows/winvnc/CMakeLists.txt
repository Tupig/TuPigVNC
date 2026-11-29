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

# manifest 改动的增量构建：让 .rc 自己 include 一个依赖声明头。
#
# 为什么绕这么一圈：manifest 是 RC 的附属文件，构建系统不会因为
# 它变了就重编 .rc，增量构建会留下旧品牌名（实测：改了
# name="TuPigVNC.Server" 后 ninja 报 "no work to do"）。
#
# 为什么不用 OBJECT_DEPENDS：官方文档说 Visual Studio 生成器和
# Xcode「cannot implement such compilation dependencies」。CI 正是
# 用 MSVC/VS 生成器，那条属性在 CI 上完全无效。
#
# 完整链路：
#   改 manifest → CMAKE_CONFIGURE_DEPENDS 触发重配
#   → 重新算内容哈希 → 生成的头文件变了
#   → RC 的 #include 依赖发现头文件更新 → 重编资源
# 两种生成器（Ninja / VS）都走这条链路。
set(_manifest_files
  "${CMAKE_CURRENT_SOURCE_DIR}/TuPigVNCServer.exe.manifest"
  "${CMAKE_CURRENT_SOURCE_DIR}/TuPigVNCServer.exe.manifest64")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS ${_manifest_files})

# 把两个 manifest 的内容各算一个哈希，写进生成的头文件。
# 只要 manifest 改了，哈希就变，头文件就变，RC 就重编。
set(_manifest_digest "")
foreach(_m IN LISTS _manifest_files)
  file(READ "${_m}" _content)
  string(SHA256 _hash "${_content}")
  string(APPEND _manifest_digest "${_hash};")
endforeach()
configure_file(
  "${CMAKE_CURRENT_SOURCE_DIR}/manifest-deps.h.in"
  "${CMAKE_CURRENT_BINARY_DIR}/manifest-deps.h"
  @ONLY)
unset(_manifest_digest)
unset(_manifest_files)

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
# manifest-deps.h 生成在构建目录，windres 要能找到它。
target_include_directories(TuPigVNCServer PUBLIC ${CMAKE_CURRENT_BINARY_DIR})
target_link_libraries(TuPigVNCServer PRIVATE rfbserver rfb rfb_win32 network rdr)
target_link_libraries(TuPigVNCServer PRIVATE ws2_32)

install(TARGETS TuPigVNCServer
  RUNTIME DESTINATION ${CMAKE_INSTALL_FULL_BINDIR}
)
