if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  message(FATAL_ERROR "cmake must be invoked with the top level directory")
endif()

#
# Windows installer (Inno Setup)
#

if(WIN32)

if(CMAKE_SIZEOF_VOID_P MATCHES 8)
  set(INST_SUFFIX _x64)
  set(INST_DEFS -DWIN64)
endif()

# WPF 发布目录（dotnet publish -o 的输出）。
set(TUPIGVNC_PUBLISH_DIR "${CMAKE_BINARY_DIR}/publish" CACHE PATH
    "TuPigVNCWpf 的 dotnet publish 输出目录")

# 安装包的 AppId：决定「哪些安装包算同一个程序」。
#
# 默认值 TuPigVNC_is1 是 Inno Setup 在没有显式 AppId 时用的默认名。
# **必须与历史保持一致**——Inno 靠 AppId 找旧版本做覆盖升级；AppId 一变，
# 老用户升级就会变成「装两份」。
#
# 为什么留成可覆盖的变量：测试与验证用的安装包必须用**不同的 AppId**。
# 否则「装到临时目录做验证」会改写同一个注册项，把用户真实安装的
# 安装位置冲掉——2026-12-19 的真实故障就是这么来的：升级装到了验证用的
# 临时目录，用户原地不动，安装器却报成功。
# 测试构建传 -DTUPIGVNC_APP_ID=TuPigVNC_test，注册项完全隔离。
# （正常用法是设环境变量 TUPIGVNC_TEST_APP_ID，由 src/build/build.cs 传进来。）
#
# ⚠️ 默认值是 "TuPigVNC"，**不带 _is1**：Inno 会自动把 "_is1" 拼到
# AppId 后面当卸载注册项的键名。历史版本（v1.1.59 及更早）没有
# AppId 指令，取默认的 AppName=TuPigVNC，键名就是 TuPigVNC_is1。
# 这里若写成 TuPigVNC_is1，键名会变成 TuPigVNC_is1_is1，与历史对不上，
# 老用户升级就变成「装两份」而不是覆盖升级（2026-12-19 实测踩到）。
set(TUPIGVNC_APP_ID "TuPigVNC" CACHE STRING
    "安装包的 AppId（Inno 会自动追加 _is1 作为卸载注册项键名；不要自己写 _is1）")

# 被控端产物路径。Ninja 是单配置生成器，产物直接落在目标目录
# （.../winvnc/TuPigVNCServer.exe）；MSVC 是多配置生成器，多一层
# Release\ 子目录（.../winvnc/Release/TuPigVNCServer.exe）。
#
# 为什么不用 file(GENERATE) 展开 $<TARGET_FILE>：
#   多配置生成器（MSVC）会对每个配置（Debug/Release/RelWithDebInfo）
#   各求值一次，内容不同就报「写入多次且内容不同」，配置直接失败。
#
# 改用 Inno Setup 的 /D 预定义符号：路径由 iscc 命令在构建时传进去，
# .iss 里用 {#TUPIGVNC_SERVER_EXE} 引用。CMake 只负责把路径算出来
# （用 $<CONFIG> 让 MSVC 带上配置子目录），不生成中间文件。
if(BUILD_WINVNC)
  # $<TARGET_FILE:...> 在 iscc 命令里展开——add_custom_target 的
  # COMMAND 支持生成器表达式，且是按配置求值的，不会冲突。
  set(TUPIGVNC_SERVER_EXE "$<TARGET_FILE:TuPigVNCServer>")
  set(TUPIGVNC_WM_HOOKS_DLL "$<TARGET_FILE:wm_hooks>")
  # vncconfig = 被控端配置程序（端口/安全类型/密码/钩子）。
  # 2026-12-24 起装进主安装包 —— 被控端已经强制安装，它的配置入口
  # 不该缺席。
  set(TUPIGVNC_VNCCONFIG_EXE "$<TARGET_FILE:vncconfig>")
else()
  # BUILD_WINVNC=0 时目标不存在，给个占位值让 .iss 里的行不报错。
  set(TUPIGVNC_SERVER_EXE "${CMAKE_BINARY_DIR}/publish")
  set(TUPIGVNC_WM_HOOKS_DLL "${CMAKE_BINARY_DIR}/publish")
  set(TUPIGVNC_VNCCONFIG_EXE "${CMAKE_BINARY_DIR}/publish")
endif()

# @ONLY 确保只替换 @VAR@ 形式，避免 Inno Setup 自身的 ${...} 语法被误替换。
# 这里只替换「非目标产物」的变量（源码路径、发布目录），目标路径走 /D。
configure_file(tigervnc.iss.in tigervnc.iss @ONLY)

# 安装包文件名固定为 TuPigVNC_x64.exe，版本号记录在文件属性
# （VS_VERSION_INFO）与 Release 标签中，便于用户稳定识别与分享。
# 安装脚本打包整个 WPF 发布目录，不能只看 .iss 的时间决定是否重打包。
#
# DEPENDS 被控端：installer 会把 TuPigVNCServer.exe 打进 bin\，
# 不声明依赖的话 clean 构建时可能拿到旧文件甚至找不到文件。
# BUILD_WINVNC=0 时这些目标不存在，不能写死依赖。
set(_installer_deps tigervnc.iss)
if(BUILD_WINVNC)
  # ⚠️ vncconfig 也要进依赖（2026-12-24）：
  # 它是**被控端配置程序**（端口/安全类型/密码/钩子），现在装进主安装包。
  # 不声明依赖的话，clean 构建时安装器会找不到这个 exe。
  list(APPEND _installer_deps TuPigVNCServer wm_hooks vncconfig)
