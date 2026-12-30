# .iss 解析的 C# 桥接层。
#
# 原来的 iss_get / unix_glob_match / iss_parse_install_set /
# iss_parse_icon_targets / iss_parse_dirs 五个 CMake 函数已迁到
# IssParser.cs（C# 文件级脚本），这里保留同名函数作为**兼容包装**：
# 调用方（InstallerManifest.cmake 的核对逻辑）无需改动。
#
# 为什么加这一层而不是直接改调用方：核对逻辑（方向 A/B/C、大小写归一、
# 排序配对、哈希比对）本身是对的、也有历史回归，一起重写风险大。
# 只替换「解析」这一段，验收判据是解析输出与旧实现逐条一致。
#
# 不变量：解析失败（脚本里有无法静态判定的写法）必须整体失败，
# 不允许返回部分结果——否则核对会基于残缺集合给出错误的「一致」结论。

set(_ISS_PARSER_SCRIPT "${CMAKE_CURRENT_LIST_DIR}/IssParser.cs")

# 找到仓库自带 dotnet（不依赖 PATH）。
function(_iss_parser_dotnet out_exe repo_root)
  set(_exe "${repo_root}/third_party/dotnet/dotnet.exe")
  if(NOT EXISTS "${_exe}")
    message(FATAL_ERROR "缺少仓库自带 dotnet: ${_exe}")
  endif()
  set(${out_exe} "${_exe}" PARENT_SCOPE)
endfunction()

# 运行 C# 解析器，产出 JSON 文件。参数：
#   iss_script  安装脚本
#   var_map     CMake 列表，每项 "NAME=/abs/path"
#   out_json    输出 JSON 路径
function(_iss_parser_run iss_script var_map out_json mode)
  get_filename_component(_repo "${CMAKE_CURRENT_LIST_DIR}/../../.." ABSOLUTE)
  _iss_parser_dotnet(_dotnet "${_repo}")
  # 变量映射落到临时文件（C# 侧读它还原 {#VAR}）。
  # 用 .txt 而不是 .cmake：内容里可能有分号，CMake 变量传递会被拆。
  string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _nonce)
  set(_varmap_file "${out_json}.varmap-${_nonce}.txt")
  set(_content "")
  foreach(_item IN LISTS var_map)
    string(APPEND _content "${_item}\n")
  endforeach()
  file(WRITE "${_varmap_file}" "${_content}")
  # dotnet 的临时目录与缓存必须指到项目内（CI 不经过 build.cmd）
  file(MAKE_DIRECTORY "${_repo}/logs/cache/dotnet/cli-home")
  file(MAKE_DIRECTORY "${_repo}/logs/cache/nuget/packages")
  file(MAKE_DIRECTORY "${_repo}/logs/cache/build-temp")
  execute_process(
    COMMAND "${CMAKE_COMMAND}" -E env
      "DOTNET_CLI_HOME=${_repo}/logs/cache/dotnet/cli-home"
      "NUGET_PACKAGES=${_repo}/logs/cache/nuget/packages"
      "TEMP=${_repo}/logs/cache/build-temp"
      "TMP=${_repo}/logs/cache/build-temp"
      "ISS_PARSE_MODE=${mode}"
      "${_dotnet}" run --file "${_ISS_PARSER_SCRIPT}" --
      "${iss_script}" "${_varmap_file}" "${out_json}"
    RESULT_VARIABLE _result)
  file(REMOVE "${_varmap_file}")
  if(NOT _result STREQUAL "0")
    message(FATAL_ERROR "安装脚本解析失败（IssParser 退出码 ${_result}）")
  endif()
endfunction()

# 兼容包装：返回 "源\x1E目标\n" 的多行文本（与旧实现同格式）
function(iss_parse_install_set iss_script var_map out_text)
  string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _nonce)
  set(_json "${CMAKE_CURRENT_BINARY_DIR}/iss-parse-${_nonce}.json")
  _iss_parser_run("${iss_script}" "${var_map}" "${_json}" "all")
  file(READ "${_json}" _doc)
  string(JSON _count LENGTH "${_doc}" pairs)
  set(_pairs "")
  if(_count GREATER 0)
    math(EXPR _last "${_count} - 1")
    foreach(_i RANGE 0 ${_last})
      string(JSON _src GET "${_doc}" pairs ${_i} source)
      string(JSON _dst GET "${_doc}" pairs ${_i} target)
      # 目标路径统一用 / 分隔（与旧实现一致：DestDir 里已转 /）。
      # 源与目标用 0x1E（记录分隔符）拼接：它不会出现在任何 Windows 路径里。
      # 用 string(ASCII 30) 生成，不写 "\x1e"——CMake 不认 \x 转义。
      string(ASCII 30 _sep)
      string(APPEND _pairs "${_src}${_sep}${_dst}\n")
    endforeach()
  endif()
  file(REMOVE "${_json}")
  set(${out_text} "${_pairs}" PARENT_SCOPE)
endfunction()

# 兼容包装：返回 {app} 下的快捷方式目标列表
function(iss_parse_icon_targets iss_script out_targets)
  string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _nonce)
  set(_json "${CMAKE_CURRENT_BINARY_DIR}/iss-icons-${_nonce}.json")
  _iss_parser_run("${iss_script}" "" "${_json}" "icons")
  file(READ "${_json}" _doc)
  string(JSON _count LENGTH "${_doc}" icons)
  set(_targets "")
  if(_count GREATER 0)
    math(EXPR _last "${_count} - 1")
    foreach(_i RANGE 0 ${_last})
      string(JSON _item GET "${_doc}" icons ${_i})
      list(APPEND _targets "${_item}")
    endforeach()
  endif()
  file(REMOVE "${_json}")
  set(${out_targets} "${_targets}" PARENT_SCOPE)
endfunction()

# 兼容包装：返回 {app} 下创建的目录列表
function(iss_parse_dirs iss_script out_dirs)
  string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef _nonce)
  set(_json "${CMAKE_CURRENT_BINARY_DIR}/iss-dirs-${_nonce}.json")
  _iss_parser_run("${iss_script}" "" "${_json}" "dirs")
  file(READ "${_json}" _doc)
  string(JSON _count LENGTH "${_doc}" dirs)
  set(_dirs "")
  if(_count GREATER 0)
    math(EXPR _last "${_count} - 1")
    foreach(_i RANGE 0 ${_last})
      string(JSON _item GET "${_doc}" dirs ${_i})
      list(APPEND _dirs "${_item}")
    endforeach()
  endif()
  file(REMOVE "${_json}")
  set(${out_dirs} "${_dirs}" PARENT_SCOPE)
endfunction()
