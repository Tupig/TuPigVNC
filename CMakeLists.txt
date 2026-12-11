#
# Setup
#

# 3.21 起 CMP0091 默认 NEW，CMAKE_MSVC_RUNTIME_LIBRARY 才会生效。
# 更早的版本会忽略该变量，导致静态构建仍链接动态 CRT。
cmake_minimum_required(VERSION 3.21)

# Internal cmake modules
set(CMAKE_MODULE_PATH ${CMAKE_SOURCE_DIR}/build-support/cmake/Modules)

include(CheckIncludeFiles)
include(CheckFunctionExists)
include(CheckLibraryExists)
include(CheckVariableExists)
include(CheckTypeSize)
include(CheckCSourceCompiles)
include(CheckCXXSourceCompiles)
include(CheckCXXCompilerFlag)
include(CheckCSourceRuns)

include(CMakeMacroLibtoolFile)

project(TuPigVNC)

# TuPigVNC 仅支持 64 位构建，32 位直接拒绝
if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "TuPigVNC 仅支持 64 位构建（当前 CMAKE_SIZEOF_VOID_P=${CMAKE_SIZEOF_VOID_P}）。")
endif()

# 版本号采用语义化版本（SemVer）：MAJOR.MINOR.PATCH[-PRERELEASE]
#   0.x.y  —— 初始开发阶段，API 与功能可能随时变化
#   1.0.0  —— 首个稳定版本
#   PATCH   —— 仅修复缺陷（如 0.0.2）
#   MINOR   —— 新增向后兼容的功能（如 0.1.0）
#   MAJOR   —— 不兼容的变更（如 1.0.0）
# 版本号仅在此处维护，其余位置统一引用 ${VERSION}。
set(VERSION 1.1.22)

# The RC version must always be four comma-separated numbers
string(REPLACE . , RCVERSION "${VERSION}.0")

# Installation paths
include(GNUInstallDirs)
set(CMAKE_INSTALL_UNITDIR "lib/systemd/system" CACHE PATH "systemd unit files (lib/systemd/system)")
if(IS_ABSOLUTE "${CMAKE_INSTALL_UNITDIR}")
  set(CMAKE_INSTALL_FULL_UNITDIR "${CMAKE_INSTALL_UNITDIR}")
else()
  set(CMAKE_INSTALL_FULL_UNITDIR "${CMAKE_INSTALL_PREFIX}/${CMAKE_INSTALL_UNITDIR}")
endif()

option(INSTALL_SYSTEMD_UNITS "Install TuPigVNC systemd units" ON)

# 源码与执行字符集：两个编译器都必须**显式**指定，不能靠默认值。
#
# 为什么必须显式：
#   · MSVC 默认 source 和 execution 都用「当前用户代码页」
#     （中文 Windows 是 CP936/GBK，英文 Windows 是 CP1252）。
#     源文件是 UTF-8，不声明就按 GBK 读，中文直接乱码或报 C4819。
#     更麻烦的是 execution 默认也是 GBK，编出来的窄字符串
#     在英文机器上是 '?'、在中文机器上是 GBK——同一份源码
#     在不同 CI 机器上产出不同字节，问题极难复现。
#   · MinGW 默认 source 是 UTF-8 但 execution 也是 UTF-8，
#     同样不能依赖。
#
# 所以：全局统一设成 UTF-8（source + execution）。
#   · 源文件是 UTF-8 ✓
#   · TuPigVNC.Core 的中文错误信息通过 LPUTF8Str 传给 C#，要 UTF-8 ✓
#
# 唯一的例外是被控端 TuPigVNCServer：它的界面文字走 Win32 的 A 版 API
# （ListView_InsertColumn、SetWindowTextA），那些 API 按系统 ANSI 页
# 解释 char*，必须是 GBK。它在自己的 CMakeLists 里覆盖（见该文件）。
if(MSVC)
  include_directories(BEFORE SYSTEM ${CMAKE_SOURCE_DIR}/src/contrib/msvc/include)
  add_compile_options(/FI msvc_compat.h)
  add_compile_options(/source-charset:utf-8 /execution-charset:utf-8)
