#[=======================================================================[.rst:
FindNettle
----------

Find the Nettle and Hogweed libraries

Result variables
^^^^^^^^^^^^^^^^

This module will set the following variables if found:

``NETTLE_INCLUDE_DIRS``
  where to find nettle/eax.h, etc.
``NETTLE_LIBRARIES``
  the libraries to link against to use Nettle.
``HOGWEED_LIBRARIES``
  the libraries to link against to use Hogweed.
``NETTLE_FOUND``
  TRUE if found

#]=======================================================================]

if(Nettle_FIND_REQUIRED)
  find_package(GMP QUIET REQUIRED)
else()
  find_package(GMP QUIET)
endif()

find_package(PkgConfig QUIET)
if(PKG_CONFIG_FOUND)
  pkg_check_modules(PC_Nettle QUIET nettle)
  pkg_check_modules(PC_Hogweed QUIET hogweed)
endif()

find_path(Nettle_INCLUDE_DIR NAMES nettle/eax.h
  HINTS
    ${PC_Nettle_INCLUDE_DIRS}
)
mark_as_advanced(Nettle_INCLUDE_DIR)

# 必须显式指定 Release 库目录，且禁用默认搜索路径。
#
# 原因（实测）：vcpkg 工具链把下面这些路径插到搜索列表最前面：
#   CMAKE_LIBRARY_PATH = <triplet>/debug/lib/manual-link; <triplet>/lib/manual-link
#   CMAKE_PREFIX_PATH  = <triplet>/debug; <triplet>  （debug 在前！）
# find_library 在 manual-link 里找不到 nettle.lib，就继续往 CMAKE_PREFIX_PATH
# 里找，于是先命中 <triplet>/debug/lib/nettle.lib —— Debug 版静态库。
#
# 后果：Debug 版静态库内嵌 Debug CRT 依赖，链进 Release 产物里就报
#   LINK : warning LNK4098: 默认库"LIBCMTD"与其他库的使用冲突
# （产品用的是 /MT，也就是 LIBCMT；LIBCMTD 是 Debug 版。）
#
# 修法：NO_DEFAULT_PATH 彻底关掉默认搜索，只在指定的 Release 目录里找。
# 只用 HINTS 不够——实测 HINTS 里给的正确路径会被 CMAKE_LIBRARY_PATH
# 抢先命中，必须 NO_DEFAULT_PATH。
# 先在 vcpkg 的 Release 目录里找（NO_DEFAULT_PATH 禁用会抢先命中的
# debug 路径，见上面的说明）；找不到再退回默认搜索，兼容非 vcpkg 环境。
find_library(Nettle_LIBRARY NAMES nettle
  PATHS
    ${_VCPKG_INSTALLED_DIR}/${VCPKG_TARGET_TRIPLET}/lib
  NO_DEFAULT_PATH
)
if(NOT Nettle_LIBRARY)
  find_library(Nettle_LIBRARY NAMES nettle
    HINTS
      ${PC_Nettle_LIBRARY_DIRS}
  )
endif()
mark_as_advanced(Nettle_LIBRARY)

find_library(Hogweed_LIBRARY NAMES hogweed
  PATHS
    ${_VCPKG_INSTALLED_DIR}/${VCPKG_TARGET_TRIPLET}/lib
  NO_DEFAULT_PATH
)
if(NOT Hogweed_LIBRARY)
  find_library(Hogweed_LIBRARY NAMES hogweed
    HINTS
      ${PC_Hogweed_LIBRARY_DIRS}
  )
endif()
mark_as_advanced(Hogweed_LIBRARY)

include(FindPackageHandleStandardArgs)
find_package_handle_standard_args(Nettle
  REQUIRED_VARS
    Nettle_LIBRARY Nettle_INCLUDE_DIR Hogweed_LIBRARY
)

if(Nettle_FOUND)
  set(NETTLE_INCLUDE_DIRS ${Nettle_INCLUDE_DIR} ${GMP_INCLUDE_DIRS})
  set(NETTLE_LIBRARIES ${Nettle_LIBRARY})
  set(HOGWEED_LIBRARIES ${Hogweed_LIBRARY} ${GMP_LIBRARIES})
endif()