endif()

add_custom_target(installer
  COMMAND "${CMAKE_COMMAND}" "-DPHASE=prepare"
          "-DOUTPUT_FILE=${CMAKE_CURRENT_BINARY_DIR}/InstallerManifest.json"
          -P "${CMAKE_CURRENT_SOURCE_DIR}/InstallerManifest.cmake"
  COMMAND "${CMAKE_COMMAND}" "-DPHASE=validate"
          "-DPUBLISH_DIR=${TUPIGVNC_PUBLISH_DIR}"
          "-DSERVER_EXE=${TUPIGVNC_SERVER_EXE}"
          "-DHOOKS_DLL=${TUPIGVNC_WM_HOOKS_DLL}"
          "-DVNCCONFIG_EXE=$<TARGET_FILE:vncconfig>"
          "-DREADME_FILE=${CMAKE_SOURCE_DIR}/doc/README.rst"
          "-DLICENCE_FILE=${CMAKE_SOURCE_DIR}/LICENCE.TXT"
          "-DOUTPUT_FILE=${CMAKE_CURRENT_BINARY_DIR}/InstallerManifest.json"
          "-DAPP_VERSION=${VERSION}"
          -P "${CMAKE_CURRENT_SOURCE_DIR}/InstallerManifest.cmake"
  COMMAND "${CMAKE_COMMAND}" "-DPHASE=package"
          "-DOUTPUT_FILE=${CMAKE_CURRENT_BINARY_DIR}/InstallerManifest.json"
          "-DLEGACY_OUTPUT=${CMAKE_CURRENT_BINARY_DIR}/LegacyCleanup.iss"
          "-DGENERATOR=${CMAKE_CURRENT_SOURCE_DIR}/GenerateLegacyCleanup.cmake"
          "-DFINGERPRINTS=${CMAKE_CURRENT_SOURCE_DIR}/LegacyFingerprints.json"
          "-DWPF_MANIFEST=${TUPIGVNC_PUBLISH_DIR}/WpfManifest.json"
          "-DISCC_SCRIPT=${CMAKE_CURRENT_BINARY_DIR}/tigervnc.iss"
          "-DISCC_EXE=${CMAKE_SOURCE_DIR}/third_party/innosetup/ISCC.exe"
          "-DSERVER_EXE=${TUPIGVNC_SERVER_EXE}"
          "-DHOOKS_DLL=${TUPIGVNC_WM_HOOKS_DLL}"
          "-DVNCCONFIG_EXE=$<TARGET_FILE:vncconfig>"
          "-DINSTALLER_NAME=${CMAKE_PROJECT_NAME}${INST_SUFFIX}"
          "-DWIN64_INSTALLER=${CMAKE_SIZEOF_VOID_P}"
          -P "${CMAKE_CURRENT_SOURCE_DIR}/InstallerManifest.cmake"
  BYPRODUCTS "${CMAKE_CURRENT_BINARY_DIR}/${CMAKE_PROJECT_NAME}${INST_SUFFIX}.exe"
  DEPENDS ${_installer_deps}
  WORKING_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
  VERBATIM)

endif() # WIN32


#
# Mac DMG
#
#
# ⚠️ **这里原来有一个 `dmg` 目标，2026-12-24 删掉了。**
#
# 它打包的是 **上游 TigerVNC 的 FLTK 查看器**（`vncviewer`），不是本项目的
# WPF 客户端。而 `src/vncviewer/` 目录**早就不存在了**（根 CMakeLists.txt
# 已移除 FLTK 查看器，见其中「src/assets 不依赖 add_subdirectory」那段注释
# 附近），所以这个目标**从根上就跑不起来**：
#   makemacapp.in 里 `install -m 755 $BINDIR/src/vncviewer/vncviewer ...`
#   → 源文件不存在 → 构建直接失败。
#
# 为什么留着它是坏处：
#   仓库里挂着一个「看起来能出 macOS 安装包」的目标，实际必然失败，
#   容易被误当成「本项目支持 macOS 客户端发布」。而 README 明确写了
#   「TuPigVNC 是一个 **Windows x64** 远程桌面客户端」，
#   macOS/Linux 是「可以连接的远端系统」，不是本项目的分发目标。
#
# 顺带说明为什么 .icns 图标没删：
#   `src/assets/icons/tupigvnc.icns` 实测**就是品牌猪头**（蓝色像素 4509、
#   白色 37016，与品牌 ICO 的 4489 / 37329 一致），图标本身是对的，
#   留着不影响；死的是打包链，不是图标。
#
# 如果以后真要做 macOS 客户端，需要重新设计：用什么前端（不是 FLTK）、
# 怎么打包、怎么签名公证、怎么验证启动 —— 不是修这个脚本能解决的。

#
# Binary tarball
#

if(UNIX)

configure_file(maketarball.in maketarball)

set(PACKAGE_FILE ${CMAKE_PROJECT_NAME}-${CMAKE_SYSTEM_NAME}-${CMAKE_SYSTEM_PROCESSOR}-${VERSION}.tar.gz)
add_custom_command(OUTPUT ${PACKAGE_FILE}
  COMMAND bash maketarball
  DEPENDS maketarball vncpasswd vncconfig)

add_custom_target(tarball DEPENDS ${PACKAGE_FILE})

endif() #UNIX

#
# Common
#

install(FILES ${CMAKE_SOURCE_DIR}/LICENCE.TXT DESTINATION ${CMAKE_INSTALL_FULL_DOCDIR})
install(FILES ${CMAKE_SOURCE_DIR}/doc/README.rst DESTINATION ${CMAKE_INSTALL_FULL_DOCDIR})
