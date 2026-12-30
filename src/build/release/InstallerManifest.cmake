# 安装载荷清单：只描述 ISCC 的文件输入，不包括安装时生成的卸载器。
cmake_minimum_required(VERSION 3.19)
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

function(json_quote output value)
  string(REPLACE "\\" "\\\\" value "${value}")
  string(REPLACE "\"" "\\\"" value "${value}")
  string(REPLACE "\n" "\\n" value "${value}")
  string(REPLACE "\r" "\\r" value "${value}")
  string(REPLACE "\t" "\\t" value "${value}")
  set(${output} "\"${value}\"" PARENT_SCOPE)
endfunction()

foreach(path "${PUBLISH_DIR}" "${PUBLISH_DIR}/bin" "${PUBLISH_DIR}/bin/zh-Hans" "${PUBLISH_DIR}/bin/runtime" "${PUBLISH_DIR}/lib" "${SERVER_EXE}" "${HOOKS_DLL}" "${VNCCONFIG_EXE}" "${README_FILE}" "${LICENCE_FILE}")
  check_path("${path}")
endforeach()
set(manifest "${PUBLISH_DIR}/WpfManifest.json")
check_path("${manifest}")
if(NOT EXISTS "${manifest}" OR IS_SYMLINK "${manifest}")
  message(FATAL_ERROR "缺少或链接清单: ${manifest}")
endif()
file(READ "${manifest}" doc)
string(JSON schema GET "${doc}" schema)
string(JSON scope GET "${doc}" scope)
string(JSON version GET "${doc}" appVersion)
string(JSON count LENGTH "${doc}" files)
string(JSON declared_count GET "${doc}" fileCount)
if(NOT schema STREQUAL "tupigvnc-wpf-publish-manifest" OR NOT scope STREQUAL "wpf-only" OR NOT version STREQUAL APP_VERSION OR NOT count EQUAL declared_count OR count LESS 1)
  message(FATAL_ERROR "WPF 清单格式、版本或数量不符")
endif()

# 不变量：清单列出的 WPF 文件必须与安装器采集集合完全一致，且字节数和哈希一致。
file(GLOB bin_files LIST_DIRECTORIES false RELATIVE "${PUBLISH_DIR}" "${PUBLISH_DIR}/bin/*")
file(GLOB satellite_files LIST_DIRECTORIES false RELATIVE "${PUBLISH_DIR}" "${PUBLISH_DIR}/bin/zh-Hans/*.resources.dll")
# runtime 在 bin 下面（deps.json 的路径基准决定的：键是 runtime/xxx.dll，
# 相对 exe 同级目录，而 exe 在 bin\）。2026-12-18 之前这里写的是
# ${PUBLISH_DIR}/runtime/*（与 bin 平级），与实际布局不符。
file(GLOB runtime_files LIST_DIRECTORIES false RELATIVE "${PUBLISH_DIR}" "${PUBLISH_DIR}/bin/runtime/*")
file(GLOB lib_files LIST_DIRECTORIES false RELATIVE "${PUBLISH_DIR}" "${PUBLISH_DIR}/lib/*.dll")
set(actual ${bin_files} ${satellite_files} ${runtime_files} ${lib_files})
list(FILTER actual EXCLUDE REGEX "^bin/([^/]*\\.pdb|TuPigVNCServer\\.exe|wm_hooks\\.dll)$")
list(SORT actual)
set(expected "")
set(records "")
math(EXPR last "${count} - 1")
foreach(i RANGE 0 ${last})
  string(JSON path GET "${doc}" files ${i} path)
  string(JSON size GET "${doc}" files ${i} size)
  string(JSON hash GET "${doc}" files ${i} sha256)
  if(NOT path MATCHES "^(bin/[^/]+|bin/zh-Hans/[^/]+\\.resources\\.dll|bin/runtime/[^/]+|lib/[^/]+\\.dll)$" OR path MATCHES "(^|/)\\.\\.?(/|$)" OR path MATCHES "[\\\\;]")
    message(FATAL_ERROR "清单路径非法: ${path}")
  endif()
  if(path IN_LIST expected)
    message(FATAL_ERROR "清单路径重复: ${path}")
  endif()
  list(APPEND expected "${path}")
  set(full "${PUBLISH_DIR}/${path}")
  check_path("${full}")
  if(NOT EXISTS "${full}" OR IS_DIRECTORY "${full}" OR IS_SYMLINK "${full}")
    message(FATAL_ERROR "清单文件缺失或是链接: ${path}")
  endif()
  file(SIZE "${full}" real_size)
  file(SHA256 "${full}" real_hash)
  string(TOLOWER "${hash}" hash)
  if(NOT "${size}" STREQUAL "${real_size}" OR NOT hash STREQUAL real_hash)
    message(FATAL_ERROR "清单大小或哈希不符: ${path}")
  endif()
  json_quote(qpath "${path}")
  # 用 '|' 分隔的中间格式：JSON 文本里的逗号会被 CMake 当成列表分隔符拆散
  list(APPEND records "wpf|${path}|${real_size}|${real_hash}|0")
