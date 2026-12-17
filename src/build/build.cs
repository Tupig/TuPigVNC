// 把本脚本自己的编译产物挪出 tmp\build\。
//
// 为什么：仓库根的 Directory.Build.props 把 BaseOutputPath 设成了
// tmp\build\managed\bin\$(MSBuildProjectName)\，这本来是为 WPF 工程服务
// 的。但 dotnet run --file 也会继承它，于是在 tmp\build\managed\bin\
// build.cs\ 下生成 build.dll。而 -Clean 要删整个 tmp\build\——删的时候
// 正在运行的 build.dll 被锁死，报「Access to the path 'build.dll' is
// denied」。用相对路径（相对本脚本所在的 src\build\）覆盖到 logs\build-temp\
// 就完全解耦，同时不写死任何本机绝对路径。
#:property BaseOutputPath=..\..\logs\build-temp\build\
#:property BaseIntermediateOutputPath=..\..\logs\build-temp\obj\

// TuPigVNC 一键构建脚本（.NET 10+ 文件级 C# 脚本）。
//
// 为什么是 .cs 而不是 .ps1：
//   项目规则不允许仓库里放 .ps1（PowerShell 执行策略、跨机器签名问题）。
//   早期用「.cmd 壳 + .ps1.txt 内核」，靠 Invoke-Expression 执行——但那样
//   既要维护两种语法，又要处理 bat 的 ^ ' " % 转义地狱。.NET 10 起支持
//   文件级 C# 脚本（dotnet run --file xxx.cs），零项目文件、零编译步骤，
//   而 C# 的 System.Text.Json 处理 deps.json 比 PowerShell 的对象反射干净得多。
//
// 用法（由 build.cmd 调用，参数经环境变量传入）：
//   build.cmd                 构建原生核心 + WPF 前端
//   build.cmd -Installer      额外打 Inno Setup 安装包
//   build.cmd -Clean          先清空 tmp\build\
//
// 本仓库是正式环境：不含任何测试接线。

using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TuPigVNC.Build;

/// <summary>构建失败。抛出后主流程捕获、打印、退出码 1。</summary>
sealed class BuildException(string message) : Exception(message);

static class Program
{
    // ============================================================
    // 0. 参数与路径
    // ============================================================

    static readonly bool Installer = Environment.GetEnvironmentVariable("BUILD_INSTALLER") == "1";
    static readonly bool Clean = Environment.GetEnvironmentVariable("BUILD_CLEAN") == "1";
    static readonly string Root = (Environment.GetEnvironmentVariable("BUILD_ROOT") ?? "")
        .TrimEnd('\\', '/');

    static readonly string ToolDir = Path.Combine(Root, "tool");
    static readonly string BuildRoot = Path.Combine(Root, "tmp", "build");
    static readonly string CmakeExe = Path.Combine(ToolDir, "cmake", "bin", "cmake.exe");
    static readonly string DotnetExe = Path.Combine(ToolDir, "dotnet", "dotnet.exe");
    static readonly string IsccExe = Path.Combine(ToolDir, "innosetup", "ISCC.exe");

    // 原生构建树：与 WPF 工程里的 TupigVncBuildDir 保持一致。
    // 用 Visual Studio 生成器（和 CI 一致），产物在 Release\ 子目录下。
    static readonly string NativeBuildDir = Path.Combine(BuildRoot, "native");
    static readonly string CoreDllPath = Path.Combine(
        NativeBuildDir, "ui", "TuPigVNC.Core", "Release", "TuPigVNCCore.dll");
    static readonly string PublishDir = Path.Combine(BuildRoot, "publish");