else()
  add_compile_options(-finput-charset=UTF-8 -fexec-charset=UTF-8)
endif()

if(NOT BUILD_TIMESTAMP)
  STRING(TIMESTAMP BUILD_TIMESTAMP "%Y-%m-%d %H:%M" UTC)
endif()

# Default to optimised builds instead of debug ones. Our code has no bugs ;)
# (CMake makes it fairly easy to toggle this back to Debug if needed)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release)
endif()

message(STATUS "CMAKE_BUILD_TYPE = ${CMAKE_BUILD_TYPE}")

message(STATUS "VERSION = ${VERSION}")
message(STATUS "BUILD_TIMESTAMP = ${BUILD_TIMESTAMP}")

# We want to keep our asserts even in release builds so remove NDEBUG
add_definitions(-UNDEBUG)

# But extra debug checks are still gated by this custom define
if(CMAKE_BUILD_TYPE STREQUAL "Debug")
  add_definitions(-D_DEBUG)
endif()

# Enable debug friendly optimizations for debug builds
if(NOT MSVC)
  set(CMAKE_C_FLAGS_DEBUG "${CMAKE_C_FLAGS_DEBUG} -Og")
  set(CMAKE_CXX_FLAGS_DEBUG "${CMAKE_CXX_FLAGS_DEBUG} -Og")
endif()

# Make sure we get a sane C and C++ version
if(MSVC)
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} /std:c17")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} /std:c++20")

  # 并行编译：单个项目内的源文件同时编译。
  #
  # MSBuild 的 --parallel 只在**项目**之间并行，一个项目内的 200+ 个
  # .cxx 仍是串行——259 个源文件的 Core 编译实测要 170+ 秒，其中绝大部分
  # 时间是单个 cl.exe 挨个处理文件。开 /MP 让 cl 自己起多进程，
  # 12 核机器上能明显缩短。
  #
  # 用 ProcessorCount 而不是写死数字：CI 跑在 GitHub 的 4 核 runner 上，
  # 写死 12 会让它开 12 个进程互相抢 CPU 反而更慢。
  #
  # 可选处理：/MP 与 /Gm（最小重编）互斥，本项目没开 /Gm，不冲突。
  if(NOT CMAKE_CXX_FLAGS MATCHES "/MP")
    include(ProcessorCount)
    ProcessorCount(_proc_count)
    set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} /MP${_proc_count}")
    set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} /MP${_proc_count}")
    message(STATUS "并行编译：/MP${_proc_count}")
  endif()

  # 性能：Release 构建启用链接时代码生成（LTO）
  #
  # 注意：/GL 会让编译阶段产出中间表示、把优化推迟到链接期，本身是
  # 串行的，会吃掉一部分 /MP 的收益。要极限提速可以 -DENABLE_LTO=OFF，
  # 代价是运行时性能略降（本项目实测差异在个位数百分比）。
  option(ENABLE_LTO "Enable link-time code generation (slower builds, faster runtime)" ON)
  if(CMAKE_BUILD_TYPE STREQUAL "Release" AND ENABLE_LTO)
    set(CMAKE_C_FLAGS_RELEASE "${CMAKE_C_FLAGS_RELEASE} /GL")
    set(CMAKE_CXX_FLAGS_RELEASE "${CMAKE_CXX_FLAGS_RELEASE} /GL")
    set(CMAKE_EXE_LINKER_FLAGS_RELEASE "${CMAKE_EXE_LINKER_FLAGS_RELEASE} /LTCG")
    set(CMAKE_SHARED_LINKER_FLAGS_RELEASE "${CMAKE_SHARED_LINKER_FLAGS_RELEASE} /LTCG")
  endif()

  # 可选的 AVX2 指令集（需较新 CPU；默认关闭以保持兼容性）
  option(ENABLE_AVX2 "Build with AVX2 support (requires modern CPU)" OFF)
  if(ENABLE_AVX2)
    set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} /arch:AVX2")
    set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} /arch:AVX2")
    message(STATUS "AVX2 support enabled")
  endif()
else()
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -std=gnu17")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -std=gnu++20")
endif()

