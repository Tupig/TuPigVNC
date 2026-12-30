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

# 从一行里取形如 Key: "value" 或 Key: value 的参数值。
#
# ⚠️ 不能用「一条正则扫整个行」：Inno 的参数值有两种写法（带引号 / 不带），
#    而且带引号的值里可能有连续引号（Parameters: """{app}\README.rst"""）。
#    逐个正则扫会让「取 Parameters」把后面的参数边界吃掉。
#
# 正确做法：先把整行按分号切成参数（Inno 的参数分隔符就是分号，
#    但值里的分号会被引号保护），再在每个参数里找 Key: value。
function(iss_get line key out_value)
  set(${out_value} "" PARENT_SCOPE)
  # Inno 的参数语法：Key: value，参数之间用分号分隔。
  # 值有两种写法：带引号 "..."、不带引号 ignoreversion；
  # 还有 """...""" 表示值本身是 "..."（首尾各带一个引号）。
  #
  # 【为什么按分隔符切分，而不是一条正则扫整行】
  # 2026-12-25 实测踩了四轮：
  #   · 只认带引号的值 → `Flags: ignoreversion` 取不到；
  #   · 取 FileName 会误命中 IconFilename 的尾部；
  #   · 按 ';' 切分 → 调用方已把分号换成 0x1F，切不开，整行成一个参数；
  #   · 正则带 $ 锚点 → CMake 的多行语义下锚点行为不符合预期。
  # 切分 + 逐段匹配是最直白的做法，语义一目了然。
  #
  # 参数名大小写不敏感（Inno 的规定）：官方文档写 Filename，
  # 脚本里写 FileName，两者都合法。
  string(TOLOWER "${key}" _key_lower)
  # 调用方把分号换成了 0x1F，这里按 0x1F 切
  string(REPLACE "" "" _line "${line}")
    # ---- 切分参数：引号内的分号是值的内容，引号外的分号才是分隔符 ----
  #
  # 三种取值写法（Inno 官方）：
  #   · "..."        普通引号 → 值是引号内的内容
  #   · """..."""    三引号   → 值是 "内容"（**内容自带一对引号**）
  #   · 无引号       → 值就是原文
  #
  # 实现：逐段扫。引号外遇到分号 → 切一个参数；
  #       引号外遇到引号 → 进入引号态，把引号内的内容原样收进当前参数；
  #       引号态遇到结束引号 → 退出引号态。
  # 三引号：进引号态时先认出 """，把内容取出来后**显式补上一对引号**。
  set(_segments "")
  set(_cur "")
  set(_rest "${_line}")
  set(_in_quote FALSE)
  while(NOT _rest STREQUAL "")
    if(_in_quote)
      # 引号内：到下一个引号为止的内容，原样保留
      string(FIND "${_rest}" "\"" _pos)
      if(_pos EQUAL -1)
        set(_cur "${_cur}${_rest}")
        set(_rest "")
      else()
        string(SUBSTRING "${_rest}" 0 ${_pos} _chunk)
        set(_cur "${_cur}${_chunk}")
        math(EXPR _end "${_pos} + 1")
        string(SUBSTRING "${_rest}" ${_end} -1 _rest)
        set(_in_quote FALSE)
      endif()
    else()
      # 引号外：找下一个引号或分号
      string(FIND "${_rest}" "\"" _qpos)
      string(FIND "${_rest}" ";" _spos)
      if(_qpos EQUAL -1 AND _spos EQUAL -1)
        set(_cur "${_cur}${_rest}")
        set(_rest "")
      elseif(_spos EQUAL -1 OR (_qpos GREATER -1 AND _qpos LESS _spos))
        # 下一个是引号
        string(SUBSTRING "${_rest}" 0 ${_qpos} _chunk)
        set(_cur "${_cur}${_chunk}")
        math(EXPR _end "${_qpos} + 1")
        string(SUBSTRING "${_rest}" ${_end} -1 _rest)
        # 三引号判定：官方写法是 Parameters: """内容"""，
        # 值的语义是 "内容"（**自带一对引号**）。
        #
        # 用正则一次取走整个三引号段：匹配 "" 后跟任意内容再跟 ""。
        # 内容里若含引号，官方靠 "" 转义，这里不还原转义（真实脚本没用到）。
        if(_rest MATCHES "^\"\"\"(.*)\"\"\"")
          set(_cur "${_cur}\"${CMAKE_MATCH_1}\"")
          string(LENGTH "${_rest}" _rlen)
          math(EXPR _rpos 0)
          # 匹配掉的长度：3 + 内容长度 + 3
          math(EXPR _consumed 6)
          string(LENGTH "${CMAKE_MATCH_1}" _clen)
          math(EXPR _consumed "${_consumed} + ${_clen}")
          string(SUBSTRING "${_rest}" ${_consumed} -1 _rest)
        else()
          set(_in_quote TRUE)
        endif()
      else()
        # 下一个是分号 → 参数分隔（**引号外**的分号才是分隔符）
        string(SUBSTRING "${_rest}" 0 ${_spos} _chunk)
        set(_cur "${_cur}${_chunk}")
        # ⚠️ 值里可能含分号（Windows 路径允许），但 CMake 列表用分号分隔，
        #    直接 append 会被拆成多个元素（实测 `Source: "a;b.txt"` 取到 `a`）。
        #    → 存进列表前把值里的分号换成 0x1D，取用时再换回来。
        string(REPLACE ";" "" _cur_seg "${_cur}")
        list(APPEND _segments "${_cur_seg}")
        set(_cur "")
        math(EXPR _end "${_spos} + 1")
        string(SUBSTRING "${_rest}" ${_end} -1 _rest)
      endif()
    endif()
  endwhile()
  string(REPLACE ";" "" _cur_seg "${_cur}")
  list(APPEND _segments "${_cur_seg}")
  foreach(_part IN LISTS _segments)
    # 还原值里的分号（见上面 append 处的说明）
    string(REPLACE "" ";" _part "${_part}")
    string(STRIP "${_part}" _part)
    # 参数名与冒号之间
    if(NOT _part MATCHES "^([^:]+):[ \t]*(.*)$")
      continue()
    endif()
    set(_pname "${CMAKE_MATCH_1}")
    set(_pval "${CMAKE_MATCH_2}")
    string(TOLOWER "${_pname}" _pname_lower)
    if(NOT _pname_lower STREQUAL "${_key_lower}")
      continue()
    endif()
    # 取值：带引号 / 三引号 / 不带引号
    string(STRIP "${_pval}" _pval)
    if(_pval MATCHES "^\"\"\"(.*)\"\"\"$")
      set(${out_value} "\"${CMAKE_MATCH_1}\"" PARENT_SCOPE)
    elseif(_pval MATCHES "^\"(.*)\"$")
      set(${out_value} "${CMAKE_MATCH_1}" PARENT_SCOPE)
    else()
      set(${out_value} "${_pval}" PARENT_SCOPE)
    endif()
    return()
  endforeach()
