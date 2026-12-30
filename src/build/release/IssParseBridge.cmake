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

## 说明：这里原来还有 iss_parse_install_set / iss_parse_icon_targets /
## iss_parse_dirs 三个「兼容包装」函数，是迁移期为了让调用方不用改动而留的。
## 2026-12-30 复核：InstallerManifest.cmake 现在直接调 _iss_parser_run，
## 三个包装已无任何调用方，属死代码，已删除。