# Tell the compiler to be stringent
if(MSVC)
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} /W3")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} /W3")
else()
  add_compile_definitions(_FORTIFY_SOURCE=2)
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -Wall -Wextra -Wformat=2 -Wvla")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -Wall -Wextra -Wformat=2 -Wvla")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -Wzero-as-null-pointer-constant")
  check_cxx_compiler_flag("-Woverloaded-virtual=2" HAVE_WOVERLOADED_VIRTUAL)
  if(HAVE_WOVERLOADED_VIRTUAL)
    set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -Woverloaded-virtual=2")
  endif()
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -Wsuggest-override")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -Wshadow")
endif()
# Make sure we catch these issues whilst developing
if(MSVC)
  set(CMAKE_C_FLAGS_DEBUG "${CMAKE_C_FLAGS_DEBUG} /WX")
  set(CMAKE_CXX_FLAGS_DEBUG "${CMAKE_CXX_FLAGS_DEBUG} /WX")
else()
  set(CMAKE_C_FLAGS_DEBUG "${CMAKE_C_FLAGS_DEBUG} -Werror")
  set(CMAKE_CXX_FLAGS_DEBUG "${CMAKE_CXX_FLAGS_DEBUG} -Werror")
endif()

option(ENABLE_ASAN "Enable address sanitizer support" OFF)
if(ENABLE_ASAN AND NOT WIN32 AND NOT APPLE)
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -fsanitize=address")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -fsanitize=address")
endif()

option(ENABLE_TSAN "Enable thread sanitizer support" OFF)
if(ENABLE_TSAN AND NOT WIN32 AND NOT APPLE AND CMAKE_SIZEOF_VOID_P MATCHES 8)
  set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -fsanitize=thread")
  set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -fsanitize=thread")
endif()

if(NOT DEFINED BUILD_WINVNC)
  set(BUILD_WINVNC 1)
endif()

# Minimum version is Windows 7
if(WIN32)
  add_definitions(-D_WIN32_WINNT=0x0601)
endif()

# Legacy macros (macOS 10.12 and older) conflict with our code
if(APPLE)
  add_definitions(-D__ASSERT_MACROS_DEFINE_VERSIONS_WITHOUT_UNDERSCORES=0)
endif()

#### Check for required and optional libraries ####

macro(trioption VAR DESC)
  set(${VAR} AUTO CACHE STRING "${DESC}")
  set_property(CACHE ${VAR} PROPERTY STRINGS AUTO ON OFF)
endmacro()

# X11 stuff. It's in a if() so that we can say REQUIRED
if(UNIX AND NOT APPLE)
  find_package(X11 COMPONENTS Xext REQUIRED)
  if(X11_Xdamage_LIB)
    set(HAVE_XDAMAGE 1)
  endif()
  if(X11_Xfixes_LIB)
    set(HAVE_XFIXES 1)
  endif()
  if(X11_Xrandr_LIB)
    set(HAVE_XRANDR 1)
  endif()
  if(X11_XTest_LIB)
    set(HAVE_XTEST 1)
  endif()
endif()

# Check for zlib
find_package(ZLIB REQUIRED)

# Check for pixman
find_package(Pixman REQUIRED)

# Check for gettext
trioption(ENABLE_NLS "Enable translation of program messages")
if(ENABLE_NLS)
  # Tools
  if(ENABLE_NLS STREQUAL "AUTO")
    find_package(Gettext)
  else()
    find_package(Gettext REQUIRED)
  endif()

  # Runtime library
  if(ENABLE_NLS STREQUAL "AUTO")
    find_package(Intl)
  else()
    find_package(Intl REQUIRED)
  endif()

  if(NOT GETTEXT_FOUND OR NOT INTL_FOUND)
    message(WARNING "Gettext NOT found.  Native Language Support disabled.")
    set(ENABLE_NLS 0)
  endif()
endif()

trioption(ENABLE_H264 "Enable H.264 RFB encoding")
if(ENABLE_H264)
  if(WIN32)
    set(HAVE_H264 1)
  else()
    if(ENABLE_H264 STREQUAL "AUTO")
      find_package(AVCodec)
      find_package(AVUtil)
      find_package(SWScale)
    else()
      find_package(AVCodec REQUIRED)
      find_package(AVUtil REQUIRED)
      find_package(SWScale REQUIRED)
    endif()
    if (AVCODEC_FOUND AND AVUTIL_FOUND AND SWSCALE_FOUND)
      set(HAVE_H264 1)
      set(HAVE_LIBAV 1)
    else()
      message(WARNING "FFMPEG support can't be found")
    endif()
  endif()
