<#
.SYNOPSIS
    TuPigVNC 一键构建（零环境配置）

.DESCRIPTION
    把仓库 clone 下来，直接运行本脚本即可，不需要预装任何工具：

      pwsh -File build.ps1                 # 构建（原生核心 + WPF 前端）
      pwsh -File build.ps1 -Installer     # 额外生成 Inno 安装包
      pwsh -File build.ps1 -Clean         # 先清空构建目录再构建

    所有工具链都在仓库内：
      tool/build/mingw64/    MinGW-w64 GCC 16.1（C/C++ 编译器 + 运行时）
      tool/build/cmake/      CMake 4.4
      tool/build/ninja/      Ninja 1.13
      tool/sdk/dotnet/       .NET 11 SDK（WPF 前端）
      tool/deps/x64/         预编译第三方静态库（zlib / libjpeg / pixman）
      tool/packaging/        Inno Setup（仅 -Installer 需要）

    构建产物全部落在 tmp/build/，不污染源码目录，也不写入仓库外任何位置。

.PARAMETER Installer
    构建完成后生成 Windows 安装包。

.PARAMETER Clean
    构建前清空 tmp/build/。

.PARAMETER Target
    只构建指定目标（默认构建全部）。可用值：Core / Wpf。

.PARAMETER Test
    构建完成后跑全部自动化测试：原生单元测试（ctest）+ WPF 功能测试。
    任何一项失败，脚本以非 0 退出码结束。
#>
[CmdletBinding()]
param(
    [switch]$Installer,
    [switch]$Clean,
    [switch]$Test,
    [ValidateSet('', 'Core', 'Wpf')]
    [string]$Target = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ============================================================
# 0. 路径初始化
# ============================================================

$root      = $PSScriptRoot
$toolDir   = Join-Path $root 'tool'
$buildRoot = Join-Path $root 'tmp/build'

# CMake 参数里的路径必须用正斜杠：反斜杠会被当成转义序列，
# 例如 G:\VNCView\tool 里的 \V 会报 "Invalid character escape"。
function ConvertTo-CMakePath([string]$path) {
    return $path.Replace('\', '/')
}

$mingwBin  = Join-Path $toolDir 'build/mingw64/bin'
$cmakeExe  = Join-Path $toolDir 'build/cmake/bin/cmake.exe'
$ninjaExe  = Join-Path $toolDir 'build/ninja/ninja.exe'
$dotnetExe = Join-Path $toolDir 'sdk/dotnet/11.0.100/dotnet.exe'
$depsDir   = Join-Path $toolDir 'deps/x64'
$isccExe   = Join-Path $toolDir 'packaging/innosetup/ISCC.exe'

# 原生构建树：与 WPF 工程里的 TupigVncBuildDir 保持一致
$nativeBuildDir = Join-Path $buildRoot 'native'
$coreDllPath    = Join-Path $nativeBuildDir 'ui/TuPigVNC.Core/TuPigVNC.Core.dll'
$publishDir     = Join-Path $buildRoot 'publish'

# ============================================================
# 1. 前置检查：所有工具必须在仓库内
# ============================================================

function Test-Toolchain {
    $required = [ordered]@{
        'MinGW GCC'   = Join-Path $mingwBin 'gcc.exe'
        'MinGW G++'   = Join-Path $mingwBin 'g++.exe'
        'MinGW 资源编译' = Join-Path $mingwBin 'windres.exe'
        'CMake'       = $cmakeExe
        'Ninja'       = $ninjaExe
        '.NET SDK'    = $dotnetExe
        'zlib'        = Join-Path $depsDir 'lib/libz.a'
        'libjpeg'     = Join-Path $depsDir 'lib/libjpeg.a'
        'pixman'      = Join-Path $depsDir 'lib/libpixman-1.a'
    }
    if ($Installer) { $required['Inno Setup'] = $isccExe }

    $missing = @()
    foreach ($name in $required.Keys) {
        $path = $required[$name]
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            $missing += "  $name`n    $path"
        }
    }
    if ($missing.Count -gt 0) {
        throw ("工具链不完整。仓库应当自带全部依赖——`n" +
            ($missing -join "`n") +
            "`n`n请重新完整 clone 仓库（不要用 --depth 1 之外的裁剪）。")
    }
}

# ============================================================
# 2. 环境隔离：只使用仓库内工具，不继承系统 PATH
# ============================================================

function Set-BuildEnvironment {
    $script:previousEnv = @{}

    # PATH 只放仓库内工具，确保复现性——避免误用系统装的另一个 CMake/GCC
    $envVars = [ordered]@{
        'PATH'           = @($mingwBin,
                             (Join-Path $toolDir 'build/cmake/bin'),
                             (Join-Path $toolDir 'build/ninja'),
                             (Join-Path $toolDir 'sdk/dotnet/11.0.100'),
                             # CMake 的 installer 目标用裸命令名 iscc，
                             # 必须让它在 PATH 里找到仓库内装的 Inno Setup。
                             (Join-Path $toolDir 'packaging/innosetup'),
                             'C:\Windows\system32',
                             'C:\Windows') -join ';'

        # .NET 隔离
        'DOTNET_ROOT'              = Join-Path $toolDir 'sdk/dotnet/11.0.100'
        'DOTNET_MULTILEVEL_LOOKUP' = '0'
        'DOTNET_CLI_TELEMETRY_OPTOUT' = '1'
        'DOTNET_NOLOGO'            = '1'
        'DOTNET_CLI_HOME'          = Join-Path $root 'tmp/dotnet/cli-home'

        # NuGet 缓存全部落到 tmp
        'NUGET_PACKAGES'           = Join-Path $root 'tmp/nuget/packages'
        'NUGET_HTTP_CACHE_PATH'    = Join-Path $root 'tmp/nuget/http-cache'
        'NUGET_PLUGINS_CACHE_PATH' = Join-Path $root 'tmp/nuget/plugins-cache'

        # 临时目录
        'TEMP' = Join-Path $root 'tmp/build/temp'
        'TMP'  = Join-Path $root 'tmp/build/temp'
    }

    foreach ($name in $envVars.Keys) {
        $script:previousEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $envVars[$name], 'Process')
        if ($name -in @('DOTNET_CLI_HOME', 'NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH',
                        'NUGET_PLUGINS_CACHE_PATH', 'TEMP', 'TMP')) {
            New-Item -ItemType Directory -Path $envVars[$name] -Force | Out-Null
        }
    }
}

