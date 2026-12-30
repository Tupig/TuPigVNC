# 安装载荷清单：只描述 ISCC 的文件输入，不包括安装时生成的卸载器。
## 最低版本按**实际用到的特性**声明，不按有人猜的值：
## cmake_path(3.20)、file(RENAME ... NO_REPLACE)(3.21)。
## 声明低了不会立刻报错（仓库内用 CMake 4.4 跑），但拿旧版本跑会报
## 「Unknown argument」，而且报错点离声明很远，极难定位。
cmake_minimum_required(VERSION 3.21)
if(NOT DEFINED PHASE OR NOT DEFINED OUTPUT_FILE)
  message(FATAL_ERROR "缺少 PHASE 或 OUTPUT_FILE")
endif()
# 不变量：读写或枚举前逐层检查原始绝对路径，拒绝路径跳转和链接。
function(check_path path)
  file(TO_CMAKE_PATH "${path}" normalized)
  if(NOT IS_ABSOLUTE "${normalized}" OR normalized MATCHES "(^|/)\\.\\.?(/|$)" OR normalized MATCHES "[;]" OR normalized MATCHES "^//")
    message(FATAL_ERROR "拒绝非绝对路径或路径跳转: ${path}")
  endif()
  cmake_path(GET normalized ROOT_PATH root)
  cmake_path(GET normalized RELATIVE_PART rest)
  string(REPLACE "/" ";" parts "${rest}")
  set(current "${root}")
  foreach(part IN LISTS parts)
    if(part STREQUAL "")
      continue()
    endif()
    string(APPEND current "/${part}")
    if(IS_SYMLINK "${current}")
      message(FATAL_ERROR "拒绝链接路径: ${current}")
    endif()
  endforeach()
endfunction()
check_path("${OUTPUT_FILE}")
set(candidate "${OUTPUT_FILE}.candidate")
check_path("${candidate}")

# ---------------- 安装脚本 [Files] 段的解析 ----------------
#
# 【不变量】安装器**实际会拷贝**的文件集合，必须与载荷清单登记的路径集合
# 完全一致，且每个条目的源文件大小/哈希与清单记录一致。
#
# 为什么不能只核对「变量名」（2026-12-24 实测发现）：
#   清单登记的是「装完应该有什么」，.iss 是「实际装什么」。
#   只比对两边都写死的三个变量名，下面这些改动一个都发现不了：
#     · .iss 里把 DestDir 从 {app}\bin 改成 {app}\lib → 文件装错位置；
#     · .iss 里 Excludes 多排掉一个文件 → 那个文件装不上；
#     · .iss 里 Source 的通配符范围变了 → 多装或漏装；
#     · .iss 里漏掉一条 Source → 清单里那个文件永远装不上。
#   这些都要等到 CI 真装一遍才发现，代价是整条流水线白跑一轮。
#
# 解析不了的写法（条件安装 Tasks/Components/Check、非 {app} 下的 DestDir）
# 直接报错停下 —— 宁可停下，也不放行一份没核对过的安装脚本。

# ---------------- .iss 解析：已迁到 C#（IssParser.cs） ----------------
#
# 原来这里有 5 个 CMake 函数：iss_get / unix_glob_match /
# iss_parse_icon_targets / iss_parse_dirs / iss_parse_install_set，
# 负责把 Inno Setup 的 [Files]/[Icons]/[Dirs] 解析成文件集合，
# 供下面的双向核对使用。
#
# 迁移原因：CMake 处理含分号、竖线、控制字符的 Windows 路径要反复绕坑
# （列表分隔符冲突、转义缺失、逐行剥离），C# 里这些都是普通字符串操作。
# 兼容函数（同名同签名）由 IssParseBridge.cmake 提供，调用方无需改动。
#
# 不变量不变：解析不出、或用了无法静态判定的写法，一律整体失败，
# 不允许拿残缺集合去核对。
include("${CMAKE_CURRENT_LIST_DIR}/IssParseBridge.cmake")