endif()

trioption(ENABLE_AUDIO "Enable audio playback in the viewer")
if(ENABLE_AUDIO)
  if(WIN32)
    # waveOut comes with the OS
    set(HAVE_AUDIO 1)
  elseif(APPLE)
    if(ENABLE_AUDIO STREQUAL "AUTO")
      message(WARNING "Audio playback is not supported on macOS")
    else()
      message(FATAL_ERROR "Audio playback is not supported on macOS")
    endif()
  else()
    if(ENABLE_AUDIO STREQUAL "AUTO")
      find_package(Pulse)
    else()
      find_package(Pulse REQUIRED)
    endif()
    if(PULSE_FOUND)
      set(HAVE_AUDIO 1)
    else()
      message(WARNING "PulseAudio NOT found. Audio playback disabled.")
    endif()
  endif()
endif()

# Check for libjpeg
find_package(JPEG REQUIRED)

# Warn if it doesn't seem to be the accelerated libjpeg that's found
set(CMAKE_REQUIRED_LIBRARIES ${JPEG_LIBRARIES})
set(CMAKE_REQUIRED_FLAGS -I${JPEG_INCLUDE_DIR})

set(JPEG_TEST_SOURCE "\n
  #include <stdio.h>\n
  #include <jpeglib.h>\n
  int main(void) {\n
    struct jpeg_compress_struct cinfo;\n
    struct jpeg_error_mgr jerr;\n
    cinfo.err=jpeg_std_error(&jerr);\n
    jpeg_create_compress(&cinfo);\n
    cinfo.input_components = 3;\n
    jpeg_set_defaults(&cinfo);\n
    cinfo.in_color_space = JCS_EXT_RGB;\n
    jpeg_default_colorspace(&cinfo);\n
    return 0;\n
  }")

if(CMAKE_CROSSCOMPILING)
  check_c_source_compiles("${JPEG_TEST_SOURCE}" FOUND_LIBJPEG_TURBO)
else()
  check_c_source_runs("${JPEG_TEST_SOURCE}" FOUND_LIBJPEG_TURBO)
endif()

set(CMAKE_REQUIRED_LIBRARIES)
set(CMAKE_REQUIRED_FLAGS)
set(CMAKE_REQUIRED_DEFINITIONS)

if(NOT FOUND_LIBJPEG_TURBO)
  message(STATUS "Warning: You are not using libjpeg-turbo. Performance will suffer.")
endif()

trioption(BUILD_VIEWER "Build TuPigVNC viewer")
if(BUILD_VIEWER)
  # Check for FLTK
  set(FLTK_SKIP_FLUID TRUE)
  set(FLTK_SKIP_OPENGL TRUE)
  set(FLTK_SKIP_FORMS TRUE)
  if(BUILD_VIEWER STREQUAL "AUTO")
    find_package(FLTK)
  else()
    find_package(FLTK REQUIRED)
  endif()

  if(NOT FLTK_FOUND)
    message(WARNING "FLTK NOT found. TuPigVNC viewer disabled.")
    set(BUILD_VIEWER 0)
  endif()

  if(UNIX AND NOT APPLE)
    # No proper handling for extra X11 libs that FLTK might need...
    if(X11_Xft_FOUND)
      # Xft headers include references to fontconfig, so we need
      # to link to that as well
      find_library(FONTCONFIG_LIB fontconfig)
      set(FLTK_LIBRARIES ${FLTK_LIBRARIES} ${X11_Xft_LIB} ${FONTCONFIG_LIB})
    endif()
    if(X11_Xinerama_FOUND)
      set(FLTK_LIBRARIES ${FLTK_LIBRARIES} ${X11_Xinerama_LIB})
    endif()
    if(X11_Xfixes_FOUND)
      set(FLTK_LIBRARIES ${FLTK_LIBRARIES} ${X11_Xfixes_LIB})
    endif()
    if(X11_Xcursor_FOUND)
      set(FLTK_LIBRARIES ${FLTK_LIBRARIES} ${X11_Xcursor_LIB})
    endif()
    if(X11_Xrender_FOUND)
      set(FLTK_LIBRARIES ${FLTK_LIBRARIES} ${X11_Xrender_LIB})
    endif()
  endif()

  if(FLTK_FOUND)
    if(NOT MSVC)
      set(CMAKE_REQUIRED_FLAGS "-Wno-error")
    endif()
    set(CMAKE_REQUIRED_INCLUDES ${FLTK_INCLUDE_DIR})
    set(CMAKE_REQUIRED_LIBRARIES ${FLTK_LIBRARIES})

    check_cxx_source_compiles("#include <FL/Fl.H>\n#if FL_MAJOR_VERSION != 1 || FL_MINOR_VERSION != 3\n#error Wrong FLTK version\n#endif\nint main(int, char**) { return 0; }" OK_FLTK_VERSION)
    if(NOT OK_FLTK_VERSION)
      message(FATAL_ERROR "Incompatible version of FLTK")
    endif()

    set(CMAKE_REQUIRED_FLAGS)
    set(CMAKE_REQUIRED_INCLUDES)
    set(CMAKE_REQUIRED_LIBRARIES)
  endif()
endif()
if(BUILD_VIEWER)
  if(UNIX AND NOT APPLE)
    if(BUILD_VIEWER STREQUAL "AUTO")
      find_package(X11 COMPONENTS Xext Xi Xkb Xrandr Xrender)
    else()
      find_package(X11 COMPONENTS Xext Xi Xkb Xrandr Xrender REQUIRED)
    endif()

    if(NOT X11_FOUND)
      message(WARNING "X11 libraries NOT found. TuPigVNC viewer disabled.")
      set(BUILD_VIEWER 0)
    endif()
  endif()
endif()

# Check for GNUTLS library
trioption(ENABLE_GNUTLS "Enable protocol encryption and advanced authentication")
if(ENABLE_GNUTLS)
  if(ENABLE_GNUTLS STREQUAL "AUTO")
    find_package(GnuTLS)
  else()
    find_package(GnuTLS REQUIRED)
  endif()
  if (GNUTLS_FOUND)
    set(HAVE_GNUTLS 1)
  endif()
endif()

trioption(ENABLE_NETTLE "Enable RSA-AES security types")
if (ENABLE_NETTLE)
  if(ENABLE_NETTLE STREQUAL "AUTO")
    find_package(Nettle)
  else()
    find_package(Nettle REQUIRED)
  endif()
  if (NETTLE_FOUND)
    set(HAVE_NETTLE 1)
  endif()
endif()

# Check for PAM library
if(UNIX AND NOT APPLE)
  trioption(ENABLE_PAM "Enable authentication using PAM")
  if(ENABLE_PAM)
    if(ENABLE_PAM STREQUAL "AUTO")
      find_package(PAM)
    else()
      find_package(PAM REQUIRED)
    endif()
    if(PAM_FOUND)
      set(HAVE_PAM 1)
    else()
      message(WARNING "PAM NOT found. vncserver and PAM authentication disabled.")
    endif()
  endif()
endif()

# Check for SELinux library
if(UNIX AND NOT APPLE)
  trioption(ENABLE_SELINUX "Enable SELinux support")
  if(ENABLE_SELINUX)
    if(ENABLE_SELINUX STREQUAL "AUTO")
      find_package(SELinux)
    else()
      find_package(SELinux REQUIRED)
    endif()
    if(SELINUX_FOUND)
      set(HAVE_SELINUX 1)
    endif()
  endif()
endif()

# check for systemd support (socket activation)
if(UNIX AND NOT APPLE)
  trioption(ENABLE_SYSTEMD "Enable systemd support")
  if(ENABLE_SYSTEMD)
    if(ENABLE_SYSTEMD STREQUAL "AUTO")
      find_package(Systemd)
    else()
      find_package(Systemd REQUIRED)
    endif()
    if (SYSTEMD_FOUND)
      set(HAVE_LIBSYSTEMD 1)
    endif()
  endif()
endif()

# check for password pwquality check support
if(UNIX AND NOT APPLE)
  trioption(ENABLE_PWQUALITY "Enable password pwquality check")
  if(ENABLE_PWQUALITY)
    if(ENABLE_PWQUALITY STREQUAL "AUTO")
      find_package(PWQuality)
    else()
      find_package(PWQuality REQUIRED)
    endif()
    if(PWQUALITY_FOUND)
      set(HAVE_PWQUALITY 1)
    endif()
  endif()
endif()

# check for libraries needed for wayland support
if(UNIX AND NOT APPLE)
  trioption(ENABLE_WAYLAND "Enable wayland support")
  if(ENABLE_WAYLAND)
    if(ENABLE_WAYLAND STREQUAL "AUTO")
      find_package(GLib)
      find_package(Gio)
      find_package(Gobject)

      # Portals specific
      find_package(PipeWire)
      find_package(Uuid)

      # wlroots specific
      find_package(WaylandClient)
      find_package(Xkbcommon)
    else()
      find_package(GLib REQUIRED)
      find_package(Gio REQUIRED)
      find_package(Gobject REQUIRED)

      # Portals specific
      find_package(PipeWire REQUIRED)
      find_package(Uuid REQUIRED)

      # wlroots specific
      find_package(WaylandClient REQUIRED)
      find_package(Xkbcommon REQUIRED)
    endif()
    if(NOT GLIB_FOUND OR NOT GIO_FOUND OR NOT GOBJECT_FOUND OR NOT PIPEWIRE_FOUND
       OR NOT UUID_FOUND OR NOT WAYLANDCLIENT_FOUND OR NOT XKBCOMMON_FOUND)
      set(ENABLE_WAYLAND 0)
      message(WARNING "GLib, Gio, Gobject, PipeWire, Uuid, WaylandClient or Xkbcommon NOT found. w0vncserver disabled.")
    endif()
  endif()
endif()

# 测试不随产品构建（2026-12-10 老板指示）：单测挪到 tmp/tests，由 build.cmd -Test
# 单独配置与运行；产品 CMake 不再探测 GTest。
# find_package(GTest)

# Generate config.h and make sure the source finds it
configure_file(build-support/config.h.in config.h)
add_definitions(-DHAVE_CONFIG_H)
include_directories(${CMAKE_BINARY_DIR})

include(build-support/cmake/StaticBuild.cmake)

add_subdirectory(src/common)

if(WIN32)
  add_subdirectory(src/platform/windows)
else()
  # No interest in building x related parts on Apple
  if(NOT APPLE)
    add_subdirectory(src/platform/unix)
  endif()
endif()

if(ENABLE_NLS)
  add_subdirectory(src/i18n i18n)
endif()

if(BUILD_VIEWER)
  add_subdirectory(src/vncviewer)
  add_subdirectory(src/assets assets)
endif()

# WinUI 3 前端用的原生核心 DLL（C ABI，供 C# P/Invoke 调用）。
# 与旧的 FLTK 客户端并行构建，重构验收通过后再移除 BUILD_VIEWER。
add_subdirectory(src/ui/TuPigVNC.Core ui/TuPigVNC.Core)

# 2026-12-10 老板指示：测试不入产品仓库，挪到 tmp/tests（本地保留，不入库），
# 产品提交里不再有 src/tests。原生单测构建走 build.cmd -Test（指向 tmp/tests）。

# 安装包（Inno Setup 脚本)走主产品路径：WPF 客户端 + 被控端，
# 和 FLTK 查看器（BUILD_VIEWER）无关。之前挂在 BUILD_VIEWER 下，
# 本地不装 FLTK 时连安装脚本都不生成，打包目标直接消失。
add_subdirectory(build-support/release release)

# uninstall
configure_file("${CMAKE_SOURCE_DIR}/build-support/cmake/cmake_uninstall.cmake.in"
  "cmake_uninstall.cmake" IMMEDIATE @ONLY)

add_custom_target(uninstall COMMAND ${CMAKE_COMMAND} -P cmake_uninstall.cmake)

libtool_generate_control_files()