    // ============================================================
    // 入口
    // ============================================================

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        // --restructure <publishDir>：CI 用。把已发布的扁平目录重排成
        // bin\ + lib\，不跑其他构建步骤。替代原来的 restructure-publish.cmd
        // （那是个 .cmd，产品仓库不再保留任何 .cmd/.ps1 构建脚本）。
        if (args.Length > 0 && args[0] == "--restructure")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: build.cs --restructure <publish-dir>");
                return 2;
            }
            try
            {
                RestructurePublishLayout(args[1]);
                if (args.Length == 3) VerifyCore(args[1], args[2]);
                return 0;
            }
            catch (Exception ex)
            {
                Log($"重排失败：{ex.Message}", ConsoleColor.Red);
                return 1;
            }
        }

        if (args.Length != 0 || string.IsNullOrEmpty(Root))
        {
            Console.Error.WriteLine("请使用 build.cmd [-Clean] [-Installer]");
            return 2;
        }

        try
        {
            var total = Stopwatch.StartNew();
            var phase = Stopwatch.StartNew();

            void Step(string name, Action action)
            {
                phase.Restart();
                action();
                Log($"  [{name}] 用时 {phase.Elapsed.TotalSeconds:F1}s", ConsoleColor.DarkGray);
            }

            TestToolchain();
            var logs = Directory.CreateDirectory(Path.Combine(Root, "logs")).FullName;
            using var buildLock = File.Open(Path.Combine(logs, "product-build.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

            if (Clean && Directory.Exists(BuildRoot))
            {
                Log($"清空构建目录 {BuildRoot} ...", ConsoleColor.Yellow);
                Directory.Delete(BuildRoot, recursive: true);
            }
            Directory.CreateDirectory(BuildRoot);

            using (BuildEnvironment.Apply(Root, ToolDir))
            {
                Step("原生配置", NativeConfigure);
                Step("原生编译", NativeBuild);
                var stage = Path.Combine(logs, $"publish-stage-{Guid.NewGuid():N}");
                Step("WPF 发布", () => WpfPublish(stage));
                Step("目录重排", () => RestructurePublishLayout(stage));
                Step("产物校验", () => VerifyPublishOutput(stage));
                Step("切换发布目录", () => Promote(stage, logs));

                if (Installer)
                {
                    Step("生成安装包", BuildInstaller);
                }
            }

            total.Stop();
            Console.WriteLine();
            Log($"构建完成，用时 {total.Elapsed.TotalSeconds:F1} 秒", ConsoleColor.Green);
            Log($"  原生核心: {CoreDllPath}", ConsoleColor.Gray);
            Log($"  发布目录: {PublishDir}", ConsoleColor.Gray);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Log($"构建失败：{ex.Message}", ConsoleColor.Red);
            return 1;
        }
    }

    // ============================================================
    // 1. 前置检查：所有工具必须在仓库内
    // ============================================================

    static void TestToolchain()
    {
        var vcpkgRoot = ResolveVcpkgRoot();
        var vcpkgInstalled = Path.Combine(vcpkgRoot, "installed", "x64-windows-static");

        var required = new (string Name, string Path)[]
        {
            ("CMake", CmakeExe),
            (".NET SDK", DotnetExe),
            ("vcpkg 工具链", Path.Combine(vcpkgRoot, "scripts", "buildsystems", "vcpkg.cmake")),
            ("vcpkg nettle", Path.Combine(vcpkgInstalled, "lib", "nettle.lib")),
        };

        if (Installer)
        {
            // Inno Setup 只入库了安装器（innosetup-*.exe），ISCC.exe 等运行时
            // 文件由安装器解压出来、体积大且可复现，被 .gitignore 排除。
            // 干净 clone 后第一次 -Installer 时自动静默解压，避免「请重新
            // clone」这种空头支票（重新 clone 也还是没有）。
            if (!File.Exists(IsccExe))
            {
                var innoDir = Path.GetDirectoryName(IsccExe)!;
                var installerExe = Directory.Exists(innoDir)
                    ? Directory.GetFiles(innoDir, "innosetup-*.exe").FirstOrDefault()
                    : null;
                if (installerExe == null)
                {
                    throw new BuildException($"Inno Setup 安装器缺失：{innoDir}\\innosetup-*.exe");
                }
                Log($"=== 首次解压 Inno Setup（{Path.GetFileName(installerExe)}）===", ConsoleColor.Cyan);
                var psi = new ProcessStartInfo(installerExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var a in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NOICONS", $"/DIR={innoDir}" })
                {
                    psi.ArgumentList.Add(a);
                }
                using var proc = Process.Start(psi)!;
                proc.WaitForExit();
                if (proc.ExitCode != 0 || !File.Exists(IsccExe))
                {
                    throw new BuildException($"Inno Setup 解压失败（退出码 {proc.ExitCode}）");
                }
            }
            required = [.. required, ("Inno Setup", IsccExe)];
        }

        var missing = required.Where(r => !File.Exists(r.Path)).ToList();
        if (missing.Count > 0)
        {
            throw new BuildException(
                "工具链不完整。仓库应当自带全部依赖——\n" +
                string.Join("\n", missing.Select(m => $"  {m.Name}\n    {m.Path}")) +
                "\n\n请重新完整 clone 仓库（不要用 --depth 1 之外的裁剪）。");
        }
    }

    static string ResolveVcpkgRoot()
    {
        var repoVcpkg = Path.Combine(ToolDir, "vcpkg");
        if (File.Exists(Path.Combine(repoVcpkg, "scripts", "buildsystems", "vcpkg.cmake")))
        {
            return repoVcpkg;
        }

        // 兜底候选：环境变量优先，其次各盘根目录下的 vcpkg（vcpkg 文档
        // 的默认安装位置就是 <盘符>:\vcpkg）。不写死任何本机专属路径。
        var candidates = new List<string>();
        var envRoot = Environment.GetEnvironmentVariable("VCPKG_ROOT");
        if (!string.IsNullOrEmpty(envRoot)) candidates.Add(envRoot);
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "vcpkg"));
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType == DriveType.Fixed && drive.IsReady)
            {
                candidates.Add(Path.Combine(drive.RootDirectory.FullName, "vcpkg"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) &&
                File.Exists(Path.Combine(candidate, "scripts", "buildsystems", "vcpkg.cmake")))
            {
                return candidate;
            }
        }

        throw new BuildException(
            "找不到 vcpkg。仓库内应有 tool/vcpkg（零配置构建）；\n" +
            "若已删除，请重新 clone 或用 bootstrap-vcpkg.bat 初始化。\n" +
            "也可设置环境变量 VCPKG_ROOT 指向外部 vcpkg（x64-windows-static 三元组）。");
    }

    // ============================================================
    // 3. 原生核心
    // ============================================================

    static void NativeConfigure()
    {
        // 构建目录已存在就跳过手动 configure。
        //
        // 为什么：每次 `cmake -S -B` 都会重写 build.ninja，ninja 于是认为
        // 所有目标都过期 → 全量重编 75 个编译单元（约 30 秒）。
        // 而 ninja 的 build.ninja 里本来就带 Re-running CMake 规则——
        // CMakeLists / *.cmake 变了，`cmake --build` 会自己触发重配。
        // 所以除非是全新构建（没有 CMakeCache.txt），不需要手动跑 configure。
        //
        // 但必须强制重配的例外：-D 参数是 CACHE 变量，一旦写进 cache 就锁死
        // ——ninja 的自动重配**不携带** build.cs 里的 -D 参数，所以错值会
        // 永远跟着（安装包 Source 指向不存在的目录、改了编译选项却不生效）。
        // 这里把整个参数表算个哈希存进 .build-args.sha256 比对，任何 -D 变化
        // 都会触发重配。
        var cacheFile = Path.Combine(NativeBuildDir, "CMakeCache.txt");
        var stampFile = Path.Combine(NativeBuildDir, ".build-args.sha256");

        // CMake 参数值统一转正斜杠，否则反斜杠会被当成转义序列。
        // 工具链和 CI 完全一致：Visual Studio 生成器 + MSVC + vcpkg 静态库。
        // 不用 Ninja/MinGW——本地和 CI 编出不同的东西，排查时最要命。
        var vcpkgRoot = ResolveVcpkgRoot();
        var cmakeArgs = new List<string>
        {
            "-S", ToCMakePath(Root),
            "-B", ToCMakePath(NativeBuildDir),
            "-A", "x64",
            $"-DCMAKE_TOOLCHAIN_FILE={ToCMakePath(Path.Combine(vcpkgRoot, "scripts", "buildsystems", "vcpkg.cmake"))}",
            "-DVCPKG_TARGET_TRIPLET=x64-windows-static",
            "-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded",
            "-DENABLE_H264=ON",
            "-DENABLE_AUDIO=ON",
            "-DENABLE_GNUTLS=OFF",
            // nettle 提供 DH(30) 认证（macOS 屏幕共享只给这一种）。
            "-DENABLE_NETTLE=ON",
            // 不编 FLTK 查看器（BUILD_VIEWER）。产品是 WPF 前端 + 原生 Core，
            // FLTK 那套 GUI 只有 src/vncviewer 里一堆没人链接的 .cxx，
            // 编出来也不进发布目录、不进安装包。关掉省一半编译时间。
            // 注意 src/vncviewer 不能整目录删：AudioOutput*.cxx 三个文件
            // 被 TuPigVNC.Core 复用（见该工程 CMakeLists）。
            "-DBUILD_VIEWER=OFF",
            // 发布目录必须和 WpfPublish 的 --output 一致（PublishDir =
            // tmp/build/publish）。CMake 的默认值是 ${CMAKE_BINARY_DIR}/publish，
            // 即 tmp/build/native/publish——和实际发布位置差一个 native 层级。
            // 不显式传的话：CMakeCache 一旦被首次配置写死成错误值就永不再看
            // 默认，干净 clone / -Clean / 新机器构建安装包时 iscc 找不到
            // publish\bin\*，安装包打不出来。CI 用 ci-native 目录天然一致，所以
            // 一直是「本地挂、CI 正常」。
            //
            // 必须配 -U 一起用：CACHE 变量一旦有值，-D 不会覆盖它（CMake 只在
            // 变量「未设」时采用 -D 的值）。-U 先删掉旧 cache 项，-D 才生效，
            // 否则改过路径的机器上残留的错值会一直跟着。
            "-UTUPIGVNC_PUBLISH_DIR",
            $"-DTUPIGVNC_PUBLISH_DIR={ToCMakePath(PublishDir)}",
        };

        // 参数表哈希：换了编译器 / 依赖路径 / 构建类型等任何 -D 都算过期。
        var argsHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", cmakeArgs))));

        if (File.Exists(cacheFile))
        {
            var expected = ToCMakePath(PublishDir);
            var cached = ReadCacheEntry(cacheFile, "TUPIGVNC_PUBLISH_DIR");
            var cachedArgs = File.Exists(stampFile) ? File.ReadAllText(stampFile).Trim() : "";

            if (cached == expected && cachedArgs == argsHash)
            {
                Log("=== 原生构建已配置，跳过 configure ===", ConsoleColor.DarkGray);
                return;
            }

            Log("=== 配置已过期（发布目录或 -D 参数变化），强制重配 ===", ConsoleColor.Yellow);
            // 清掉 cache 里的发布目录，让 -D 重新生效（-U 之外再兜一次，
            // 兼容旧 cache 没有 -U 处理的历史状态）。
            var content = File.ReadAllText(cacheFile);
            content = System.Text.RegularExpressions.Regex.Replace(
                content, @"^TUPIGVNC_PUBLISH_DIR:PATH=.*$", "TUPIGVNC_PUBLISH_DIR:PATH=",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            File.WriteAllText(cacheFile, content);
        }

        Log("=== 配置原生构建 ===", ConsoleColor.Cyan);
        RunProcess(CmakeExe, cmakeArgs, "CMake 配置失败");

        // 配置成功后再写哈希：失败了不能留下「已配置」的假象。
        File.WriteAllText(stampFile, argsHash);
    }

    static void NativeBuild()
    {
        Log("=== 编译原生核心 DLL ===", ConsoleColor.Cyan);

        // 产品构建只编 TuPigVNC.Core，不含任何测试目标。
        // Visual Studio 生成器是多配置的，必须显式 --config Release
        // （Ninja 生成器靠 CMAKE_BUILD_TYPE，VS 生成器不认那个变量）。
        RunProcess(CmakeExe,
            ["--build", NativeBuildDir, "--config", "Release", "--target", "TuPigVNC.Core", "--parallel"],
            "原生核心编译失败");

        if (!File.Exists(CoreDllPath))
        {
            throw new BuildException($"编译未产出预期 DLL：{CoreDllPath}");
        }
        Log($"  [OK] {CoreDllPath}", ConsoleColor.Green);
    }

    // ============================================================
    // 4. WPF 前端
    // ============================================================

    static void WpfPublish(string stage)
    {
        Log("=== 发布 WPF 前端 ===", ConsoleColor.Cyan);

        var csproj = Path.Combine(Root, "src", "ui", "TuPigVNC.Wpf", "TuPigVNC.Wpf.csproj");

        // 版本号的唯一事实来源是 CMakeLists.txt 的 set(VERSION x.y.z)；
        // Directory.Build.props 里的 fallback 只是给 IDE 单独打开 csproj 时
        // 用的。两者不会自动同步——不传 -p:Version 的话，改 CMakeLists 版本
        // 后本地构建的 TuPigVNC.dll 版本号不变，「检查更新」会拿旧版本号
        // 误判（以为线上更新而反复提示，或反过来不提示）。
        var buildVersion = ReadVersion();

        RunProcess(DotnetExe,
        [
            "publish", csproj, "--disable-build-servers",
            "--configuration", "Release",
            "--runtime", "win-x64",
            "--self-contained", "true",
            "-p:Platform=x64",
            $"-p:Version={buildVersion}",
            $"-p:TupigVncBuildDir={NativeBuildDir}",
            $"-p:RestoreConfigFile={Path.Combine(Root, "NuGet.Config")}",
            "--output", stage,
        ], "dotnet publish 失败");

        // 用刚构建的 DLL 覆盖，避免 PreserveNewest 留下旧文件
        var destCore = Path.Combine(stage, "TuPigVNCCore.dll");
        File.Copy(CoreDllPath, destCore, overwrite: true);
        Log($"  [OK] {destCore}", ConsoleColor.Green);
    }

    // ============================================================
    // 5. 产物重排：bin/ + lib/ 分层
    // ============================================================

    /// <summary>
    /// 把扁平的 dotnet publish 目录重排成 bin\ + lib\。
    ///
    /// 原理：自包含 .NET 的 hostpolicy/coreclr 等被 host 硬编码从 exe
    /// 同目录加载，挪走就报「找不到 hostpolicy」；其余纯托管程序集进
    /// lib\，deps.json 的 runtime 路径改 ../lib/xxx.dll。
    /// </summary>
    static void RestructurePublishLayout(string? publishDirOverride = null)
    {
        Log("=== 重排发布目录（bin/ + lib/）===", ConsoleColor.Cyan);
        var publishDir = publishDirOverride ?? PublishDir;
        if (!Directory.Exists(publishDir))
        {
            throw new BuildException($"发布目录不存在：{publishDir}");
        }

        var dir = Path.GetFullPath(publishDir);
        var keepInBin = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clretwrc.dll", "clrgc.dll", "clrgcexp.dll", "clrjit.dll", "coreclr.dll",
            "hostfxr.dll", "hostpolicy.dll", "msquic.dll",
            "System.Private.CoreLib.dll", "System.IO.Compression.Native.dll",
            "Microsoft.DiaSymReader.Native.amd64.dll", "mscordaccore.dll",
            "mscordbi.dll", "createdump.exe",
            "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll",
            "vcruntime140_cor3.dll", "wpfgfx_cor3.dll", "ijwhost.dll", "DirectWriteForwarder.dll",
            "TuPigVNC.exe", "TuPigVNC.dll", "TuPigVNCCore.dll",
            "TuPigVNC.deps.json", "TuPigVNC.runtimeconfig.json",
            /* 不含 TuPigVNC.pdb：发布目录不带调试符号（崩溃排查走文本
               crash 日志，不依赖 pdb；需要符号时本地构建）。 */
        };
        var keepPatterns = new[] { new System.Text.RegularExpressions.Regex(@"^mscordaccore_amd64_amd64_.*\.dll$") };

        bool Keep(string name) =>
            keepInBin.Contains(name) || keepPatterns.Any(p => p.IsMatch(name));

        var binDir = Path.Combine(dir, "bin");
        var libDir = Path.Combine(dir, "lib");

        var rootDlls = Directory.GetFiles(dir, "*.dll");
        if (rootDlls.Length == 0
            && File.Exists(Path.Combine(binDir, "TuPigVNC.exe"))
            && Directory.Exists(libDir))
        {
            Log("  已是 bin\\ + lib\\ 结构，跳过重排。", ConsoleColor.DarkGray);
            PruneSatelliteLanguages(binDir);
            // pdb 同样不入发布目录（即使本次重排被跳过也要清——
            // 上一版发布可能带出来）。
            var stalePdb = Path.Combine(binDir, "TuPigVNC.pdb");
            if (File.Exists(stalePdb))
            {
                File.Delete(stalePdb);
                Log("  已移除发布目录中的 TuPigVNC.pdb", ConsoleColor.Green);
            }
            return;
        }

        if (Directory.Exists(binDir)) Directory.Delete(binDir, recursive: true);
        if (Directory.Exists(libDir)) Directory.Delete(libDir, recursive: true);
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(libDir);

        var moved = 0;
        foreach (var file in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(file);
            if (Keep(name))
            {
                File.Move(file, Path.Combine(binDir, name), overwrite: true);
            }
            else if (Path.GetExtension(name).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            {
                File.Move(file, Path.Combine(libDir, name), overwrite: true);
                moved++;
            }
            else
            {
                File.Move(file, Path.Combine(binDir, name), overwrite: true);
            }
        }
        Log($"  移入 lib\\: {moved} 个托管 DLL", ConsoleColor.Green);

        foreach (var cultureDir in Directory.GetDirectories(dir))
        {
            var name = Path.GetFileName(cultureDir);
            if (name is "bin" or "lib") continue;
            Directory.Move(cultureDir, Path.Combine(binDir, name));
        }
        PruneSatelliteLanguages(binDir);

        var depsPath = Path.Combine(binDir, "TuPigVNC.deps.json");
        if (!File.Exists(depsPath))
        {
            throw new BuildException($"找不到 deps.json：{depsPath}");
        }

        // 结构化改写 deps.json：这就是必须用 C# 而不是批处理的理由。
        // 嵌套三层（targets → 包名 → runtime/resources → 文件路径），
        // 手写 JSON 解析器在 bat 里几乎不可能可靠。
        var deps = JsonNode.Parse(File.ReadAllText(depsPath))!;
        var targets = deps["targets"]!.AsObject();
        var winTarget = targets.FirstOrDefault(kv =>
            kv.Key.Contains("win-x64", StringComparison.OrdinalIgnoreCase)).Value;
        if (winTarget == null)
        {
            throw new BuildException("deps.json 里找不到 win-x64 目标");
        }

        var rewritten = 0;
        foreach (var (_, pkg) in winTarget.AsObject())
        {
            foreach (var section in new[] { "runtime", "resources" })
            {
                if (pkg?[section] is not JsonObject entries) continue;
                var newEntries = new JsonObject();
                foreach (var (propName, propValue) in entries)
                {
                    // 只要这个 DLL 留在 bin\（keepInBin），deps 就必须写扁平名。
                    // 写成 ../lib/xxx.dll 的话：文件在 bin\，deps 却指向 lib\，
                    // 除了少数 host 有回退能蒙混过关，WPF 原生加载器（如
                    // DirectWriteForwarder）会直接 FileNotFoundException——
                    // 安装完一启动就崩，而构建脚本还报成功。
                    var flatName = Path.GetFileName(propName);
                    if (propName.StartsWith("../lib/", StringComparison.Ordinal))
                    {
                        newEntries[propName] = propValue?.DeepClone();
                    }
                    else if (Keep(flatName))
                    {
                        newEntries[flatName] = propValue?.DeepClone();
                    }
                    else
                    {
                        newEntries[$"../lib/{propName}"] = propValue?.DeepClone();
                        rewritten++;
                    }
                }
                pkg[section] = newEntries;
            }
        }
        File.WriteAllText(depsPath, deps.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Log($"  deps.json 重写: {rewritten} 条 runtime 路径 → ../lib/", ConsoleColor.Green);

        var leftover = Directory.GetFiles(binDir, "*.dll")
            .Select(Path.GetFileName)
            .Where(n => !Keep(n!))
            .ToList();
        if (leftover.Count > 0)
        {
            throw new BuildException($"bin\\ 仍残留未重排的 DLL：{string.Join(", ", leftover)}");
        }

        var libCount = Directory.GetFiles(libDir, "*.dll").Length;
        if (libCount == 0)
        {
            throw new BuildException("lib\\ 为空，重排失败");
        }
        var binCount = Directory.GetFiles(binDir).Length;
        Log($"  [OK] bin\\ 有 {binCount} 个文件，lib\\ 有 {libCount} 个 DLL", ConsoleColor.Green);
    }

    // ============================================================
    // 6. 产物校验
    // ============================================================

    static void Promote(string stage, string logs)
    {
        var previous = Path.Combine(logs, $"publish-previous-{Guid.NewGuid():N}");
        // 保留目录本身；先移走旧入口，最后放入新入口，失败按逆序回滚。
        Directory.CreateDirectory(PublishDir);
        RejectLinks(PublishDir);
        static void RejectLinks(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new BuildException($"发布目录包含重解析点：{dir}");
            foreach (var sub in Directory.GetDirectories(dir)) RejectLinks(sub);
        }
        var journal = new Stack<(string From, string To)>();
        void Transfer(string from, string to, bool installing)
        {
            // 普通发布只替换程序文件，不搬走运行时生成的配置和日志。
            var files = new[] { "bin", "lib" }
                .Select(dir => Path.Combine(from, dir))
                .Where(Directory.Exists)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories));
            foreach (var file in files.OrderBy(f => (Path.GetFileName(f) == "TuPigVNC.exe") == installing))
            {
                var dest = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest);
                journal.Push((file, dest));
            }
        }
        try
        {
            Transfer(PublishDir, previous, false);
            Transfer(stage, PublishDir, true);
            VerifyPublishOutput(PublishDir);
        }
        catch
        {
            foreach (var (from, to) in journal) File.Move(to, from);
            throw;
        }
        if (Directory.Exists(previous)) Log($"  上一版：{previous}", ConsoleColor.Gray);
    }

    // 发布不变量：核心与本轮原生输出逐字节一致，所有 vnc_ 导入均由该库提供。
    static void VerifyCore(string publishDir, string nativePath)
    {
        if (Directory.EnumerateFiles(publishDir, "TuPigVNC.Core.dll", SearchOption.AllDirectories).Any())
            throw new BuildException("发布目录残留旧版 TuPigVNC.Core.dll");
        var bin = Path.Combine(publishDir, "bin");
        var core = Path.GetFullPath(Path.Combine(bin, "TuPigVNCCore.dll"));
        using var source = File.OpenRead(nativePath);
        using var published = File.OpenRead(core);
        var hash = Convert.ToHexString(SHA256.HashData(source));
        if (hash != Convert.ToHexString(SHA256.HashData(published)))
            throw new BuildException("原生核心与发布副本 SHA-256 不一致");

        using var pe = new PEReader(File.OpenRead(Path.Combine(bin, "TuPigVNC.dll")));
        var metadata = pe.GetMetadataReader();
        int count = 0;
        var library = NativeLibrary.Load(core);
        try
        {
            foreach (var handle in metadata.MethodDefinitions)
            {
                var import = metadata.GetMethodDefinition(handle).GetImport();
                if (import.Module.IsNil) continue;
                string name = metadata.GetString(import.Name);
                if (!name.StartsWith("vnc_", StringComparison.Ordinal)) continue;
                string module = metadata.GetString(metadata.GetModuleReference(import.Module).Name);
                if (module is not ("TuPigVNCCore" or "TuPigVNCCore.dll") ||
                    !NativeLibrary.TryGetExport(library, name, out _))
                    throw new BuildException($"原生接口不匹配：{module} / {name}");
                count++;
            }
        }
        finally { NativeLibrary.Free(library); }
        if (count == 0) throw new BuildException("托管程序没有原生核心导入");
        Log($"  [OK] 核心 SHA-256={hash}，核对 {count} 个原生接口", ConsoleColor.Green);
    }

    static void VerifyPublishOutput(string stage)
    {
        var binDir = Path.Combine(stage, "bin");
        var libDir = Path.Combine(stage, "lib");
        VerifyCore(stage, CoreDllPath);
        foreach (var name in new[] { "TuPigVNC.exe", "TuPigVNC.dll", "TuPigVNCCore.dll" })
        {
            var path = Path.Combine(binDir, name);
            if (!File.Exists(path))
            {
                throw new BuildException($"发布产物缺少 {name}（{path}）");
            }
            var size = Math.Round(new FileInfo(path).Length / 1024.0, 1);
            Log($"  [OK] {name} ({size} KB)", ConsoleColor.Green);
        }

        // 运行时程序集必须真的在 lib\ 里。光看「重排没报错」不够——
        // 万一 deps.json 路径和实际目录对不上，exe 能启动但一加载 WPF 就崩，
        // 而构建脚本却「成功」。抽查几个关键托管程序集。
        foreach (var name in new[] { "System.Private.Xml.dll", "PresentationFramework.dll", "System.Linq.dll" })
        {
            var path = Path.Combine(libDir, name);
            if (!File.Exists(path))
            {
                throw new BuildException($"lib\\ 缺少运行时程序集 {name}（重排或 deps.json 有问题）");
            }
        }

        var depsPath = Path.Combine(binDir, "TuPigVNC.deps.json");
        var depsText = File.ReadAllText(depsPath);
        if (!depsText.Contains("../lib/", StringComparison.Ordinal))
        {
            throw new BuildException("deps.json 没有 ../lib/ 路径，重排未生效");
        }
        Log("  [OK] lib\\ 运行时程序集齐全，deps.json 路径已重写", ConsoleColor.Green);

        // 关键自检：bin\ 里的每个 DLL，deps.json 都不能把它指向 ../lib/。
        //
        // 为什么：WPF 的原生加载器（DirectWriteForwarder、wpfgfx 等）只按
        // 「exe 同目录」找文件，不走 deps.json 的相对路径。如果重排时把它
        // 留在 bin\ 却仍写成 ../lib/xxx.dll，构建会「成功」，但用户装完
        // 一启动就 FileNotFoundException——这正是 0bbdfc720 起一直存在的
        // 发布阻断缺陷，而单元测试/E2E 都直接引用 publish\bin 下的 DLL，
        // 绕过了真实布局，永远抓不到。
        var binDlls = Directory.GetFiles(binDir, "*.dll")
            .Select(p => Path.GetFileName(p)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var depsJson = JsonNode.Parse(depsText)!;
        var mismatched = new List<string>();
        foreach (var (_, target) in depsJson["targets"]!.AsObject())
        {
            foreach (var (_, pkg) in target!.AsObject())
            {
                foreach (var section in new[] { "runtime", "resources" })
                {
                    if (pkg?[section] is not JsonObject entries) continue;
                    foreach (var (propName, _) in entries)
                    {
                        var flatName = Path.GetFileName(propName);
                        if (propName == flatName && binDlls.Contains(flatName))
                        {
                            continue; // 扁平名 + 文件确实在 bin\ → 一致
                        }
                        if (propName.StartsWith("../lib/", StringComparison.Ordinal)
                            && binDlls.Contains(flatName))
                        {
                            // 文件在 bin\ 却被写成 ../lib/ → 自相矛盾，必崩
                            mismatched.Add(flatName);
                        }
                    }
                }
            }
        }
        if (mismatched.Count > 0)
        {
            throw new BuildException(
                "bin\\ 里的 DLL 被 deps.json 指向 ../lib/（安装后启动必崩）：" +
                string.Join(", ", mismatched.Distinct(StringComparer.OrdinalIgnoreCase).Order()));
        }
        Log("  [OK] bin\\ 与 deps.json 路径一致（没有自相矛盾的条目）", ConsoleColor.Green);

        // 版本号必须等于 CMakeLists 的 VERSION。构建期就拦住版本漂移——
        // 否则 exe 带着旧版本号出包，「检查更新」会拿错误版本比对。
        var expectedVersion = ReadVersion();
        var exeVersion = FileVersionInfo.GetVersionInfo(
            Path.Combine(binDir, "TuPigVNC.exe")).FileVersion;
        if (exeVersion != expectedVersion)
        {
            throw new BuildException($"版本号不一致：exe 是 {exeVersion}，CMakeLists 是 {expectedVersion}");
        }
        Log($"  [OK] 版本号 {exeVersion} 与 CMakeLists 一致", ConsoleColor.Green);
    }

    // ============================================================
    // 7. Inno 安装包
    // ============================================================

    /// <summary>
    /// 卫星语言精简。不变量：产品界面语言只有简体中文（iss 语言文件
    /// 唯一 ChineseSimplified.isl），.NET 运行时卫星资源只随 zh-Hans
    /// 发布；其余语言目录（cs/de/...）每目录约 650KB，用户系统语言
    /// 不在其中也不会被用到。每次重排后都执行（幂等）——已重排目录
    /// 再次构建时也要清。回退链：系统语言缺资源时 .NET 自动落回
    /// 中性（英文）资源，功能不受损。
    /// 只删「目录里全是 .resources.dll」的语言目录——非语言目录
    /// （用户数据、未知目录）绝不动。
    /// </summary>
    static void PruneSatelliteLanguages(string binDir)
    {
        int removed = 0;
        foreach (var cultureDir in Directory.GetDirectories(binDir))
        {
            if (Path.GetFileName(cultureDir) == "zh-Hans") continue;
            var files = Directory.GetFiles(cultureDir, "*", SearchOption.AllDirectories);
            bool isSatellite = files.Length > 0
                && files.All(f => f.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase));
            if (!isSatellite) continue;
            Directory.Delete(cultureDir, recursive: true);
            removed++;
        }
        Log($"  卫星语言精简：只保留 zh-Hans，移除 {removed} 个语言目录", ConsoleColor.Green);
    }

    static void BuildInstaller()
    {
        Log("=== 生成安装包 ===", ConsoleColor.Cyan);

        var iss = Path.Combine(NativeBuildDir, "release", "tigervnc.iss");
        if (!File.Exists(iss))
        {
            throw new BuildException($"缺少配置后的安装脚本：{iss}");
        }

        // 走 CMake 的 installer 目标，不要直接调 ISCC。
        // 原因：安装包依赖被控端 TuPigVNCServer.exe、wm_hooks.dll 等产物，
        // 这些由各自的目标生成。CMake 的 installer add_custom_target 已经
        // 声明了 DEPENDS，会自动按顺序构建它们（见
        // src/build/release/CMakeLists.txt）；直接调 ISCC 会因缺少
        // {#TUPIGVNC_*} 定义而失败。CI 也是这么走的。
        //
        // 必须传 --config Release：VS 生成器是多配置的，不传就编 Debug。
        // Debug 下 /WX（警告视为错误）会把 C4267/C4996 这类警告升成错误，
        // 构建直接炸；就算编过，打出来的也是 Debug 版运行库，和产品不一致。
        // 之前只有 -Clean 后才会走到这条路径，所以一直没暴露。
        RunProcess(CmakeExe,
            ["--build", NativeBuildDir, "--config", "Release", "--target", "installer"],
            "Inno Setup 编译失败");

        var setup = Path.Combine(NativeBuildDir, "release", "TuPigVNC_x64.exe");
        if (!File.Exists(setup))
        {
            throw new BuildException($"未生成安装包：{setup}");
        }
        Log($"  [OK] {setup}", ConsoleColor.Green);
    }

    // ============================================================
    // 工具方法
    // ============================================================

    /// <summary>CMake 参数里的路径必须用正斜杠：反斜杠会被当成转义序列。</summary>
    static string ToCMakePath(string path) => path.Replace('\\', '/');

    /// <summary>从 CMakeLists.txt 读 VERSION（唯一事实来源）。</summary>
    static string ReadVersion()
    {
        var cmakeLists = Path.Combine(Root, "CMakeLists.txt");
        var match = System.Text.RegularExpressions.Regex.Match(
            File.ReadAllText(cmakeLists), @"^\s*set\(VERSION\s+([0-9]+\.[0-9]+\.[0-9]+)\)",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        if (!match.Success)
        {
            throw new BuildException("无法从 CMakeLists.txt 解析 VERSION，请检查 set(VERSION x.y.z) 行。");
        }
        return match.Groups[1].Value;
    }

    /// <summary>从 CMakeCache.txt 读一个 PATH 类型的 cache 项。</summary>
    static string? ReadCacheEntry(string cacheFile, string key)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            File.ReadAllText(cacheFile), $@"^{key}:PATH=(.*)$",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>跑子进程，非 0 退出码抛 BuildException。</summary>
    static void RunProcess(string exe, IEnumerable<string> args, string failMessage)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new BuildException($"{failMessage}（退出码 {proc.ExitCode}）");
        }
    }

    static void Log(string message, ConsoleColor color)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine(message);
        Console.ForegroundColor = old;
    }
}