function Restore-BuildEnvironment {
    if (-not $script:previousEnv) { return }
    foreach ($name in $script:previousEnv.Keys) {
        [Environment]::SetEnvironmentVariable($name, $script:previousEnv[$name], 'Process')
    }
}

# ============================================================
# 3. 原生核心
# ============================================================

function Invoke-NativeConfigure {
    # 构建目录已存在就完全跳过手动 configure。
    #
    # 为什么：每次 `cmake -S -B` 都会重写 build.ninja，ninja 于是认为
    # 所有目标都过期 → 全量重编 75 个编译单元（约 30 秒）。
    # 而 ninja 的 build.ninja 里本来就带 Re-running CMake 规则——
    # CMakeLists / *.cmake 变了，`cmake --build` 会自己触发重配。
    # 所以除非是全新构建（没有 CMakeCache.txt），不需要手动跑 configure。
    $cacheFile = Join-Path $nativeBuildDir 'CMakeCache.txt'
    if (Test-Path -LiteralPath $cacheFile) {
        Write-Host '=== 原生构建已配置，跳过 configure（ninja 自动检测变更）===' -ForegroundColor DarkGray
        return
    }

    Write-Host '=== 配置原生构建（首次）===' -ForegroundColor Cyan

    # CMake 参数值统一转正斜杠，否则反斜杠会被当成转义序列
    $cmakeArgs = @(
        '-S', (ConvertTo-CMakePath $root)
        '-B', (ConvertTo-CMakePath $nativeBuildDir)
        '-G', 'Ninja'
        "-DCMAKE_MAKE_PROGRAM=$(ConvertTo-CMakePath $ninjaExe)"
        '-DCMAKE_BUILD_TYPE=Release'
        "-DCMAKE_C_COMPILER=$(ConvertTo-CMakePath (Join-Path $mingwBin 'gcc.exe'))"
        "-DCMAKE_CXX_COMPILER=$(ConvertTo-CMakePath (Join-Path $mingwBin 'g++.exe'))"
        "-DCMAKE_RC_COMPILER=$(ConvertTo-CMakePath (Join-Path $mingwBin 'windres.exe'))"
        # 第三方静态库全部走仓库内相对路径
        "-DCMAKE_PREFIX_PATH=$(ConvertTo-CMakePath $depsDir)"
        "-DCMAKE_INCLUDE_PATH=$(ConvertTo-CMakePath (Join-Path $depsDir 'include'))"
        "-DCMAKE_LIBRARY_PATH=$(ConvertTo-CMakePath (Join-Path $depsDir 'lib'))"
        "-DZLIB_INCLUDE_DIR=$(ConvertTo-CMakePath (Join-Path $depsDir 'include'))"
        "-DZLIB_LIBRARY=$(ConvertTo-CMakePath (Join-Path $depsDir 'lib/libz.a'))"
        "-DJPEG_INCLUDE_DIR=$(ConvertTo-CMakePath (Join-Path $depsDir 'include'))"
        "-DJPEG_LIBRARY=$(ConvertTo-CMakePath (Join-Path $depsDir 'lib/libjpeg.a'))"
        "-DPIXMAN_INCLUDE_DIRS=$(ConvertTo-CMakePath (Join-Path $depsDir 'include/pixman-1'))"
        "-DPIXMAN_LIBRARIES=$(ConvertTo-CMakePath (Join-Path $depsDir 'lib/libpixman-1.a'))"
    )

    & $cmakeExe @cmakeArgs
    if ($LASTEXITCODE -ne 0) {
        throw "CMake 配置失败（退出码 $LASTEXITCODE）"
    }
}