endforeach()
list(SORT expected)
if(NOT "${expected}" STREQUAL "${actual}")
  message(FATAL_ERROR "WPF 清单与安装器采集文件集合不一致")
endif()

function(add_extra source path component)
  if(NOT EXISTS "${source}" OR IS_DIRECTORY "${source}" OR IS_SYMLINK "${source}")
    message(FATAL_ERROR "安装输入缺失或是链接: ${source}")
  endif()
  get_filename_component(actual_name "${source}" NAME)
  get_filename_component(expected_name "${path}" NAME)
  if(NOT actual_name STREQUAL expected_name)
    message(FATAL_ERROR "安装输入文件名不符: ${actual_name}，期望 ${expected_name}")
  endif()
  if("${path}" IN_LIST expected)
    message(FATAL_ERROR "安装目标路径重复: ${path}")
  endif()
  file(SIZE "${source}" size)
  file(SHA256 "${source}" hash)
  # optional=1 表示这项由安装器任务勾选决定装不装。
  # 安装目录校验据此允许「装了」或「没装」两种合法结果，但装了就必须一致。
  #
  # ⚠️ server 组件**不再**是 optional（2026-12-24）：
  # 安装器的 [Tasks] 段已经清空，被控端是**强制安装**的
  # （以前 server 是可选任务，Inno 升级时沿用上次选择，
  #  导致「装了一半」的历史状态 —— 详见 tigervnc.iss.in 里的说明）。
  # 强制安装的东西却标成 optional，CI 的安装目录校验就会
  # **允许它没被装上**，等于放过了真正的漏装。
  #
  # 2026-12-24 实测：改成 optional=0 后，CI 冒烟会真正检查
  # bin\TuPigVNCServer.exe / bin\wm_hooks.dll / bin\vncconfig.exe
  # 三个文件都在、内容与清单一致。
  set(optional 0)
  json_quote(qpath "${path}")
  # 用 '|' 分隔的中间格式：JSON 文本里的逗号会被 CMake 当成列表分隔符拆散
  set(records ${records} "${component}|${path}|${size}|${hash}|${optional}" PARENT_SCOPE)
endfunction()
add_extra("${SERVER_EXE}" "bin/TuPigVNCServer.exe" "server")
add_extra("${HOOKS_DLL}" "bin/wm_hooks.dll" "server")
add_extra("${VNCCONFIG_EXE}" "bin/vncconfig.exe" "server")
add_extra("${README_FILE}" "README.rst" "documentation")
add_extra("${LICENCE_FILE}" "LICENCE.TXT" "documentation")

# ---------------- 安装脚本 ↔ 载荷清单 的真实双向核对 ----------------
#
# 【不变量】安装器**实际会拷贝**的文件集合，与清单登记的路径集合必须完全相等；
# 每个条目的源文件大小/哈希，必须与清单记录一致。
#
# 方向 A（脚本 → 清单）：.iss 会装的每个文件，清单里必须登记。
#   漏登记 → CI 的安装目录校验会把装出来的文件判成「清单外文件」而误报。
# 方向 B（清单 → 脚本）：清单里每个必装项，.iss 必须真的会装。
#   漏装 → 清单说会装、实际装不上，等于「编了但装不上」。
#
# 清单里的 optional=0 是必装项；optional=1 是可选组件（由安装器任务决定），
# 可选项不要求 .iss 一定有对应 Source，但要检查方向 A（.iss 装了就得登记）。
if(NOT DEFINED ISS_SCRIPT OR "${ISS_SCRIPT}" STREQUAL "")
  message(FATAL_ERROR "缺少参数 ISS_SCRIPT（用于核对安装脚本与载荷清单）")
endif()
check_path("${ISS_SCRIPT}")

