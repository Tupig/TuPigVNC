#[=======================================================================[.rst:
FindGMP
-------

Find the GNU MP bignum library

Result variables
^^^^^^^^^^^^^^^^

This module will set the following variables if found:

``GMP_INCLUDE_DIRS``
  where to find gmp.h, etc.
``GMP_LIBRARIES``
  the libraries to link against to use GMP.
``GMP_FOUND``
  TRUE if found

#]=======================================================================]

find_package(PkgConfig QUIET)
if(PKG_CONFIG_FOUND)
  pkg_check_modules(PC_GMP QUIET gmp)
endif()

find_path(GMP_INCLUDE_DIR NAMES gmp.h
  HINTS
    ${PC_GMP_INCLUDE_DIRS}
)
mark_as_advanced(GMP_INCLUDE_DIR)

find_library(GMP_LIBRARY NAMES gmp
  PATHS
    # 显式指定 Release 库目录：vcpkg 工具链把 debug 路径插到搜索列表最前面
    #（实测 CMAKE_PREFIX_PATH 里 <triplet>/debug 在前），不指定就会命中
    # debug 版静态库（内嵌 Debug CRT），链进 Release 产物会报 LNK4098
    #（LIBCMTD 与 LIBCMT 冲突）。详见 FindNettle.cmake 的完整说明。
    # NO_DEFAULT_PATH 必须加：只用 HINTS 不够，HINTS 会被
    # CMAKE_LIBRARY_PATH 抢先命中。
    ${_VCPKG_INSTALLED_DIR}/${VCPKG_TARGET_TRIPLET}/lib
  NO_DEFAULT_PATH
)
if(NOT GMP_LIBRARY)
  # 退回默认搜索，兼容非 vcpkg 环境（系统包管理器装的 gmp）。
  find_library(GMP_LIBRARY NAMES gmp
    HINTS
      ${PC_GMP_LIBRARY_DIRS}
  )
endif()
mark_as_advanced(GMP_LIBRARY)

include(FindPackageHandleStandardArgs)
find_package_handle_standard_args(GMP
  REQUIRED_VARS
    GMP_LIBRARY GMP_INCLUDE_DIR
)

if(GMP_FOUND)
  set(GMP_INCLUDE_DIRS ${GMP_INCLUDE_DIR})
  set(GMP_LIBRARIES ${GMP_LIBRARY})
endif()