function Invoke-NativeBuild {
    Write-Host '=== 编译原生核心 DLL ===' -ForegroundColor Cyan

    # -Test 时连单元测试一起编；否则只编产品目标，省时间。
    # 注意不能只编 TuPigVNC.Core 就断言「测试能跑」——clean 之后
    # tests/unit 下的可执行文件根本不存在，ctest 只会报 NOT_BUILT。
    if ($Test) {
        & $cmakeExe --build $nativeBuildDir --parallel
    } else {
        & $cmakeExe --build $nativeBuildDir --target TuPigVNC.Core --parallel
    }
    if ($LASTEXITCODE -ne 0) {
        throw "原生核心编译失败（退出码 $LASTEXITCODE）"
    }

    if (-not (Test-Path -LiteralPath $coreDllPath -PathType Leaf)) {
        throw "编译未产出预期 DLL：$coreDllPath"
    }
    Write-Host "  [OK] $coreDllPath" -ForegroundColor Green
}

# ============================================================
# 4. WPF 前端
# ============================================================

function Invoke-WpfPublish {
    Write-Host '=== 发布 WPF 前端 ===' -ForegroundColor Cyan

    $csproj = Join-Path $root 'src/ui/TuPigVNC.Wpf/TuPigVNC.Wpf.csproj'

    & $dotnetExe publish $csproj `
        --configuration Release `
        --runtime win-x64 `
        --self-contained true `
        -p:Platform=x64 `
        "-p:TupigVncBuildDir=$nativeBuildDir" `
        "-p:RestoreConfigFile=$(Join-Path $root 'NuGet.Config')" `
        --output $publishDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
    }

    # 用刚构建的 DLL 覆盖，避免 PreserveNewest 留下旧文件
    $destCore = Join-Path $publishDir 'TuPigVNC.Core.dll'
    Copy-Item -LiteralPath $coreDllPath -Destination $destCore -Force
    Write-Host "  [OK] $destCore" -ForegroundColor Green
}

# ============================================================
# 5. 产物重排：bin/ + lib/ 分层
# ============================================================

# 重排逻辑抽到 build-support/restructure-publish.ps1，本地和 CI 共用。
# 详细说明见该脚本头部注释。
function Restructure-PublishLayout {
    Write-Host "=== 重排发布目录（bin/ + lib/）===" -ForegroundColor Cyan
    $script = Join-Path $root "build-support/restructure-publish.ps1"
    & $script -PublishDir $publishDir
    if ($LASTEXITCODE -ne 0) { throw "发布目录重排失败（退出码 $LASTEXITCODE）" }
}

# ============================================================
# 6. 产物校验
# ============================================================

function Test-PublishOutput {
    Write-Host '=== 校验产物 ===' -ForegroundColor Cyan

    # 重排后 exe 在 bin\ 下（和 lib\ 平级）。
    $binDir = Join-Path $publishDir 'bin'
    $libDir = Join-Path $publishDir 'lib'
    $expected = @('TuPigVNC.exe', 'TuPigVNC.dll', 'TuPigVNC.Core.dll')
    foreach ($name in $expected) {
        $path = Join-Path $binDir $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "发布产物缺少 $name（$path）"
        }
        $size = [math]::Round((Get-Item -LiteralPath $path).Length / 1KB, 1)
        Write-Host "  [OK] $name ($size KB)" -ForegroundColor Green
    }

    # 运行时程序集必须真的在 lib\ 里。光看「重排没报错」不够——
    # 万一 deps.json 路径和实际目录对不上，exe 能启动但一加载 WPF 就崩，
    # 而构建脚本却「成功」。抽查几个关键托管程序集。
    $mustInLib = @(
        'System.Private.Xml.dll',      # 配置/XML 依赖
        'PresentationFramework.dll',    # WPF 核心
        'System.Linq.dll'
    )
    foreach ($name in $mustInLib) {
        $path = Join-Path $libDir $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "lib\ 缺少运行时程序集 $name（重排或 deps.json 有问题）"
        }
    }

    # deps.json 里的 runtime 路径必须全都指向 ../lib/，否则 host 找不到。
    $depsPath = Join-Path $binDir 'TuPigVNC.deps.json'
    $depsText = Get-Content -LiteralPath $depsPath -Raw
    if ($depsText -notmatch '"\.\./lib/[^"]+\.dll"') {
        throw 'deps.json 没有 ../lib/ 路径，重排未生效'
    }
    Write-Host '  [OK] lib\ 运行时程序集齐全，deps.json 路径已重写' -ForegroundColor Green
}

# ============================================================
# 6. 自动化测试
# ============================================================

function Invoke-Tests {
    Write-Host '=== 原生单元测试 (ctest) ===' -ForegroundColor Cyan

    $ctestExe = Join-Path $toolDir 'build/cmake/bin/ctest.exe'
    $unitDir  = Join-Path $nativeBuildDir 'tests/unit'

    # ctest 必须从 tests/unit 目录跑：gtest_discover_tests 生成的
    # 用例清单用相对路径，换目录会报 "No tests were found"。
    Push-Location $unitDir
    try {
        & $ctestExe --output-on-failure
        if ($LASTEXITCODE -ne 0) {
            throw "原生单元测试失败（退出码 $LASTEXITCODE）"
        }
    } finally {
        Pop-Location
    }

    Write-Host '=== WPF 功能测试 ===' -ForegroundColor Cyan
    $testProj = Join-Path $root 'src/tests/wpf/WpfFunctionalTests.csproj'
    & $dotnetExe run --project $testProj -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "WPF 功能测试失败（退出码 $LASTEXITCODE）"
    }
}

# ============================================================
# 7. Inno 安装包
# ============================================================

function Invoke-Installer {
    Write-Host '=== 生成安装包 ===' -ForegroundColor Cyan

    $iss = Join-Path $nativeBuildDir 'release/tigervnc.iss'
    if (-not (Test-Path -LiteralPath $iss -PathType Leaf)) {
        throw "缺少配置后的安装脚本：$iss"
    }

    # 走 CMake 的 installer 目标，不要直接调 ISCC。
    # 原因：安装包依赖 i18n 的 .mo 翻译文件、被控端 TuPigVNCServer.exe、
    # wm_hooks.dll 等产物，这些由各自的目标生成。CMake 的 installer
    # add_custom_target 已经声明了 DEPENDS，会自动按顺序构建它们
    # （见 build-support/release/CMakeLists.txt）；直接调 ISCC 会因
    # 缺少 {#TUPIGVNC_*} 定义、缺 .mo 文件而失败。CI 也是这么走的。
    & $cmakeExe --build $nativeBuildDir --target installer
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup 编译失败（退出码 $LASTEXITCODE）"
    }

    $setup = Join-Path $nativeBuildDir 'release/TuPigVNC_x64.exe'
    if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) {
        throw "未生成安装包：$setup"
    }
    Write-Host "  [OK] $setup" -ForegroundColor Green
}

# ============================================================
# 主流程
# ============================================================

$sw = [Diagnostics.Stopwatch]::StartNew()

try {
    Test-Toolchain

    if ($Clean -and (Test-Path -LiteralPath $buildRoot)) {
        Write-Host "清空构建目录 $buildRoot ..." -ForegroundColor Yellow
        Remove-Item -LiteralPath $buildRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $buildRoot -Force | Out-Null

    Set-BuildEnvironment
    try {
        # 分段计时：构建慢时能一眼定位是哪一步。
        $phase = [Diagnostics.Stopwatch]::StartNew()
        function Step([string]$name, [scriptblock]$action) {
            $phase.Restart()
            & $action
            Write-Host ("  [{0}] 用时 {1:N1}s" -f $name, $phase.Elapsed.TotalSeconds) -ForegroundColor DarkGray
        }

        if ($Target -eq '' -or $Target -eq 'Core') {
            Step '原生配置' { Invoke-NativeConfigure }
            Step '原生编译' { Invoke-NativeBuild }
        }
        if ($Target -eq '' -or $Target -eq 'Wpf') {
            Step 'WPF 发布' { Invoke-WpfPublish }
            Step '目录重排' { Restructure-PublishLayout }
            Step '产物校验' { Test-PublishOutput }
        }
        if ($Test) {
            Step '自动化测试' { Invoke-Tests }
        }
        if ($Installer) {
            Step '生成安装包' { Invoke-Installer }
        }
    } finally {
        Restore-BuildEnvironment
    }

    $sw.Stop()
    Write-Host ''
    Write-Host ("构建完成，用时 {0:N1} 秒" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
    Write-Host "  原生核心: $coreDllPath" -ForegroundColor Gray
    Write-Host "  发布目录: $publishDir" -ForegroundColor Gray
} catch {
    Write-Host ''
    Write-Host "构建失败：$($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