/// <summary>
/// 构建环境隔离：只使用仓库内工具，不继承系统 PATH。
/// 用完自动恢复（IDisposable），异常路径也不会漏。
/// </summary>
sealed class BuildEnvironment : IDisposable
{
    readonly Dictionary<string, string?> _previous = [];

    public static BuildEnvironment Apply(string root, string toolDir)
    {
        var env = new BuildEnvironment();
        var envVars = new Dictionary<string, string>
        {
            // PATH 只放仓库内工具 + MSVC 工具链（由 vcvars 提供）。
            // 不用 MinGW：CI 用 MSVC + vcpkg，本地必须一致。
            ["PATH"] = string.Join(';',
                Path.Combine(toolDir, "cmake", "bin"),
                Path.Combine(toolDir, "dotnet"),
                // CMake 的 installer 目标用裸命令名 iscc，
                // 必须让它在 PATH 里找到仓库内装的 Inno Setup。
                Path.Combine(toolDir, "innosetup"),
                @"C:\Windows\system32",
                @"C:\Windows"),

            // .NET 隔离
            ["DOTNET_ROOT"] = Path.Combine(toolDir, "dotnet"),
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_HOME"] = Path.Combine(root, "tmp", "dotnet", "cli-home"),

            // NuGet 缓存全部落到 tmp
            ["NUGET_PACKAGES"] = Path.Combine(root, "tmp", "nuget", "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(root, "tmp", "nuget", "http-cache"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(root, "tmp", "nuget", "plugins-cache"),

            // 注意：TEMP/TMP 不在这里设。dotnet run --file 会在 Main 之前
            // 把本脚本编译进 %TEMP%\dotnet\runfile\，而 -Clean 要删
            // tmp\build\——若 TEMP 落在 tmp\build\ 里，正在运行的 build.dll
            // 被锁住删不掉。build.cmd 在调 dotnet 之前就把 TEMP 指到
            // logs\build-temp，两者完全解耦。
        };

        foreach (var (name, value) in envVars)
        {
            env._previous[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
            if (name is "DOTNET_CLI_HOME" or "NUGET_PACKAGES" or "NUGET_HTTP_CACHE_PATH"
                or "NUGET_PLUGINS_CACHE_PATH" or "TEMP" or "TMP")
            {
                Directory.CreateDirectory(value);
            }
        }
        return env;
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        _previous.Clear();
    }
}
