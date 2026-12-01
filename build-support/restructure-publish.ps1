<#
.SYNOPSIS
    把平铺的 dotnet publish 目录重排成 bin\ + lib\ 两级结构。

.DESCRIPTION
    自包含 .NET 应用的默认发布是平铺的：250+ 个运行时 DLL 全在 exe 旁边，
    安装后「TuPigVNC\bin」里一片狼藉。本脚本把它们分层：

      publish\bin\   exe + host 加载器 + WPF 原生渲染 + 原生核心 + 配置
      publish\lib\   其余托管程序集（System.* / Microsoft.* / PresentationFramework 等）

    为什么不能全挪：自包含 .NET 的 hostpolicy / coreclr / System.Private.CoreLib
    等被 host 硬编码从 exe 同目录加载，挪走就报「找不到 hostpolicy」。
    其余纯托管程序集可以进 lib\，只要同步把 deps.json 里的 runtime 路径
    改成「..\lib\xxx.dll」——host 按相对 exe 的路径找得到（已实测启动正常）。

    幂等：重复跑不会重复加 ..\lib\ 前缀。

.PARAMETER PublishDir
    dotnet publish 的输出目录（exe 所在目录，重排前是平铺的）。

.EXAMPLE
    pwsh -File build-support/restructure-publish.ps1 -PublishDir tmp/build/publish
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) {
    throw "发布目录不存在：$PublishDir"
}
$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path

# 必须留在 bin\ 的：host 加载器 + WPF 原生渲染 + 自家程序 + 可执行。
# 这些要么被 host 硬编码从 exe 同目录加载，要么是 P/Invoke 依赖。
$keepInBin = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@(
        # .NET host 加载器（挪走就报 hostpolicy/coreclr 找不到）
        'clretwrc.dll','clrgc.dll','clrgcexp.dll','clrjit.dll','coreclr.dll',
        'hostfxr.dll','hostpolicy.dll','msquic.dll',
        'System.Private.CoreLib.dll','System.IO.Compression.Native.dll',
        'Microsoft.DiaSymReader.Native.amd64.dll','mscordaccore.dll',
        'mscordbi.dll','createdump.exe',
        # WPF 原生渲染
        'D3DCompiler_47_cor3.dll','PenImc_cor3.dll','PresentationNative_cor3.dll',
        'vcruntime140_cor3.dll','wpfgfx_cor3.dll','ijwhost.dll',
        # 自家程序
        'TuPigVNC.exe','TuPigVNC.dll','TuPigVNC.Core.dll',
        'TuPigVNC.deps.json','TuPigVNC.runtimeconfig.json','TuPigVNC.pdb'
    ))

# 带版本号的运行时文件：名字里的版本串随 .NET SDK 升级变化，不能写死。
# mscordaccore_amd64_amd64_<version>.dll 是诊断用 DAC，被 host 按名字
# 加载，必须和 exe 同目录（bin\）。
$keepInBinPatterns = @(
    '^mscordaccore_amd64_amd64_.*\.dll$'
)

function Test-KeepInBin([string]$name) {
    if ($keepInBin.Contains($name)) { return $true }
    foreach ($pattern in $keepInBinPatterns) {
        if ($name -match $pattern) { return $true }
    }
    return $false
}

# 幂等判断：只有根目录完全没有平铺的 .dll（说明已经重排过）才跳过。
# 注意不能只看 bin\TuPigVNC.exe 存不存在——dotnet publish 不知道 bin/lib
# 结构，会往根目录重新平铺一份新 DLL，旧 bin/lib 还在，直接跳过就漏了。
# 所以判断标准是根目录干净（没有 .dll）。
$binDir = Join-Path $PublishDir 'bin'
$libDir = Join-Path $PublishDir 'lib'
$rootDlls = @(Get-ChildItem -LiteralPath $PublishDir -File -Filter '*.dll')
if ($rootDlls.Count -eq 0 -and
    (Test-Path -LiteralPath (Join-Path $binDir 'TuPigVNC.exe')) -and
    (Test-Path -LiteralPath $libDir)) {
    Write-Host '发布目录已是干净的 bin\ + lib\ 结构，跳过重排。' -ForegroundColor DarkGray
    return
}