if(PHASE STREQUAL "package")
  foreach(var LEGACY_OUTPUT GENERATOR FINGERPRINTS WPF_MANIFEST ISCC_SCRIPT ISCC_EXE INSTALLER_NAME)
    if(NOT DEFINED ${var} OR "${${var}}" STREQUAL "")
      message(FATAL_ERROR "缺少参数 ${var}")
    endif()
  endforeach()
  foreach(path "${LEGACY_OUTPUT}" "${GENERATOR}" "${FINGERPRINTS}" "${WPF_MANIFEST}" "${ISCC_SCRIPT}" "${ISCC_EXE}")
    check_path("${path}")
  endforeach()
  if(IS_DIRECTORY "${LEGACY_OUTPUT}" OR IS_SYMLINK "${LEGACY_OUTPUT}")
    message(FATAL_ERROR "清理脚本不是普通文件: ${LEGACY_OUTPUT}")
  endif()
  # 旧文件清理清单生成器是 C# 文件级脚本（LegacyGenerator.cs），
  # 用仓库自带 dotnet 运行：不需要预编译，也就没有「产物是旧的」这类问题。
  #
  # 必须显式把 TEMP/TMP 与 dotnet 缓存指到项目内——build.cmd 会设这些变量，
  # 但 CI 直接调 cmake --build 时不经过 build.cmd，不设就会把文件写到
  # runner 的默认 TEMP（项目边界规则，见 workspace-boundary.md）。
  get_filename_component(_repo_root "${CMAKE_CURRENT_LIST_DIR}/../../.." ABSOLUTE)
  set(_dotnet_exe "${_repo_root}/third_party/dotnet/dotnet.exe")
  if(NOT EXISTS "${_dotnet_exe}")
    message(FATAL_ERROR "缺少仓库自带 dotnet: ${_dotnet_exe}")
  endif()
  # dotnet 不会自己创建这些目录，先建好（已存在时静默返回）。
  file(MAKE_DIRECTORY "${_repo_root}/logs/cache/dotnet/cli-home")
  file(MAKE_DIRECTORY "${_repo_root}/logs/cache/nuget/packages")
  file(MAKE_DIRECTORY "${_repo_root}/logs/cache/build-temp")
  set(_dotnet_env
    "DOTNET_CLI_HOME=${_repo_root}/logs/cache/dotnet/cli-home"
    "NUGET_PACKAGES=${_repo_root}/logs/cache/nuget/packages"
    "TEMP=${_repo_root}/logs/cache/build-temp"
    "TMP=${_repo_root}/logs/cache/build-temp")
  execute_process(COMMAND "${CMAKE_COMMAND}" -E env ${_dotnet_env}
    "${_dotnet_exe}" run --file "${GENERATOR}" --
    "${FINGERPRINTS}" "${WPF_MANIFEST}" "${LEGACY_OUTPUT}"
    COMMAND_ERROR_IS_FATAL ANY)
  # ---------------- 安装脚本与载荷清单的一致性校验 ----------------
  #
  # 【不变量】安装器**实际会拷贝**的文件集合，必须与载荷清单登记的路径集合
  # 完全一致，且每个条目的源文件大小/哈希与清单记录一致。
  #
  # 为什么不能只核对「变量名」（2026-12-24 实测发现）：
  #   清单登记的是「装完应该有什么」，.iss 是「实际装什么」。
  #   只比对两边都写死的三个变量名，下面这些改动一个都发现不了：
  #     · .iss 里把 DestDir 从 {app}\bin 改成 {app}\lib → 文件装错位置；
  #     · .iss 里 Excludes 多排掉一个文件 → 那个文件装不上；
  #     · .iss 里 Source 的通配符范围变了 → 多装或漏装；
  #     · .iss 里漏掉一条 Source → 清单里那个文件永远装不上。
  #   这些都要等到 CI 真装一遍才发现，代价是整条流水线白跑一轮。
  #
  # 解析不了的写法（条件安装 Tasks/Components/Check、非 {app} 下的 DestDir）
  # 直接报错停下 —— 宁可停下，也不放行一份没核对过的安装脚本。
  #
  # 双向核对放在 validate 阶段做：那时清单内容刚算出来、发布目录也在手上。
  # （package 阶段拿不到完整清单，只有 ISCC 能用的输入。）
  set(iscc_args -o.)
  if(WIN64_INSTALLER STREQUAL "8")
    list(APPEND iscc_args -DWIN64)
  endif()
  list(APPEND iscc_args "-DTUPIGVNC_SERVER_EXE=${SERVER_EXE}"
    "-DTUPIGVNC_WM_HOOKS_DLL=${HOOKS_DLL}"
    "-DTUPIGVNC_VNCCONFIG_EXE=${VNCCONFIG_EXE}"
    "-F${INSTALLER_NAME}" "${ISCC_SCRIPT}")
  execute_process(COMMAND "${ISCC_EXE}" ${iscc_args} RESULT_VARIABLE iscc_result)
  if(NOT iscc_result STREQUAL "0")
    check_path("${LEGACY_OUTPUT}")
    if(EXISTS "${LEGACY_OUTPUT}" AND NOT IS_DIRECTORY "${LEGACY_OUTPUT}" AND NOT IS_SYMLINK "${LEGACY_OUTPUT}")
      file(REMOVE "${LEGACY_OUTPUT}")
    endif()
    message(FATAL_ERROR "ISCC 失败: ${iscc_result}")
  endif()
  execute_process(COMMAND "${CMAKE_COMMAND}" "-DPHASE=publish"
    "-DOUTPUT_FILE=${OUTPUT_FILE}" -P "${CMAKE_CURRENT_LIST_FILE}"
    RESULT_VARIABLE publish_result)
  if(NOT publish_result STREQUAL "0")
    check_path("${LEGACY_OUTPUT}")
    if(EXISTS "${LEGACY_OUTPUT}" AND NOT IS_DIRECTORY "${LEGACY_OUTPUT}" AND NOT IS_SYMLINK "${LEGACY_OUTPUT}")
      file(REMOVE "${LEGACY_OUTPUT}")
    endif()
    message(FATAL_ERROR "清单发布失败: ${publish_result}")
  endif()
  return()