set(_var_map "")
foreach(_pair "TUPIGVNC_SERVER_EXE=${SERVER_EXE}"
             "TUPIGVNC_WM_HOOKS_DLL=${HOOKS_DLL}"
             "TUPIGVNC_VNCCONFIG_EXE=${VNCCONFIG_EXE}"
             "TUPIGVNC_PUBLISH_DIR=${PUBLISH_DIR}"
             "CMAKE_SOURCE_DIR=${CMAKE_SOURCE_DIR}")
  string(REPLACE "\\" "/" _pair "${_pair}")
  list(APPEND _var_map "${_pair}")
endforeach()

iss_parse_install_set("${ISS_SCRIPT}" "${_var_map}" _iss_pairs)
if(_iss_pairs STREQUAL "")
  message(FATAL_ERROR "安装脚本 [Files] 段解析不出任何文件，核对失效")
endif()

# 脚本侧集合：目标相对路径 → 源文件绝对路径
set(_iss_targets "")
set(_iss_source "")
set(_iss_pairs_sorted "")
# ⚠️ 逐行剥离，而不是按 \n 拆成 CMake 列表：
#    路径里**允许**含分号（Windows 合法文件名），
#    按 \n 拆成列表时含分号的条目会被拆散（实测：
#    list(GET _kv 1) 静默取到错的一段 → 源路径与目标路径错配）。
set(_rest_pairs "${_iss_pairs}")
while(NOT _rest_pairs STREQUAL "")
  string(FIND "${_rest_pairs}" "\n" _pnl)
  if(_pnl EQUAL -1)
    set(_pair "${_rest_pairs}")
    set(_rest_pairs "")
  else()
    string(SUBSTRING "${_rest_pairs}" 0 ${_pnl} _pair)
    math(EXPR _pafter "${_pnl} + 1")
    string(SUBSTRING "${_rest_pairs}" ${_pafter} -1 _rest_pairs)
  endif()
  if(_pair STREQUAL "")
    continue()
  endif()
  # 源与目标用 0x1E 分隔（不是 '|'：Windows 路径允许含 '|'）
  string(REPLACE "" ";" _kv "${_pair}")
  list(LENGTH _kv _kv_len)
  if(NOT _kv_len EQUAL 2)
    message(FATAL_ERROR "安装脚本解析出的条目非法：${_pair}")
  endif()
  # 路径里的分号在存进 CMake 列表前换成 0x1D，取出时还原
  list(GET _kv 0 _src)
  list(GET _kv 1 _dst)
  string(REPLACE ";" "" _src "${_src}")
  string(REPLACE ";" "" _dst "${_dst}")
  if(_dst IN_LIST _iss_targets)
    message(FATAL_ERROR "安装脚本有两个条目装到同一路径：${_dst}")
  endif()
  list(APPEND _iss_targets "${_dst}")
  # 路径与源文件**绑在一起**排序：两个独立列表各自 SORT 后不再一一对应
  # （实测踩过：排序后源文件与路径错位，vncconfig.exe 被配到了别的路径上）。
  #
  # ⚠️ 分隔符不能用 '='：Windows 路径**允许**含 '='（文件名或目录名），
  #    用 '=' 拼再按 '=' 拆会把路径截断（2026-12-25 独立审查实测）。
  #    这里用 0x1E —— 不是任何文件系统路径的合法字符。
  # 路径里的分号已在上面换成 0x1D（列表元素不能含分号），
  # 这里用 0x1E 把「目标路径 + 源路径」绑在一起排序。
  # ⚠️ 排序键必须**转小写**再排：Windows 文件系统大小写不敏感，
  #    {app}\BIN 与 {app}\bin 是同一个目录，但字面排序会让 BIN 排在 bin 之前，
  #    两边排序结果错位 → 「安装载荷与清单记录错位」误报。
  string(TOLOWER "${_dst}" _dst_sort)
  list(APPEND _iss_pairs_sorted "${_dst_sort}${_src}")
endwhile()
list(SORT _iss_pairs_sorted)

# 清单侧集合（records 是 'component|path|size|sha256|optional' 的 pipe 格式）
set(_manifest_paths "")
set(_manifest_required "")
foreach(_rec IN LISTS records)
  string(REPLACE "|" ";" _f "${_rec}")
  list(LENGTH _f _f_len)
  if(NOT _f_len EQUAL 5)
    message(FATAL_ERROR "清单记录格式非法：${_rec}")
  endif()
  list(GET _f 1 _p)
  list(GET _f 4 _opt)
  list(APPEND _manifest_paths "${_p}")
  if(_opt EQUAL 0)
    list(APPEND _manifest_required "${_p}")
  endif()
