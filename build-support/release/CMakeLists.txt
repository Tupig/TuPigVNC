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
    "TuPigVNC.Wpf 的 dotnet publish 输出目录")

# 被控端产物路径。Ninja 是单配置生成器，产物直接落在目标目录
# （.../winvnc/TuPigVNCServer.exe）；MSVC 是多配置生成器，多一层
# Release\ 子目录（.../winvnc/Release/TuPigVNCServer.exe）。
# 用 $<TARGET_FILE:...> 问 CMake 真实路径，两种生成器都对，不用手写分支。
#
# 两段式：configure_file 先把 @VAR@ 换成「生成器表达式字面量」，
# 再 file(GENERATE) CONTENT 在生成阶段展开 $<>。file(GENERATE) 的
# INPUT 模式不展开表达式，必须用 CONTENT，所以中间要多读一次。
#
# BUILD_WINVNC=0 时目标不存在，$<TARGET_FILE> 会报错——此时给个
# 不会用到的占位值，让配置能过（.iss 里对应行只在装了被控端时才
# 有意义，但 Inno Setup 要求路径存在，本配置只用于「不装服务端」
# 的定制打包，属于边缘场景）。
if(BUILD_WINVNC)
  set(TUPIGVNC_SERVER_EXE "$<TARGET_FILE:TuPigVNCServer>")
  set(TUPIGVNC_WM_HOOKS_DLL "$<TARGET_FILE:wm_hooks>")
else()
  set(TUPIGVNC_SERVER_EXE "${CMAKE_BINARY_DIR}/publish")
  set(TUPIGVNC_WM_HOOKS_DLL "${CMAKE_BINARY_DIR}/publish")
endif()

# @ONLY 确保只替换 @VAR@ 形式，避免 Inno Setup 自身的 ${...} 语法被误替换
configure_file(tigervnc.iss.in tigervnc.iss.configured @ONLY)
file(READ "${CMAKE_CURRENT_BINARY_DIR}/tigervnc.iss.configured" _iss_content)
file(GENERATE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/tigervnc.iss"
     CONTENT "${_iss_content}")

# 安装包文件名固定为 TuPigVNC_x64.exe，版本号记录在文件属性
# （VS_VERSION_INFO）与 Release 标签中，便于用户稳定识别与分享。
# 安装脚本打包整个 WPF 发布目录，不能只看 .iss 的时间决定是否重打包。
#
# DEPENDS 被控端：installer 会把 TuPigVNCServer.exe 打进 bin\，
# 不声明依赖的话 clean 构建时可能拿到旧文件甚至找不到文件。
# BUILD_WINVNC=0 时这些目标不存在，不能写死依赖。
set(_installer_deps tigervnc.iss)
if(BUILD_WINVNC)
  list(APPEND _installer_deps TuPigVNCServer wm_hooks)
endif()

add_custom_target(installer
  COMMAND iscc -o. ${INST_DEFS} -F${CMAKE_PROJECT_NAME}${INST_SUFFIX} tigervnc.iss
  BYPRODUCTS "${CMAKE_CURRENT_BINARY_DIR}/${CMAKE_PROJECT_NAME}${INST_SUFFIX}.exe"
  DEPENDS ${_installer_deps}
  WORKING_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
  VERBATIM)

if(BUILD_WINVNC)
  set(TUPIGVNC_VNCCONFIG_EXE "$<TARGET_FILE:vncconfig>")
  configure_file(winvnc.iss.in winvnc.iss.configured @ONLY)
  file(READ "${CMAKE_CURRENT_BINARY_DIR}/winvnc.iss.configured" _winvnc_iss_content)
  file(GENERATE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/winvnc.iss"
       CONTENT "${_winvnc_iss_content}")

  add_custom_command(OUTPUT ${CMAKE_PROJECT_NAME}${INST_SUFFIX}_winvnc.exe
    COMMAND iscc -o. ${INST_DEFS} -F${CMAKE_PROJECT_NAME}${INST_SUFFIX}_winvnc winvnc.iss
    DEPENDS TuPigVNCServer wm_hooks vncconfig winvnc.iss)
  add_custom_target(winvnc_installer DEPENDS ${CMAKE_PROJECT_NAME}${INST_SUFFIX}_winvnc.exe)
endif()

endif() # WIN32


#
# Mac DMG
#

if(APPLE)

configure_file(makemacapp.in makemacapp)
configure_file(Info.plist.in Info.plist)

add_custom_command(OUTPUT TuPigVNC-${VERSION}.dmg
  COMMAND sh makemacapp
  DEPENDS vncviewer makemacapp Info.plist)
add_custom_target(dmg DEPENDS TuPigVNC-${VERSION}.dmg)

endif() # APPLE


#
# Binary tarball
#

if(UNIX)

configure_file(maketarball.in maketarball)

set(PACKAGE_FILE ${CMAKE_PROJECT_NAME}-${CMAKE_SYSTEM_NAME}-${CMAKE_SYSTEM_PROCESSOR}-${VERSION}.tar.gz)
add_custom_command(OUTPUT ${PACKAGE_FILE}
  COMMAND bash maketarball
  DEPENDS maketarball vncviewer vncpasswd vncconfig)

add_custom_target(tarball DEPENDS ${PACKAGE_FILE})

endif() #UNIX

#
# Common
#

install(FILES ${CMAKE_SOURCE_DIR}/LICENCE.TXT DESTINATION ${CMAKE_INSTALL_FULL_DOCDIR})
install(FILES ${CMAKE_SOURCE_DIR}/doc/README.rst DESTINATION ${CMAKE_INSTALL_FULL_DOCDIR})