elseif(PHASE STREQUAL "prepare")
  foreach(path "${OUTPUT_FILE}" "${candidate}")
    if(EXISTS "${path}" OR IS_SYMLINK "${path}")
      if(IS_DIRECTORY "${path}" OR IS_SYMLINK "${path}")
        message(FATAL_ERROR "拒绝移动非普通清单: ${path}")
      endif()
      file(READ "${path}" old_doc)
      string(JSON old_schema ERROR_VARIABLE err GET "${old_doc}" schema)
      if(err OR NOT old_schema STREQUAL "tupigvnc-installer-payload-manifest")
        message(FATAL_ERROR "拒绝移动非清单文件: ${path}")
      endif()
      string(RANDOM LENGTH 24 ALPHABET 0123456789abcdef nonce)
      set(archive "${path}.archive-${nonce}")
      check_path("${archive}")
      if(EXISTS "${archive}" OR IS_SYMLINK "${archive}")
        message(FATAL_ERROR "归档目标已存在: ${archive}")
      endif()
      file(RENAME "${path}" "${archive}" NO_REPLACE RESULT rename_result)
      if(NOT rename_result STREQUAL "0")
        message(FATAL_ERROR "归档清单失败: ${rename_result}")
      endif()
    endif()
  endforeach()
  return()
elseif(PHASE STREQUAL "publish")
  if(NOT EXISTS "${candidate}" OR IS_SYMLINK "${candidate}" OR IS_DIRECTORY "${candidate}" OR EXISTS "${OUTPUT_FILE}" OR IS_SYMLINK "${OUTPUT_FILE}")
    message(FATAL_ERROR "候选缺失或正式清单目标已存在")
  endif()
  file(READ "${candidate}" candidate_doc)
  string(JSON candidate_schema ERROR_VARIABLE err GET "${candidate_doc}" schema)
  if(err OR NOT candidate_schema STREQUAL "tupigvnc-installer-payload-manifest")
    message(FATAL_ERROR "候选不是安装载荷清单")
  endif()
  file(RENAME "${candidate}" "${OUTPUT_FILE}" NO_REPLACE RESULT rename_result)
  if(NOT rename_result STREQUAL "0")
    message(FATAL_ERROR "发布清单失败: ${rename_result}")
  endif()
  return()
elseif(NOT PHASE STREQUAL "validate")
  message(FATAL_ERROR "未知阶段: ${PHASE}")
endif()
if(EXISTS "${candidate}" OR IS_SYMLINK "${candidate}" OR EXISTS "${OUTPUT_FILE}" OR IS_SYMLINK "${OUTPUT_FILE}")
  message(FATAL_ERROR "候选或正式清单已存在，请先准备")
endif()
foreach(var PUBLISH_DIR SERVER_EXE HOOKS_DLL VNCCONFIG_EXE README_FILE LICENCE_FILE APP_VERSION)
  if(NOT DEFINED ${var} OR "${${var}}" STREQUAL "")
    message(FATAL_ERROR "缺少参数 ${var}")
  endif()
endforeach()