endforeach()
list(SORT _manifest_paths)

# 方向 A：脚本会装的每个文件，清单里必须登记
#
# ⚠️ 比较必须**大小写不敏感**：Windows 文件系统默认大小写不敏感，
#    {app}\BIN 和 {app}\bin 是**同一个目录** —— 但 Inno 的 DestDir 是字面路径，
#    装出来的文件路径就带着那个大小写，字面比较会误报 272 条
#    （2026-12-25 独立审查发现，实测确认）。
#    → 两侧都转小写再比。
set(_iss_targets_ci "")
foreach(_t IN LISTS _iss_targets)
  string(TOLOWER "${_t}" _tci)
  list(APPEND _iss_targets_ci "${_tci}")
endforeach()
set(_manifest_paths_ci "")
foreach(_p IN LISTS _manifest_paths)
  string(TOLOWER "${_p}" _pci)
  list(APPEND _manifest_paths_ci "${_pci}")
endforeach()
set(_manifest_required_ci "")
foreach(_p IN LISTS _manifest_required)
  string(TOLOWER "${_p}" _pci)
  list(APPEND _manifest_required_ci "${_pci}")
endforeach()
foreach(_dst IN LISTS _iss_targets_ci)
  if(NOT _dst IN_LIST _manifest_paths_ci)
    message(FATAL_ERROR "安装脚本与载荷清单不一致：脚本会安装 ${_dst}，但清单里没有登记 —— CI 的安装目录校验会把它误判成多余文件")
  endif()
endforeach()

# 方向 B：清单里的必装项，脚本必须真的会装
foreach(_p IN LISTS _manifest_required_ci)
  if(NOT _p IN_LIST _iss_targets_ci)
    message(FATAL_ERROR "安装脚本与载荷清单不一致：${_p} 在清单里是必装项，但安装脚本不会安装它 —— 会装不上")
  endif()
endforeach()

# 方向 C：[Icons] 段指向的 {app} 下文件，必须真的被装上去。
#   漏了这一条的场景：快捷方式指向一个 [Files] 段**没有**的文件。
#   典型例子是把 [Icons] 里的 FileName 改成 {app}\bin\NotExists.exe
#   —— 清单里没有它（不在 [Files] 里），但快捷方式仍会创建，
#   用户点开始菜单弹「找不到文件」。方向 A/B 都发现不了：
#   A 只看「脚本装的文件有没有登记」，B 只看「清单必装项有没有被装」。
#   （注：把 vncconfig.exe 从 [Files] 删掉这种，方向 B 就能拦住 ——
#   实测确认过。别把两条检查的覆盖范围写混。）
iss_parse_icon_targets("${ISS_SCRIPT}" _icon_targets)
# [Dirs] 段创建的目录 —— 官方允许快捷方式指向文件夹（示例 {app}\FolderName），
# 那种不需要 [Files] 段装。
iss_parse_dirs("${ISS_SCRIPT}" _dir_targets)
# 比较用的集合统一转小写：Windows 文件系统**大小写不敏感**，
# {app}\BIN 和 {app}\bin 是同一个目录，字面比较会误报。
set(_dir_targets_lower "")
foreach(_d IN LISTS _dir_targets)
  string(TOLOWER "${_d}" _dl)
  list(APPEND _dir_targets_lower "${_dl}")
endforeach()
foreach(_icon IN LISTS _icon_targets)
  string(TOLOWER "${_icon}" _icon_lower)
  # 判据：**看这个路径在不在 [Files] 或 [Dirs] 里**，而不是靠扩展名猜。
  #
  # ⚠️ 靠扩展名猜会同时造成两个方向的错（2026-12-25 独立审查发现，实测确认）：
  #   · {app}\bin\Missing（无扩展名的**文件**）→ 被当文件夹跳过 → **漏检**
  #     （快捷方式指向不存在的文件，没人拦）；
  #   · {app}\folder.name（带点的**文件夹**）→ 被当文件 → **误拦**
  #     （官方允许指向文件夹，这会卡住合法的安装脚本）。
  # Inno 的文件夹由 [Dirs] 段创建，所以问「[Dirs] 段里有没有它」才准。
  if(_icon_lower IN_LIST _dir_targets_lower)
    continue()
  endif()
  if(_icon_lower IN_LIST _iss_targets_ci)
    continue()
  endif()
  message(FATAL_ERROR "安装脚本不一致：开始菜单入口指向 ${_icon}，但 [Files] 段不会安装它、[Dirs] 段也不会创建它 —— 快捷方式会指向不存在的文件")