endfunction()

# Unix 风格通配匹配 —— Inno 的 Excludes 用的就是这一套（官方文档：
# 「a simple Unix-style pattern matching routine is used for Excludes.
#  Dots in the pattern are always significant, thus *.* will not exclude
#  a file with no extension」）。所以不能拿 file(GLOB) 展开排除项，
#  那是 Windows 通配符语义，两者在点号上结论相反。
function(unix_glob_match pattern text out_result)
  set(p "${pattern}")
  foreach(ch . + "(" ")" "[" "]" "^" "$" "|")
    string(REPLACE "${ch}" "\\${ch}" p "${p}")
  endforeach()
  string(REPLACE "?" "." p "${p}")
  string(REPLACE "*" ".*" p "${p}")
  string(TOLOWER "${p}" p)
  string(TOLOWER "${text}" t)
  if(t MATCHES "^${p}$")
    set(${out_result} TRUE PARENT_SCOPE)
  else()
    set(${out_result} FALSE PARENT_SCOPE)
  endif()
endfunction()

# 解析 .iss 的 [Icons] 段，取出所有指向 {app} 下产品的 FileName。
#
# 【不变量】[Icons] 段里每个 FileName 指向 {app} 下的文件，
# 那个文件**必须**由 [Files] 段装上去（也就是必须在载荷清单里）。
# 否则快捷方式会指向一个不存在的文件 —— 用户点开始菜单里的
# 「被控端设置」弹「找不到文件」。
#
# 官方语义依据（ISetup.chm 的 [Icons] 段）：Filename 是快捷方式指向的
# 命令行文件名，通常以目录常量开头；{app} 下的文件由 [Files] 段安装。
# {sys} / {uninstallexe} / URL 这类不归 [Files] 管，不参与核对。
function(iss_parse_icon_targets iss_script out_targets)
  file(READ "${iss_script}" text)
  string(REPLACE "\r\n" "\n" text "${text}")
  string(REPLACE "\r" "\n" text "${text}")
  string(REGEX REPLACE "\n[ \t]*;[^\n]*" "\n" text "${text}")
  string(REGEX REPLACE "^[ \t]*;[^\n]*" "" text "${text}")
  # ⚠️ **不要预先把分号换成 0x1F**（2026-12-25 实测踩到）：
  #    那样 foreach(line IN LISTS lines) 才拆得开，但替换是**无差别**的 ——
  #    引号内的分号也被换掉，于是 iss_get 收到时已经分不清
  #    「引号内的分号」和「参数分隔符」，合法路径里的分号会被当成参数边界。
  #    （实测 Source: "a;b.txt" 取到 a —— Inno 本身接受这种写法。）
  #    → 改成**逐行剥离**：行原文直接交给 iss_get，引号内的分号原样保留。
  #
  # 逐行剥离的实现：CMake 列表元素不能含分号，所以不能用 IN LISTS 拆行；
  # 这里用「反复剥掉第一行」的方式，每行的内容是**原样**的。
  set(targets "")
  set(in_icons FALSE)
  set(_rest "${text}")
  while(NOT _rest STREQUAL "")
    string(FIND "${_rest}" "\n" _nl)
    if(_nl EQUAL -1)
      set(line "${_rest}")
      set(_rest "")
    else()
      string(SUBSTRING "${_rest}" 0 ${_nl} line)
      math(EXPR _after "${_nl} + 1")
      string(SUBSTRING "${_rest}" ${_after} -1 _rest)
    endif()
    if(line MATCHES "^\\[([A-Za-z]+)\\]")
      # ⚠️ 段名大小写不敏感（Inno 官方语义，实测确认）：
      #    ISCC 接受小写的 [files] / [icons] / [dirs] 并照常安装
      #    （实测：Source: "src/*" 在 [files] 段里编译通过、文件照装）。
      #    解析器只认大写的话，会**漏掉整个段** → 算出的安装集合偏小 →
      #    静态核对给出错误的「一致」结论。
      string(TOLOWER "${CMAKE_MATCH_1}" _seg_lower)
      if(_seg_lower STREQUAL "icons")
        set(in_icons TRUE)
      else()
        set(in_icons FALSE)
      endif()
      continue()
    endif()
    if(NOT in_icons)
      continue()
    endif()
    string(STRIP "${line}" line)
    if(line STREQUAL "" OR line MATCHES "^;")
      continue()
    endif()
    if(NOT line MATCHES "^Name:[ \t]*")
      message(FATAL_ERROR "安装脚本 [Icons] 段有无法解析的行：${line}")
    endif()
    iss_get("${line}" "Filename" fname)
    if(fname STREQUAL "")
      message(FATAL_ERROR "安装脚本 [Icons] 段的 Name 行缺少 Filename：${line}")
    endif()
    # IconFilename 也收集：它指向自定义图标文件，官方示例是
    # 「IconFilename : "{app}\myicon.ico"」——这个文件同样要装上，
    # 否则开始菜单里的图标显示不出来。
    # ⚠️ 官方文档**没有**明文写「IconFilename 必须由 [Files] 安装」，
    #    所以这是我们的一致性要求，不是 Inno 的强制语义；
    #    注释写清楚，别当成官方规定。
    iss_get("${line}" "IconFilename" ifname)
    set(_cands "")
    list(APPEND _cands "${fname}")
    if(NOT "${ifname}" STREQUAL "")
      list(APPEND _cands "${ifname}")
    endif()
    foreach(_cand IN LISTS _cands)
      # 只核对 {app} 下的产品文件；{sys} / {uninstallexe} / URL 不归 [Files] 管
      if(NOT _cand MATCHES "^[{]app[}]")
        continue()
      endif()
      string(REGEX REPLACE "^[{]app[}]" "" rel "${_cand}")
      string(REGEX REPLACE "^[/\\]" "" rel "${rel}")
      string(REPLACE "\\" "/" rel "${rel}")
      list(APPEND targets "${rel}")
    endforeach()

  endwhile()
  set(${out_targets} "${targets}" PARENT_SCOPE)