# ---------------- 核对与清单生成：已迁到 C#（ManifestValidator.cs） ----------------
#
# 原来是约 350 行 CMake：WPF 清单校验、add_extra 额外项、方向 A/B/C
# 双向核对、排序配对、大小哈希比对、JSON 输出。
#
# 迁移原因：
#   · 大小写归一、排序配对、路径分隔符常量（0x1D/0x1E）在 CMake 里要靠
#     列表技巧绕坑，C# 里是普通字符串操作；
#   · 同一批不变量现在用属性测试 + 变异验证覆盖，可读性和可验证性都更好。
#
# 这里保留的 CMake 侧检查**不是冗余**：
#   · check_path：逐层拒绝符号链接与路径跳转（C# 侧只有单点 ReparsePoint 检查，
#     语义不同，不能互相替代）；
#   · 候选/正式清单不共存：prepare/publish 阶段的状态机保证。
#
# 【不变量不变】安装器实际会拷贝的文件集合，必须与载荷清单登记的路径集合
# 完全相等；每个条目的源文件大小/哈希必须与清单记录一致。任一不满足即失败。

foreach(path "${PUBLISH_DIR}" "${PUBLISH_DIR}/bin" "${PUBLISH_DIR}/bin/zh-Hans" "${PUBLISH_DIR}/bin/runtime" "${PUBLISH_DIR}/lib" "${SERVER_EXE}" "${HOOKS_DLL}" "${VNCCONFIG_EXE}" "${README_FILE}" "${LICENCE_FILE}" "${ISS_SCRIPT}")
  check_path("${path}")
endforeach()

# .iss 解析结果先落到 JSON，核对器读它（解析层在 IssParser.cs）
string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _parse_nonce)
set(_iss_parse_json "${CMAKE_CURRENT_BINARY_DIR}/iss-parse-${_parse_nonce}.json")
set(_var_map "")
foreach(_pair "TUPIGVNC_SERVER_EXE=${SERVER_EXE}"
             "TUPIGVNC_WM_HOOKS_DLL=${HOOKS_DLL}"
             "TUPIGVNC_VNCCONFIG_EXE=${VNCCONFIG_EXE}"
             "TUPIGVNC_PUBLISH_DIR=${PUBLISH_DIR}"
             "CMAKE_SOURCE_DIR=${CMAKE_SOURCE_DIR}")
  string(REPLACE "\\" "/" _pair "${_pair}")
  list(APPEND _var_map "${_pair}")
endforeach()
_iss_parser_run("${ISS_SCRIPT}" "${_var_map}" "${_iss_parse_json}" "all")

# 参数文件传给 C# 核对器
string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _opt_nonce)
set(_opt_file "${CMAKE_CURRENT_BINARY_DIR}/manifest-opt-${_opt_nonce}.txt")
file(WRITE "${_opt_file}" "PUBLISH_DIR=${PUBLISH_DIR}\nAPP_VERSION=${APP_VERSION}\nSERVER_EXE=${SERVER_EXE}\nHOOKS_DLL=${HOOKS_DLL}\nVNCCONFIG_EXE=${VNCCONFIG_EXE}\nREADME_FILE=${README_FILE}\nLICENCE_FILE=${LICENCE_FILE}\nISS_SCRIPT=${ISS_SCRIPT}\nISS_PARSE_JSON=${_iss_parse_json}\n")

get_filename_component(_repo_root "${CMAKE_CURRENT_LIST_DIR}/../../.." ABSOLUTE)
set(_validator "${CMAKE_CURRENT_LIST_DIR}/ManifestValidator.cs")
set(_dotnet_exe "${_repo_root}/third_party/dotnet/dotnet.exe")
file(MAKE_DIRECTORY "${_repo_root}/logs/cache/dotnet/cli-home")
file(MAKE_DIRECTORY "${_repo_root}/logs/cache/nuget/packages")
file(MAKE_DIRECTORY "${_repo_root}/logs/cache/build-temp")
execute_process(
  COMMAND "${CMAKE_COMMAND}" -E env
    "DOTNET_CLI_HOME=${_repo_root}/logs/cache/dotnet/cli-home"
    "NUGET_PACKAGES=${_repo_root}/logs/cache/nuget/packages"
    "TEMP=${_repo_root}/logs/cache/build-temp"
    "TMP=${_repo_root}/logs/cache/build-temp"
    "${_dotnet_exe}" run --file "${_validator}" -- "${_opt_file}" "${candidate}"
  RESULT_VARIABLE _validate_result)
file(REMOVE "${_opt_file}")
file(REMOVE "${_iss_parse_json}")
if(NOT _validate_result STREQUAL "0")
  message(FATAL_ERROR "安装载荷核对失败（ManifestValidator 退出码 ${_validate_result}）")
endif()
message(STATUS "安装载荷清单: ${OUTPUT_FILE}")
