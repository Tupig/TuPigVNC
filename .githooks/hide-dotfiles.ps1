# 把仓库里以点开头的文件/目录设成 Windows 隐藏属性。
#
# 为什么需要这个：Windows 的隐藏属性是文件系统元数据，Git 完全不读写它，
# 所以设置/取消隐藏**不会影响** git status / add / commit / push（已实测）。
# 但 Git 自己也管不着它——除非配 core.hideDotFiles（只在 checkout/clone 时生效），
# 所以用一个 post-* 钩子兜住「编辑器新建、其他人合并进来」的点文件。
#
# 铁律：任何异常都静默吞掉、永远 exit 0。钩子一旦让 Git 命令报错，
# 就等于违反了「不得影响提交推送」这条要求。
$ErrorActionPreference = 'SilentlyContinue'

try {
    $root = (git -C $PSScriptRoot rev-parse --show-toplevel 2>$null) -replace '/', '\'
    if ([string]::IsNullOrWhiteSpace($root)) { exit 0 }

    $targets = [System.Collections.Generic.List[object]]::new()

    # 1) 顶层点开头条目。包含 .git 本身也无害（它本来就是隐藏的），
    #    但排除它避免无谓的 System 属性读取。
    Get-ChildItem -Force -LiteralPath $root -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '.*' -and $_.Name -ne '.git' } |
        ForEach-Object { $targets.Add($_) }

    # 2) 已跟踪的点开头条目（子目录里的 .gitignore 等）。
    #    刻意用 ls-files 而不是递归 Get-ChildItem：node_modules、tmp
    #    这类未跟踪目录动辄几万个文件，全量递归会让每次 checkout 明显变慢。
    $tracked = git -C $root ls-files -z 2>$null
    if ($tracked) {
        foreach ($rel in ($tracked -split "`0")) {
            if ([string]::IsNullOrWhiteSpace($rel)) { continue }
            if ((Split-Path -Leaf $rel) -notlike '.*') { continue }
            $full = Join-Path $root ($rel -replace '/', '\')
            $item = Get-Item -Force -LiteralPath $full -ErrorAction SilentlyContinue
            if ($item) { $targets.Add($item) }
        }
    }

    # 去重后逐条设置。只加 Hidden 位，不动其它属性（ReadOnly 等照旧）。
    foreach ($t in ($targets | Sort-Object FullName -Unique)) {
        if (-not ($t.Attributes -band [IO.FileAttributes]::Hidden)) {
            try { $t.Attributes = $t.Attributes -bor [IO.FileAttributes]::Hidden } catch { }
        }
    }
} catch {
    # 吞掉一切，绝不让钩子影响 Git。
}

exit 0