endforeach()

# 内容核对：清单记的大小/哈希，必须与脚本真正会拷的那个源文件一致。
# 两侧都按「目标路径」排序后一一对应（不能靠构造顺序对齐：
# 清单里 WPF 项在前面、被控端项在后面追加，顺序本就不同）。
list(LENGTH records _rec_count)
list(LENGTH _iss_targets _tgt_count)
if(NOT _rec_count EQUAL _tgt_count)
  message(FATAL_ERROR "安装载荷数量对不上：清单 ${_rec_count} 项，安装脚本 ${_tgt_count} 项")
endif()
# 按 path 排 records（pipe 格式：component|path|size|sha256|optional）
set(_rec_sorted "")
foreach(_rec IN LISTS records)
  string(REPLACE "|" ";" _f "${_rec}")
  list(GET _f 1 _p)
  string(TOLOWER "${_p}" _p_sort)
  list(APPEND _rec_sorted "${_p_sort}${_rec}")
endforeach()
list(SORT _rec_sorted)
math(EXPR _last "${_tgt_count} - 1")
foreach(_i RANGE 0 ${_last})
  list(GET _iss_pairs_sorted ${_i} _kv)
  string(REPLACE "" ";" _pair2 "${_kv}")
  list(GET _pair2 0 _dst)
  list(GET _pair2 1 _src)
  # 还原路径里的分号（存进列表前换成了 0x1D）
  string(REPLACE "" ";" _dst "${_dst}")
  string(REPLACE "" ";" _src "${_src}")
  # 还原路径里的分号（存进列表前换成了 0x1D）
  string(REPLACE "" ";" _dst "${_dst}")
  string(REPLACE "" ";" _src "${_src}")
  list(GET _rec_sorted ${_i} _rkv)
  string(REPLACE "" ";" _rp2 "${_rkv}")
  list(GET _rp2 0 _rp)
  # 比较必须**大小写不敏感**（Windows 语义，见上面的排序键说明）
  string(TOLOWER "${_rp}" _rp_lower)
  string(TOLOWER "${_dst}" _dst_lower)
  if(NOT _rp_lower STREQUAL "${_dst_lower}")
    message(FATAL_ERROR "安装载荷与清单记录错位：清单 ${_rp}，脚本 ${_dst}")
  endif()
  list(GET _rp2 1 _rec)
  string(REPLACE "|" ";" _f "${_rec}")
  list(GET _f 2 _rs)
  list(GET _f 3 _rh)
  file(SIZE "${_src}" _actual_size)
  file(SHA256 "${_src}" _actual_hash)
  if(NOT "${_rs}" STREQUAL "${_actual_size}" OR NOT "${_rh}" STREQUAL "${_actual_hash}")
    message(FATAL_ERROR "安装载荷与清单记录不一致：${_dst}（源 ${_src}）大小/哈希与清单不符")
  endif()
endforeach()

# 输出成 JSON（records 是 pipe 中间格式，转成 JSON 对象数组）
set(_entries "")
foreach(_rec IN LISTS records)
  string(REPLACE "|" ";" _f "${_rec}")
  list(GET _f 0 _comp)
  list(GET _f 1 _p)
  list(GET _f 2 _sz)
  list(GET _f 3 _ha)
  list(GET _f 4 _opt)
  json_quote(qcomp "${_comp}")
  json_quote(qpath "${_p}")
  set(_one "{\"component\":${qcomp},\"optional\":${_opt},\"path\":${qpath},\"size\":${_sz},\"sha256\":\"${_ha}\"}")
  if(_entries STREQUAL "")
    set(_entries "${_one}")
  else()
    string(APPEND _entries ",\n    ${_one}")
  endif()
endforeach()
set(entries "${_entries}")
json_quote(qversion "${APP_VERSION}")
file(WRITE "${candidate}" "{\n  \"schema\": \"tupigvnc-installer-payload-manifest\",\n  \"schemaVersion\": 1,\n  \"appVersion\": ${qversion},\n  \"scope\": \"installer-file-inputs\",\n  \"files\": [\n    ${entries}\n  ]\n}\n")
message(STATUS "安装载荷清单: ${OUTPUT_FILE}")