endfunction()

# 解析 .iss 的 [Files] 段，得到安装器**实际会拷贝**的「源文件|目标相对路径」集合。
#   var_map : 换行分隔的 "变量名=绝对路径"，把 {#VAR} 还原成真实源路径
#   out_text: 换行分隔的 "源文件绝对路径|目标相对路径"
#
# 官方语义依据（ISetup.chm 的 [Files] 段）：
#   · Source 的通配符不跨目录分隔符（`bin\*` 只匹配 bin 下的文件，不含子目录）；
#   · Excludes 是 Unix 风格，点号有意义；
#   · Excludes 不以反斜杠开头时，匹配路径名的末尾。
#   · DestName 可改安装后的文件名。
# 任何无法静态判定文件集合的写法（条件安装、递归子目录、外部文件、
# 跳过不存在的源、带路径的排除模式）一律报错停下，不放行没核对过的脚本。
# 解析 .iss 的 [Dirs] 段，取出所有位于 {app} 下的目录名。
#
# 【为什么需要它】方向 C 要判断「快捷方式指向的是文件还是文件夹」，
# 不能只靠「有没有扩展名」猜 —— 那会同时造成漏检和误拦：
#   · {app}\bin\Missing（无扩展名的**文件**）→ 被当成文件夹跳过 → 漏检；
#   · {app}\folder.name（带点的**文件夹**）  → 被当成文件 → 误拦。
# 而 Inno 的文件夹是由 [Dirs] 段创建的（不是 [Files]），
# 所以判据应该是「这个路径在 [Dirs] 段里吗」。
#
# {sys} / {userappdata} 等非 {app} 下的目录不参与核对（不归 [Files]/[Dirs] 管）。
function(iss_parse_dirs iss_script out_dirs)
  file(READ "${iss_script}" text)
  string(REPLACE "\r\n" "\n" text "${text}")
  string(REPLACE "\r" "\n" text "${text}")
  string(REGEX REPLACE "\n[ \t]*;[^\n]*" "\n" text "${text}")
  string(REGEX REPLACE "^[ \t]*;[^\n]*" "" text "${text}")

  set(dirs "")
  set(in_dirs FALSE)
  set(_rest "${text}")
  while(NOT _rest STREQUAL "")
    string(FIND "${_rest}" "\n" _nl)
    if(_nl EQUAL -1)
      set(line "${_rest}")
      set(_rest "")
    else()
      string(SUBSTRING "${_rest}" 0 ${_nl} line)
      math(EXPR _af "${_nl} + 1")
      string(SUBSTRING "${_rest}" ${_af} -1 _rest)
    endif()
    if(line MATCHES "^\\[([A-Za-z]+)\\]")
      # ⚠️ 段名大小写不敏感（Inno 官方语义，实测确认）：
      #    ISCC 接受小写的 [files] / [icons] / [dirs] 并照常安装
      #    （实测：Source: "src/*" 在 [files] 段里编译通过、文件照装）。
      #    解析器只认大写的话，会**漏掉整个段** → 算出的安装集合偏小 →
      #    静态核对给出错误的「一致」结论。
      string(TOLOWER "${CMAKE_MATCH_1}" _seg_lower)
      if(_seg_lower STREQUAL "dirs")
        set(in_dirs TRUE)
      else()
        set(in_dirs FALSE)
      endif()
      continue()
    endif()
    if(NOT in_dirs)
      continue()
    endif()
    string(STRIP "${line}" line)
    if(line STREQUAL "" OR line MATCHES "^;")
      continue()
    endif()
    if(NOT line MATCHES "^Name:[ \t]*")
      message(FATAL_ERROR "安装脚本 [Dirs] 段有无法解析的行：${line}")
    endif()
    iss_get("${line}" "Name" dname)
    if(dname STREQUAL "")
      message(FATAL_ERROR "安装脚本 [Dirs] 段的 Name 行缺少 Name：${line}")
    endif()
    if(NOT dname MATCHES "^[{]app[}]")
      continue()
    endif()
    string(REGEX REPLACE "^[{]app[}]" "" rel "${dname}")
    string(REGEX REPLACE "^[/\\]" "" rel "${rel}")
    string(REPLACE "\\" "/" rel "${rel}")
    list(APPEND dirs "${rel}")
  endwhile()
  set(${out_dirs} "${dirs}" PARENT_SCOPE)
