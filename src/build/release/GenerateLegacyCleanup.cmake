# 每次构建自动生成旧文件清理清单（LegacyCleanup.iss）。
#
# 输入：
#   FINGERPRINTS  仓库内维护的历代旧文件指纹库（src/build/release/LegacyFingerprints.json）
#   WPF_MANIFEST  本轮实际发布的 WPF 清单（stage/WpfManifest.json）
# 输出：
#   OUTPUT        供 tigervnc.iss.in #include 的 Pascal 片段
#
# 不变量：只有「本轮不再发布」且「路径和 SHA256 都与仓库原件一致」的旧文件才生成
# 删除指令。仍然发布中的路径一律跳过；指纹库本身缺失或格式非法时直接失败，不生成
# 空清单蒙混过关。生成内容会被编译进安装程序，安装时无法被外部修改。
cmake_minimum_required(VERSION 3.19)
foreach(var FINGERPRINTS WPF_MANIFEST OUTPUT)
  if(NOT DEFINED ${var} OR "${${var}}" STREQUAL "")
    message(FATAL_ERROR "缺少参数 ${var}")
  endif()
  if(IS_SYMLINK "${${var}}")
    message(FATAL_ERROR "拒绝链接路径: ${${var}}")
  endif()
endforeach()
if(NOT EXISTS "${FINGERPRINTS}" OR NOT EXISTS "${WPF_MANIFEST}")
  message(FATAL_ERROR "缺少输入文件: ${FINGERPRINTS} / ${WPF_MANIFEST}")
endif()

file(READ "${FINGERPRINTS}" fingerprints)
file(READ "${WPF_MANIFEST}" wpf)
string(JSON fp_schema GET "${fingerprints}" schema)
if(NOT fp_schema STREQUAL "tupigvnc-legacy-fingerprints")
  message(FATAL_ERROR "旧文件指纹库格式不符: ${fp_schema}")
endif()
string(JSON wpf_schema ERROR_VARIABLE wpf_err GET "${wpf}" schema)
if(wpf_err OR NOT wpf_schema STREQUAL "tupigvnc-wpf-publish-manifest")
  message(FATAL_ERROR "WPF 清单格式不符")
endif()

# 本轮仍会安装的路径集合。
set(shipped "")
string(JSON wpf_count LENGTH "${wpf}" files)
math(EXPR wpf_last "${wpf_count} - 1")
foreach(i RANGE 0 ${wpf_last})
  string(JSON path GET "${wpf}" files ${i} path)
  list(APPEND shipped "${path}")
endforeach()