# 残留的旧结构和根目录平铺文件都要清掉，避免新旧混在一起。
if (Test-Path -LiteralPath $binDir) { Remove-Item -LiteralPath $binDir -Recurse -Force }
if (Test-Path -LiteralPath $libDir) { Remove-Item -LiteralPath $libDir -Recurse -Force }
New-Item -ItemType Directory -Path $binDir -Force | Out-Null
New-Item -ItemType Directory -Path $libDir -Force | Out-Null

# 1) 顶层文件：keepInBin 的进 bin\，其余 .dll 进 lib\，其他进 bin\。
$moved = 0
Get-ChildItem -LiteralPath $PublishDir -File | ForEach-Object {
    if (Test-KeepInBin $_.Name) {
        Move-Item -LiteralPath $_.FullName -Destination $binDir -Force
    }
    elseif ($_.Extension -eq '.dll') {
        Move-Item -LiteralPath $_.FullName -Destination $libDir -Force
        $moved++
    }
    else {
        Move-Item -LiteralPath $_.FullName -Destination $binDir -Force
    }
}
Write-Host "  移入 lib\: $moved 个托管 DLL" -ForegroundColor Green

# 1b) 语言子目录（cs/de/es/ja/zh-Hans/...）：里面是 WPF 框架的本地化资源
#     附属程序集（PresentationCore.resources.dll 等）。.NET 按约定去
#     「{exe目录}/{culture}/xxx.resources.dll」找，deps.json 里不列它们，
#     所以必须整体挪进 bin\（exe 同目录），不能留 publish 根。
$cultureDirs = @(Get-ChildItem -LiteralPath $PublishDir -Directory |
                 Where-Object { $_.Name -ne 'bin' -and $_.Name -ne 'lib' })
$movedCulture = 0
foreach ($dir in $cultureDirs) {
    Move-Item -LiteralPath $dir.FullName -Destination $binDir -Force
    $movedCulture++
}
if ($movedCulture -gt 0) {
    Write-Host "  移入 bin\: $movedCulture 个语言资源目录" -ForegroundColor Green
}

# 2) 重写 deps.json：runtime / resources 段的路径加 ../lib/ 前缀。
#    deps.json 在 bin\ 下。
$depsPath = Join-Path $binDir 'TuPigVNC.deps.json'
if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
    throw "找不到 deps.json：$depsPath"
}
$deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
$target = $deps.targets.PSObject.Properties |
          Where-Object { $_.Name -like '*win-x64*' } | Select-Object -First 1
if (-not $target) { throw 'deps.json 里找不到 win-x64 目标' }

$rewritten = 0
foreach ($pkg in $target.Value.PSObject.Properties) {
    foreach ($section in @('runtime', 'resources')) {
        # 严格模式下直接访问不存在的属性会抛，先用成员判断。
        if (-not $pkg.Value.PSObject.Properties[$section]) { continue }
        $entries = $pkg.Value.PSObject.Properties[$section].Value
        if (-not $entries) { continue }
        $newEntries = [ordered]@{}
        foreach ($prop in $entries.PSObject.Properties) {
            # 已是 ../lib/ 就不重复加（幂等）。
            if ($prop.Name.StartsWith('../lib/')) { $newEntries[$prop.Name] = $prop.Value }
            else { $newEntries["../lib/$($prop.Name)"] = $prop.Value; $rewritten++ }
        }
        $pkg.Value.PSObject.Properties[$section].Value = [pscustomobject]$newEntries
    }
}
$deps | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $depsPath -Encoding UTF8
Write-Host "  deps.json 重写: $rewritten 条 runtime 路径 → ../lib/" -ForegroundColor Green

# 3) 校验。
$leftover = Get-ChildItem -LiteralPath $binDir -File -Filter '*.dll' |
            Where-Object { -not (Test-KeepInBin $_.Name) }
if ($leftover) {
    throw "bin\ 仍残留未重排的 DLL：$($leftover.Name -join ', ')"
}
$libCount = (Get-ChildItem -LiteralPath $libDir -File -Filter '*.dll').Count
if ($libCount -eq 0) { throw 'lib\ 为空，重排失败' }
$binCount = (Get-ChildItem -LiteralPath $binDir -File).Count
Write-Host "  [OK] bin\ 有 $binCount 个文件，lib\ 有 $libCount 个 DLL" -ForegroundColor Green