endfunction()

function(iss_parse_install_set iss_script var_map out_text)
  if(NOT EXISTS "${iss_script}")
    message(FATAL_ERROR "找不到安装脚本：${iss_script}")
  endif()
  file(READ "${iss_script}" text)
  string(REPLACE "\r\n" "\n" text "${text}")
  string(REPLACE "\r" "\n" text "${text}")
  # 分号是 CMake 列表分隔符，先换成不可见的单元分隔符；
  # 所有参数提取都用正则，不依赖按分号拆列表，因此不影响解析。
  # 先把整行注释去掉（Inno 里 ';' 开头就是注释）。
  # 必须在换分号之前做：分号一旦被换成 0x1F，注释判断就失效了。
  string(REGEX REPLACE "\n[ \t]*;[^\n]*" "\n" text "${text}")
  string(REGEX REPLACE "^[ \t]*;[^\n]*" "" text "${text}")
  # ⚠️ **不要预先把分号换成 0x1F**（2026-12-25 实测踩到）：
  #    那样 foreach(line IN LISTS lines) 才拆得开，但替换是**无差别**的 ——
  #    引号内的分号也被换掉，iss_get 就分不清引号内外，
  #    合法路径里的分号会被当成参数边界（实测 Source: "a;b.txt" 取到 a）。
  #    → 改成**逐行剥离**，行原文直接交给 iss_get。
  set(pairs "")
  set(in_files FALSE)
  set(_rest "${text}")
  while(NOT _rest STREQUAL "")
    string(FIND "${_rest}" "\n" _nl)
    if(_nl EQUAL -1)
      set(line "${_rest}")
      set(_rest "")
    else()
      string(SUBSTRING "${_rest}" 0 ${_nl} line)
      math(EXPR _after "${_nl} + 1")
      string(SUBSTRING "${_rest}" ${_after} -1 _rest)
    endif()
    if(line MATCHES "^\\[([A-Za-z]+)\\]")
      # ⚠️ 段名大小写不敏感（Inno 官方语义，实测确认）：
      #    ISCC 接受小写的 [files] / [icons] / [dirs] 并照常安装
      #    （实测：Source: "src/*" 在 [files] 段里编译通过、文件照装）。
      #    解析器只认大写的话，会**漏掉整个段** → 算出的安装集合偏小 →
      #    静态核对给出错误的「一致」结论。
      string(TOLOWER "${CMAKE_MATCH_1}" _seg_lower)
      if(_seg_lower STREQUAL "files")
        set(in_files TRUE)
      else()
        set(in_files FALSE)
      endif()
      continue()
    endif()
    if(NOT in_files)
      continue()
    endif()
    string(STRIP "${line}" line)
    if(line STREQUAL "" OR line MATCHES "^;")
      continue()
    endif()
    if(NOT line MATCHES "^Source:[ \t]*")
      message(FATAL_ERROR "安装脚本 [Files] 段有无法解析的行：${line}")
    endif()
    # 会改变「装哪些文件」的参数 → 静态核对不了。
    # 注意：Flags 本身**不**拦截（ignoreversion / isreadme 之类不影响文件集合），
    # 只拦截其中真正改变集合的那几个标志（见下）。
    #
    # ⚠️ 必须用 iss_get **逐个取参数**，不能用整行正则扫：
    #    正则要求参数名前是行首或空格，但 Inno 允许 `Source: "x";Tasks: server`
    #    这样紧跟分号写法 —— 2026-12-25 实测：旧正则检不出，会被当成
    #    「无条件安装」放行，静态核对就失效了。
    foreach(bad Tasks Components Check SinceVersion UnlessVersion)
      iss_get("${line}" "${bad}" _badval)
      if(NOT "${_badval}" STREQUAL "")
        message(FATAL_ERROR "安装脚本 [Files] 段用了 ${bad} 参数，无法静态核对安装载荷：${line}")
      endif()
    endforeach()
    # Flags 里影响集合的选项
    iss_get("${line}" "Flags" _flags)
    # ⚠️ 标志名必须**大小写不敏感**地判定（2026-12-25 独立审查发现，
    #    实测 ISCC 确认）：
    #    Inno 的标志名不区分大小写 —— 实测 `Flags: ignoreversion RECURSESUBDIRS`
    #    编译通过，**而且真的递归收集了子目录**（ISCC 输出里能看到
    #    src\sub\child.txt 被 Compressing）。
    #    原来这里用区分大小写的正则找小写 `recursesubdirs` → 大写写法漏检
    #    → 解析出的文件集合比实际少 → 静态核对悄悄失效。
    #    修法：取到 Flags 后先整体转小写再匹配。
    string(TOLOWER "${_flags}" _flags_lower)
    foreach(flag recursesubdirs dontcopy external download skipifsourcedoesntexist)
      if(_flags_lower MATCHES "(^| )${flag}( |$)")
        message(FATAL_ERROR "安装脚本 [Files] 段用了 ${flag} 标志，无法静态核对安装载荷：${line}")
      endif()
    endforeach()

    iss_get("${line}" "Source" src)
    iss_get("${line}" "DestDir" dest)
    if(src STREQUAL "" OR dest STREQUAL "")
      message(FATAL_ERROR "安装脚本 [Files] 段的 Source 行缺少 Source 或 DestDir：${line}")
    endif()
    if(NOT dest MATCHES "^[{]app[}][/\\\\]?")
      message(FATAL_ERROR "安装脚本 DestDir 必须位于 {app} 下，无法与载荷清单对应：${line}")
    endif()
    string(REGEX REPLACE "^[{]app[}]" "" destrel "${dest}")
    string(REGEX REPLACE "^[/\\\\]" "" destrel "${destrel}")
    string(REPLACE "\\" "/" destrel "${destrel}")

    # DestName：改的是安装后的文件名
    set(destname "")
    iss_get("${line}" "DestName" destname)

    set(isdir FALSE)
    if(src MATCHES "^[{]#([A-Za-z0-9_]+)[}]$")
      # {#VAR} 形式 → 还原成实际源路径（Inno 的 /D 预定义符号）
      set(vname "${CMAKE_MATCH_1}")
      set(vpath "")
      foreach(entry IN LISTS var_map)
        if(entry MATCHES "^${vname}=")
          string(REGEX REPLACE "^${vname}=" "" vpath "${entry}")
        endif()
      endforeach()
      if(vpath STREQUAL "")
        message(FATAL_ERROR "安装脚本引用了未登记的路径变量 {#${vname}}：${line}")
      endif()
      string(REPLACE "\\" "/" vpath "${vpath}")
      set(src "${vpath}")
    else()
      string(REPLACE "\\" "/" src "${src}")
      if(NOT src MATCHES "^[A-Za-z]:")
        message(FATAL_ERROR "安装脚本的 Source 不是绝对路径：${line}")
      endif()
      if(src MATCHES "[*?]")
        set(isdir TRUE)
      endif()
    endif()

    if(isdir)
      # 路径里混着 / 和 \\（iss 里两种都有），先统一成 / 再拆目录与通配符
      string(REPLACE "\\" "/" src "${src}")
      string(REGEX REPLACE "^(.*)/([^/]*)$" "\\1" srcdir "${src}")
      string(REGEX REPLACE "^(.*)/([^/]*)$" "\\2" pattern "${src}")
      if(NOT IS_DIRECTORY "${srcdir}")
        message(FATAL_ERROR "安装脚本的 Source 目录不存在：${srcdir}")
      endif()
      # Source 的通配符不跨目录分隔符 → 只取该目录下的文件，不含子目录
      # ⚠️ pattern 必须是**完整路径**：裸 "*" 会在当前工作目录下搜索，
      # 把工作目录里的无关文件全捞进来（实测捞到 775 个，含别的程序的 pid 文件）。
      file(GLOB found RELATIVE "${srcdir}" LIST_DIRECTORIES false "${srcdir}/${pattern}")
      # Excludes：Unix 风格；不支持带路径分隔符的模式（Inno 的规则更复杂）
      set(excl_list "")
      iss_get("${line}" "Excludes" excl)
      if(NOT excl STREQUAL "")
        string(REPLACE "," ";" excl_list "${excl}")
      endif()
      foreach(rel IN LISTS found)
        set(skip FALSE)
        foreach(pat IN LISTS excl_list)
          string(STRIP "${pat}" pat)
          if(pat STREQUAL "")
            continue()
          endif()
          if(pat MATCHES "[/\\\\]")
            message(FATAL_ERROR "安装脚本的 Excludes 用了带路径的模式，静态核对不支持：${pat}")
          endif()
          unix_glob_match("${pat}" "${rel}" hit)
          if(hit)
            set(skip TRUE)
            break()
          endif()
        endforeach()
        if(skip)
          continue()
        endif()
        if(destname STREQUAL "")
          set(target "${rel}")
        else()
          set(target "${destname}")
        endif()
        if(NOT destrel STREQUAL "")
          set(target "${destrel}/${target}")
        endif()
        # ⚠️ 分隔符用 0x1E，不是 '|'：Windows 路径**允许**含 '|'
        #    （文件名或目录名都可以有），用 '|' 拼再按 '|' 拆会截断路径。
        string(APPEND pairs "${srcdir}/${rel}${target}\n")
      endforeach()
    else()
      if(NOT EXISTS "${src}")
        message(FATAL_ERROR "安装脚本引用的文件不存在：${src}")
      endif()
      get_filename_component(fname "${src}" NAME)
      if(destname STREQUAL "")
        set(target "${fname}")
      else()
        set(target "${destname}")
      endif()
      if(NOT destrel STREQUAL "")
        set(target "${destrel}/${target}")
      endif()
      string(APPEND pairs "${src}${target}\n")
    endif()

  endwhile()
  set(${out_text} "${pairs}" PARENT_SCOPE)
endfunction()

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