set(calls "")
string(JSON count LENGTH "${fingerprints}" entries)
math(EXPR last "${count} - 1")
set(kept 0)
set(removed 0)
# 同一个路径可能有多条历史形态的指纹（同一个文件在不同版本里的不同内容）。
# 必须**按路径合并成一次调用**，理由：
#   · 逐条调用时，第一条形态不匹配就会打「已被修改，保留」的日志，
#     哪怕后面的形态匹配、文件最终会被删掉——日志误导（2026-12-19 复核发现）。
#   · 合并后语义才准确：「与**任何**一条历史指纹都不匹配，才保留」。
#
# 实现：单趟遍历，按路径累积 sha。
#
# ⚠️ 关键坑：CMake 的 list 用 ';' 分隔元素，list(APPEND) 时**含 ';' 的字符串
# 会被当成多个元素**。所以 sha 列表不能用 ';' 存——实测会把
# "aaa;bbb" 拆成两个 list 元素，list(GET idx) 取到的就只有前半截
# （表现：多形态文件只输出 1 个 sha，sha 总数对不上条目数）。
# 这里用 '|' 作内部分隔：sha 是纯十六进制、路径不含 '|', 两者都不会撞上。
set(uniq_paths "")
set(uniq_shas "")
foreach(i RANGE 0 ${last})
  string(JSON path GET "${fingerprints}" entries ${i} path)
  string(JSON sha GET "${fingerprints}" entries ${i} sha256)
  string(JSON component GET "${fingerprints}" entries ${i} component)
  # 路径必须以 bin/ 或 lib/ 开头，且任何一段都不能是 . 或 ..（否则会逃出安装目录）。
  if(NOT path MATCHES "^(bin|lib)/[A-Za-z0-9_+-][A-Za-z0-9._+-]*(/[A-Za-z0-9_+-][A-Za-z0-9._+-]*)*$"
     OR path MATCHES "(^|/)\\.\\.?(/|$)" OR path MATCHES "[\\\\;|]")
    message(FATAL_ERROR "旧文件路径非法: ${path}")
  endif()
  # 不变量：用户数据目录（User、logs、早期误写在 bin 下的同两个目录）
  # 永远不属于产品文件，任何情况下都不允许出现在清理清单里——即使有人
  # 手工把条目加进指纹库。这里直接拒绝，不依赖调用方自觉。
  if(path MATCHES "^(bin|lib)/(User|logs)(/|$)" OR path MATCHES "^(bin|lib)/[^/]*\\.(log|dat)$")
    message(FATAL_ERROR "旧文件清单不得包含用户数据: ${path}")
  endif()
  string(LENGTH "${sha}" sha_len)
  if(NOT sha_len EQUAL 64 OR NOT sha MATCHES "^[0-9a-f]+$")
    message(FATAL_ERROR "旧文件指纹非法: ${path}")
  endif()
  if(path IN_LIST shipped)
    math(EXPR kept "${kept} + 1")
    continue()
  endif()
  if(NOT component MATCHES "^legacy-[a-z-]+$")
    message(FATAL_ERROR "旧文件组件名非法: ${component}")
  endif()
  # 追加到该路径的 sha 列表（同一 sha 只记一次；用分隔符包裹做精确匹配）
  list(FIND uniq_paths "${path}" idx)
  if(idx LESS 0)
    list(APPEND uniq_paths "${path}")
    list(APPEND uniq_shas "${sha}")
  else()
    list(GET uniq_shas ${idx} cur)
    if(NOT "|${cur}|" MATCHES "\\|${sha}\\|")
      string(APPEND cur "|${sha}")
      set(new_shas "")
      list(LENGTH uniq_shas n_shas)
      math(EXPR last_shas "${n_shas} - 1")
      foreach(k RANGE 0 ${last_shas})
        list(GET uniq_shas ${k} v)
        if(k EQUAL idx)
          set(v "${cur}")
        endif()
        list(APPEND new_shas "${v}")
      endforeach()
      set(uniq_shas ${new_shas})
    endif()
  endif()
endforeach()

# 按路径输出调用：同一个路径只出现一次，带上它全部历史形态的 sha
list(LENGTH uniq_paths n_paths)
math(EXPR last_path "${n_paths} - 1")
foreach(idx RANGE 0 ${last_path})
  list(GET uniq_paths ${idx} p)
  list(GET uniq_shas ${idx} shalist)
  string(REPLACE "/" "\\" winpath "${p}")
  string(REPLACE "|" "', '" shas_pascal "${shalist}")
  list(APPEND calls "  RemoveLegacySatellite('${winpath}', ['${shas_pascal}']);")
  math(EXPR removed "${removed} + 1")
endforeach()

list(JOIN calls "\n" body)
set(header "{ 由构建自动生成，勿手改。本轮清理 ${removed} 项，仍在发布 ${kept} 项。 }\n")
file(WRITE "${OUTPUT}" "${header}procedure RemoveLegacyFiles();\nbegin\n${body}\nend;\n")
file(SHA256 "${OUTPUT}" out_hash)
message(STATUS "旧文件清理清单: ${OUTPUT}（清理 ${removed} 项，保留 ${kept} 项，SHA256 ${out_hash}）")
