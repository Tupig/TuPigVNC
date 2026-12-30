// 本脚本自己的编译产物（build.dll）不落在 logs\cache\build\ 里。
//
// 为什么：build.cmd -Clean 要删整个 logs\cache\build\，删的时候正在运行的
// build.dll 被锁死，报「Access to the path 'build.dll' is denied」。
//
// 为什么不在这里用 `#:property BaseOutputPath=...` 覆盖：那属于
// 「MSBuild 已经用完之后才修改」，MSBuild 每次都报 MSB3539 警告
// （用户要求构建零 warning）。官方指定的唯一合法位置是
// Directory.Build.props——它在 Microsoft.Common.props 内部、
// BaseIntermediateOutputPath 取默认值之前被导入。
// 实际设置在 Directory.Build.props 里，按 MSBuildProjectName == 'build.cs'
// 精确匹配本脚本，不影响 WPF 工程。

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
//   build.cmd -Clean          先清空 logs\cache\build\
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

    // 测试用的安装包 AppId。设置环境变量 TUPIGVNC_TEST_APP_ID 后，
    // 打出来的安装包用**隔离的注册项**，不会碰用户正式安装的
    // HKLM\...\Uninstall\TuPigVNC_is1。
    //
    // 为什么需要它：安装器必然要写卸载注册项（Inno 用 AppId 决定键名），
    // 哪怕装到临时目录也会改写同名键——2026-12-19 的真实故障就是这么来的
    // （CI 冒烟测试把用户的 InstallLocation 冲成了临时目录）。
    // 用隔离 AppId 打测试包，是唯一能做到「装完不影响正式安装」的办法。
    //
    // ⚠️ 值里**不要**自己加 "_is1"：Inno 会自动拼这个后缀
    // （见 .claude/handoff-keng.md 的 K-115）。
    static readonly string? TestAppId = Environment.GetEnvironmentVariable("TUPIGVNC_TEST_APP_ID");

    // 工具目录名（2026-12-18 从 tool 迁到 third_party，与 .gitignore、
    // .gitattributes 的规则一致）。改了这里必须同步改：
    //   .githooks/post-checkout、.githooks/post-merge（钩子里也找 dotnet.exe）
    //   .github/workflows/msvc.yml、src/build/NuGet.Config、src/build/release/CMakeLists.txt
    static readonly string ToolDir = Path.Combine(Root, "third_party");
    // 构建产物目录：2026-12-18 从 tmp/build 迁到 logs/cache/build。
    // 理由：缓存统一在 logs/cache/<依赖名>/（见
    // .claude/rules/dependency-cache-layout.md），仓库根不该再有 tmp/。
    static readonly string BuildRoot = Path.Combine(Root, "logs", "cache", "build");
    static readonly string CmakeExe = Path.Combine(ToolDir, "cmake", "bin", "cmake.exe");
    static readonly string DotnetExe = Path.Combine(ToolDir, "dotnet", "dotnet.exe");
    static readonly string IsccExe = Path.Combine(ToolDir, "innosetup", "ISCC.exe");

    // 原生构建树：与 WPF 工程里的 TupigVncBuildDir 保持一致。
    // 用 Visual Studio 生成器（和 CI 一致），产物在 Release\ 子目录下。
    static readonly string NativeBuildDir = Path.Combine(BuildRoot, "native");
    static readonly string CoreDllPath = Path.Combine(
        NativeBuildDir, "ui", "TuPigVNCCore", "Release", "TuPigVNCCore.dll");
    static readonly string PublishDir = Path.Combine(BuildRoot, "publish");

    // ============================================================
    // 入口
    // ============================================================

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        // --restructure <publishDir> <nativeCore>：CI 用。把已发布的扁平目录
        // 重排成 bin\ + lib\，校验后生成发布清单，不跑其他构建步骤。
        // 参数必须恰好 3 个且先于重排检查；VerifyCore 是清单的前置门，
        // 不允许跳过（2 参跳校验、4 参多参混过都出过反例）。
        if (args.Length > 0 && args[0] == "--restructure")
        {
            if (args.Length != 3)
            {
                Console.Error.WriteLine("用法: build.cs --restructure <publish-dir> <native-core-dll>");
                return 2;
            }
            try
            {
                RestructurePublishLayout(args[1]);
                VerifyCore(args[1], args[2]);
                GenerateWpfManifest(args[1]);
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
                // 不变量：校验和安装包使用同一份本轮 stage；打包失败不得切换发布目录。
                var stage = Path.Combine(logs, $"publish-stage-{Guid.NewGuid():N}");
                Step("原生配置", () => NativeConfigure(stage));
                Step("原生编译", NativeBuild);
                Step("WPF 发布", () => WpfPublish(stage));
                Step("目录重排", () => RestructurePublishLayout(stage));
                Step("产物校验", () => VerifyPublishOutput(stage));
                Step("发布清单", () => GenerateWpfManifest(stage));
                if (Installer)
                    Step("生成安装包", BuildInstaller);
                Step("切换发布目录", () => Promote(stage, logs));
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
            "找不到 vcpkg。仓库内应有 third_party/vcpkg（零配置构建）；\n" +
            "若已删除，请重新 clone 或用 bootstrap-vcpkg.bat 初始化。\n" +
            "也可设置环境变量 VCPKG_ROOT 指向外部 vcpkg（x64-windows-static 三元组）。");
    }

    // ============================================================
    // 3. 原生核心
    // ============================================================

    static void NativeConfigure(string stage)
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
            // 必须显式传这两个：它们是 CMake CACHE 变量，一旦写死就永不再看
            // 新值。仓库目录改名（tool → third_party）后，旧 cache 里残留的
            // G:/VNCView/tool/vcpkg/installed 会让 configure 继续去找
            // 已不存在的目录，报「include could not find requested file」。
            // 显式传值后路径永远跟着 vcpkgRoot 走，且变化会进下面的参数哈希
            // → 触发强制重配。
            //
            // -U 必须配 -D 一起用：CACHE 变量「已有值」时 -D 不会覆盖它
            // （CMake 只在变量未设时采用 -D 的值）。-U 先删掉旧 cache 项，
            // -D 才生效。否则改过路径的机器上残留的错值会一直跟着。
            "-UVCPKG_INSTALLED_DIR",
            $"-DVCPKG_INSTALLED_DIR={ToCMakePath(Path.Combine(vcpkgRoot, "installed"))}",
            "-UZ_VCPKG_ROOT_DIR",
            $"-DZ_VCPKG_ROOT_DIR={ToCMakePath(vcpkgRoot)}",
            // 注意：这里**不能**加 -UCMAKE_TOOLCHAIN_FILE。
            //
            // 加了会出 unused-cli 警告（构建要求零 warning）：CMake 的
            // unused-cli 判据是「本次 configure 有没有真正用到这个命令行
            // 变量」。首次配置时 -U 清掉 cache 里的旧值、-D 重设，CMake
            // 认为用过了；但**已有 cache 的目录**上再 configure，cache 里
            // 已经有该变量，-U 把它清掉之后没有任何代码路径再读它 ——
            // 于是判为「手动指定但项目没用」，报 unused-cli。
            //
            // 而且 -U 在 -D 之后的话会把 CMAKE_TOOLCHAIN_FILE 从 cache 里
            // 彻底删掉（实测），工具链路径丢失。
            //
            // 换盘符（G: → D:）导致工具链路径漂移的问题，改由下面的
            // 「工具链路径漂移自愈」兜底——它比对的是 CMakeSystem.cmake 里
            // 实际写着的路径与本次要用的路径，不依赖前缀。
            $"-DCMAKE_TOOLCHAIN_FILE={ToCMakePath(Path.Combine(vcpkgRoot, "scripts", "buildsystems", "vcpkg.cmake"))}",
            "-DVCPKG_TARGET_TRIPLET=x64-windows-static",
            "-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded",
            "-DENABLE_H264=ON",
            "-DENABLE_AUDIO=ON",
            "-DENABLE_GNUTLS=OFF",
            // nettle 提供 DH(30) 认证（macOS 屏幕共享只给这一种）。
            "-DENABLE_NETTLE=ON",
            // 不编 FLTK 查看器。FLTK 那套 GUI 只有 src/vncviewer 里一堆没人
            // 链接的 .cxx，编出来也不进发布目录、不进安装包。
            // 注意 src/vncviewer 不能整目录删：AudioOutput*.cxx 三个文件
            // 被 TuPigVNC.Core 复用（见该工程 CMakeLists）。
            //
            // 这里不再传 -DBUILD_VIEWER=OFF：FLTK 查看器已于 2026-12-11
            // 从 CMakeLists.txt 整体移除，变量已无人读取。CMake 见到
            // 「手动指定但项目没用的变量」会报 unused-cli warning，
            // 而构建要求零 warning。
            // 发布目录必须和 WpfPublish 的 --output 一致（PublishDir =
            // logs/cache/build/publish）。CMake 的默认值是 ${CMAKE_BINARY_DIR}/publish，
            // 即 logs/cache/build/native/publish——和实际发布位置差一个 native 层级。
            // 不显式传的话：CMakeCache 一旦被首次配置写死成错误值就永不再看
            // 默认，干净 clone / -Clean / 新机器构建安装包时 iscc 找不到
            // publish\bin\*，安装包打不出来。CI 用 ci-native 目录天然一致，所以
            // 一直是「本地挂、CI 正常」。
            //
            // 必须配 -U 一起用：CACHE 变量一旦有值，-D 不会覆盖它（CMake 只在
            // 变量「未设」时采用 -D 的值）。-U 先删掉旧 cache 项，-D 才生效，
            // 否则改过路径的机器上残留的错值会一直跟着。
            "-UTUPIGVNC_PUBLISH_DIR",
            $"-DTUPIGVNC_PUBLISH_DIR={ToCMakePath(stage)}",
            // 依赖库路径：必须每次都清掉 cache 里的旧查找结果，让
            // find_library 重搜。
            //
            // 根因：vcpkg 工具链把 debug/lib 插到 CMAKE_PREFIX_PATH 最前面，
            // find_library 会先命中 debug 版静态库。Debug 版静态库内嵌
            // Debug CRT 依赖（LIBCMTD），链进 Release 产物（用 /MT 即 LIBCMT）
            // 就报 LNK4098「默认库 LIBCMTD 与其他库的使用冲突」。
            //
            // FindNettle.cmake / FindGMP.cmake 已经显式优先 Release 目录，
            // 但那只在「重新搜索」时才生效——find_library 的结果一旦写进
            // CMakeCache.txt 就永不重搜。所以这里必须 -U 清掉旧值，
            // 否则改了 Find 模块也不生效（cache 里仍锁着 debug 路径）。
            //
            // JPEG/ZLIB 不在此列：CMake 内置的 FindJPEG/FindZLIB 用
            // JPEG_LIBRARY_RELEASE / ZLIB_LIBRARY_RELEASE 分开存 Debug 与
            // Release，Release 构建本来就选对。
            "-UNettle_LIBRARY",
            "-UHogweed_LIBRARY",
            "-UGMP_LIBRARY",
            // 安装包的 AppId：必须每轮清掉 cache 里的旧值，否则改了
            // src/build/release/CMakeLists.txt 里的默认值也不生效
            // （CACHE 变量「已有值」时，set(... CACHE ...) 不会覆盖它）。
            //
            // 2026-12-19 实测踩到：默认值曾是 TuPigVNC_is1，Inno 又自动追加
            // "_is1"，卸载注册项键名变成 TuPigVNC_is1_is1，与历史版本的
            // TuPigVNC_is1 对不上 → 老用户升级变成「装两份」而不是覆盖升级
            // （证据：E:\Program Files\TuPigVNC 下同时有 unins000 和 unins001）。
            // 默认值已改回 TuPigVNC，这里加 -U 让修正真正落地。
            //
            // 不会触发 unused-cli 警告：这个变量每次 configure 都会被
            // configure_file(tigervnc.iss.in tigervnc.iss @ONLY) 读到。
            "-UTUPIGVNC_APP_ID",
        };

        // 测试包用隔离的 AppId：注册项完全独立，装到临时目录也不会
        // 改写用户正式安装的 TuPigVNC_is1。必须配 -D 一起传——
        // -U 刚把 cache 清掉了，-D 才能把测试值写进去。
        if (!string.IsNullOrWhiteSpace(TestAppId))
        {
            cmakeArgs.Add($"-DTUPIGVNC_APP_ID={TestAppId}");
            Log($"[OK] 安装包使用隔离 AppId：{TestAppId}", ConsoleColor.Cyan);
        }

        // 参数表哈希：换了编译器 / 依赖路径 / 构建类型等任何 -D 都算过期。
        var argsHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", cmakeArgs))));

        if (File.Exists(cacheFile))
        {
            var expected = ToCMakePath(stage);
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

        // 工具链路径漂移自愈。
        //
        // 现象：仓库目录改名（tool → third_party）后，构建目录里残留的
        // CMakeFiles/<ver>/CMakeSystem.cmake 仍写着旧工具链路径：
        //     include("G:/VNCView/tool/vcpkg/scripts/buildsystems/vcpkg.cmake")
        //
        // 为什么这是死锁、不是普通脏缓存：
        //   1. configure 一开始就 include 这个文件（CMakeDetermineSystem.cmake
        //      第 152 行），旧路径的 vcpkg.cmake 已不存在 → 直接 FATAL_ERROR；
        //   2. 生成 CMakeSystem.cmake 的 configure_file 在第 231 行，
        //      位于第 1 步之后 —— 报错时永远走不到；
        //   3. 文件因此永远不会被刷新，下一次 configure 读到同样的旧内容，
        //      再次同样失败。
        // 所以「重跑一次就好」不成立，必须主动清掉陈旧产物。
        //
        // 判定方式：CMakeSystem.cmake 里 include 的工具链路径 ≠ 本次要用的
        // 依赖查找结果的路径漂移。
        //
        // 两类生成物都写死了旧路径：
        //   1. CMakeFiles/<ver>/CMakeSystem.cmake
        //        include("G:/VNCView/tool/vcpkg/scripts/buildsystems/vcpkg.cmake")
        //   2. CMakeCache.txt 里 13 个 find_path/find_library 的结果
        //        （Pixman_INCLUDE_DIR、Nettle_LIBRARY、ZLIB_INCLUDE_DIR ...）
        //        这些结果一旦写入 cache 就永不重搜。工具链目录改名后它们还
        //        指着已不存在的旧路径，生成的 .vcxproj 把不存在的 include
        //        路径传给编译器，报「无法打开包括文件 pixman.h」。
        //
        // 为什么第 1 项是死锁、不是普通脏缓存：
        //   1. configure 一开始就 include 这个文件（CMakeDetermineSystem.cmake
        //      第 152 行），旧路径的 vcpkg.cmake 已不存在 → 直接 FATAL_ERROR；
        //   2. 生成 CMakeSystem.cmake 的 configure_file 在第 231 行，
        //      位于第 1 步之后 —— 报错时永远走不到；
        //   3. 文件因此永远不会被刷新，下一次 configure 读到同样的旧内容，
        //      再次同样失败。
        // 所以「重跑一次就好」不成立，必须主动打破这个循环。
        //
        // 修法：按前缀批量改写所有生成物里的旧路径，不删整个构建目录
        // （那会丢掉几百 MB 编译产物全量重编，也是破坏性最大的做法）。
        // 只改 CMake 自己生成的文本文件，不碰源码、不碰依赖、不碰用户数据。
        //
        // 为什么改写而不是 -U 清掉重搜：find_path 的 HINTS 里可能仍带旧
        // 路径线索，且 13 个变量名分散在多个 Find 模块里，枚举维护成本高、
        // 易漏。前缀替换一次到位，改完后路径依然指向真实存在的目录，
        // 语义完全正确。
        // 用「旧仓库根目录 → 新仓库根目录」做整体替换。
        //
        // 为什么这样更通用：仓库可能整体搬家（换盘符、换目录名、
        // tool → third_party）。生成物里写死的是「旧根目录 + 相对路径」，
        // 只按某个固定前缀替换覆盖不全——旧根目录变了前缀也对不上。
        // DetectOldRepoRoot 从 CMakeSystem.cmake 里反推出旧根目录，
        // 再把整个旧根目录前缀换成新的，覆盖所有派生路径。
        var expectedToolchain = ToCMakePath(
            Path.Combine(vcpkgRoot, "scripts", "buildsystems", "vcpkg.cmake"));
        var oldRepoRoot = DetectOldRepoRoot(NativeBuildDir, expectedToolchain);
        var newRepoRoot = ToCMakePath(Root);

        // 两种漂移形态，要分开处理：
        //
        // ① 仓库整体搬家（换盘符、换目录名）：旧根 ≠ 新根。
        //    把「旧根目录」整个前缀换成「新根目录」，覆盖所有派生路径。
        //
        // ② 仓库内的依赖目录改名（tool → third_party）：根目录没变，
        //    变的是根下的子目录名。DetectOldRepoRoot 推不出旧根（后缀不
        //    匹配 /third_party/vcpkg/...），这种情况单独按 tool 前缀替换。
        var replacements = new List<(string Old, string New)>();
        if (oldRepoRoot is not null &&
            !string.Equals(oldRepoRoot, newRepoRoot, StringComparison.OrdinalIgnoreCase))
        {
            replacements.Add((oldRepoRoot, newRepoRoot));
        }
        var legacyToolPrefix = ToCMakePath(Path.Combine(Root, "tool"));
        if (!string.Equals(legacyToolPrefix, ToCMakePath(ToolDir), StringComparison.OrdinalIgnoreCase))
        {
            replacements.Add((legacyToolPrefix, ToCMakePath(ToolDir)));
        }

        if (replacements.Count > 0)
        {
            Log($"=== 修正生成物里的旧工具链路径（{replacements.Count} 组替换）===",
                ConsoleColor.Yellow);
            var patchedFiles = 0;
            var skippedFiles = new List<string>();
            foreach (var staleFile in EnumerateGeneratedTextFiles(NativeBuildDir))
            {
                try
                {
                    // 必须按字节读写，不能用 ReadAllText/WriteAllText。
                    // 理由：这些生成物的编码不统一——
                    //   - *.vcxproj 是 UTF-8 带 BOM（ef bb bf）
                    //   - *.tlog   是 UTF-16 LE（ff fe）
                    // ReadAllText 会按 UTF-8 解码，UTF-16 的文件会被读成
                    // 乱码；WriteAllText 再写回去就变成 UTF-8，编码被破坏。
                    // MSBuild 的 TLogReader 按 UTF-16 读 tlog，编码一坏，
                    // 增量编译跟踪就失效（要么全量重编，要么报解析错误）。
                    //
                    // 字节级替换对 UTF-8 和 UTF-16 LE 都安全：路径里的
                    // ASCII 字符在两种编码下都是单字节，直接替换字节序列
                    // 不动任何其它字节，也不碰 BOM。
                    var bytes = File.ReadAllBytes(staleFile);
                    var patched = bytes;
                    var hit = false;
                    foreach (var (oldPart, newPart) in replacements)
                    {
                        if (!ContainsAscii(patched, oldPart))
                        {
                            continue;
                        }
                        patched = ReplaceAscii(patched, oldPart, newPart);
                        hit = true;
                    }
                    if (!hit)
                    {
                        continue;
                    }
                    File.WriteAllBytes(staleFile, patched);
                    patchedFiles++;
                }
                catch (IOException ex)
                {
                    // 文件正被占用（编译中、杀毒软件扫描）——跳过，但要记下来。
                    // 不记的话，用户看到的现象是「又死锁了」，根本不知道
                    // 哪个文件没改成功，排查要再走一遍弯路。
                    skippedFiles.Add($"{staleFile}（{ex.Message}）");
                }
                catch (UnauthorizedAccessException ex)
                {
                    skippedFiles.Add($"{staleFile}（{ex.Message}）");
                }
            }
            if (patchedFiles > 0)
            {
                Log($"=== 修正了 {patchedFiles} 个生成文件里的旧工具链路径 ===", ConsoleColor.Yellow);
            }
            if (skippedFiles.Count > 0)
            {
                Log($"=== 有 {skippedFiles.Count} 个生成文件改不了（被占用或无权限），"
                    + "若接下来报「找不到工具链」就是这些文件 ===", ConsoleColor.Yellow);
                foreach (var f in skippedFiles.Take(10))
                {
                    Log($"    {f}", ConsoleColor.DarkGray);
                }
            }
        }

        Log("=== 配置原生构建 ===", ConsoleColor.Cyan);
        RunProcess(CmakeExe, cmakeArgs, "CMake 配置失败");

        // 配置成功后再写哈希：失败了不能留下「已配置」的假象。
        File.WriteAllText(stampFile, argsHash);
    }

    static void NativeBuild()
    {
        Log("=== 编译原生核心 DLL ===", ConsoleColor.Cyan);

        // 产品构建只编 TuPigVNCCore，不含任何测试目标。
        // Visual Studio 生成器是多配置的，必须显式 --config Release
        // （Ninja 生成器靠 CMAKE_BUILD_TYPE，VS 生成器不认那个变量）。
        //
        // ⚠️ 注意：**这里不编被控端 TuPigVNCServer**。
        // 改了 src/platform/windows/ 下的代码后跑 build.cmd，被控端 exe
        // 不会重编（实测踩过：exe 时间戳还是老的，改动没进二进制，
        // 却以为「改了没生效」）。要单独编：
        //
        //   third_party\cmake\bin\cmake.exe --build logs\cache\build\native ^
        //     --config Release --target TuPigVNCServer
        //
        // 为什么不在这里一起编：被控端 exe **不进 WPF 发布目录**
        // （见 build.cs 里 installedSeparately 那段），它只由安装器提供；
        // 而 installer 目标本来就 DEPENDS TuPigVNCServer
        // （src/build/release/CMakeLists.txt），所以 build.cmd -Installer
        // 出的安装包**一定**含最新被控端——正式发包走的就是这条，
        // 不受影响。
        RunProcess(CmakeExe,
            ["--build", NativeBuildDir, "--config", "Release", "--target", "TuPigVNCCore", "--parallel"],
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

        var csproj = Path.Combine(Root, "src", "ui", "TuPigVNCWpf", "TuPigVNCWpf.csproj");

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
            // RestoreConfigFile 不在这里传：Directory.Build.props 里已经全局
            // 指定了 src\build\NuGet.Config（这样别人 clone 后在 IDE 里打开
            // 工程也走同一个离线源）。两处都传容易不一致。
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
        // 不变量（#34，2026-12-18 真机验证）：bin\ 只放**产品自身**的文件，
        // 运行依赖按「原生 / 托管」分到 runtime\ 和 lib\。
        //
        //   bin\       TuPigVNC.exe / TuPigVNC.dll / TuPigVNCCore.dll
        //               deps.json / runtimeconfig.json / 被控端 / zh-Hans\
        //   runtime\   原生运行库（coreclr、hostfxr、hostpolicy、WPF 渲染库…）
        //   lib\       托管程序集
        //
        // 依据（真实安装副本 + 真机 macOS 屏幕共享实测，logs/dll-layout-test/）：
        // 把全部原生库挪进 runtime\ 并同步改写 deps.json 的 native 路径后，
        // 程序正常启动、主窗口出现、连真机收到 88 帧画面、剪贴板 300 KiB
        // 双向一致、无崩溃日志。
        //
        // 历史上这些 DLL 被强制留在 bin\（8d051da48 的注释说 WPF 原生加载器
        // 只认 exe 同目录），实测证明那条限制对**托管发布产物**不成立——
        // 真正的原因是当时的重排脚本只改了 deps.json 的 runtime 段，
        // 没改 native 段。现在两段都改。
        var keepInBin = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TuPigVNC.exe", "TuPigVNC.dll", "TuPigVNCCore.dll",
            "TuPigVNC.deps.json", "TuPigVNC.runtimeconfig.json",
            /* 不含 TuPigVNC.pdb：发布目录不带调试符号（崩溃排查走文本
               crash 日志，不依赖 pdb；需要符号时本地构建）。 */

            // ⚠️ hostfxr.dll / hostpolicy.dll **必须留在 exe 同级**（bin\ 根）。
            //
            // 2026-12-20 实测踩到：把它们挪进 runtime\ 后，程序**在任何环境
            // 下都启动不了**——.NET 的 apphost 只在 exe 同级目录找 hostfxr，
            // 找不到就判定「运行环境缺失」，弹出**假的**
            // 「You must install .NET Desktop Runtime」错误框，
            // 退出码 0x80008083。
            //
            // 官方布局也是这样：<dotnet>\host\fxr\<ver>\hostfxr.dll 与
            // <dotnet>\shared\Microsoft.NETCore.App\<ver>\hostpolicy.dll
            // 是同级的概念，apphost 按 exe 位置推导，不认子目录。
            //
            // 同理 System.Private.CoreLib.dll：hostpolicy 加载它时按
            // deps.json 的 **native 段**路径基准找（runtime/xxx.dll），
            // 所以它必须物理待在 bin\runtime\ 且声明为 runtime/xxx.dll
            // （见下面 deps.json 改写处的特判）。
            "hostfxr.dll", "hostpolicy.dll",
        };
        var keepPatterns = new[] { new System.Text.RegularExpressions.Regex(@"^mscordaccore_amd64_amd64_.*\.dll$") };

        // 必须留在 bin\ 的：产品程序集、以及**非 DLL 的**其它文件。
        bool KeepInBin(string name) => keepInBin.Contains(name);

        // 进 runtime\ 的：原生运行库（deps.json 的 native 段）。
        // 进 lib\ 的：托管程序集（deps.json 的 runtime 段）。

        var binDir = Path.Combine(dir, "bin");
        var libDir = Path.Combine(dir, "lib");
        // runtime 必须建在 **bin 下面**，不能与 bin 平级。
        //
        // 依据是 deps.json 里的路径基准：那些键全部相对 **exe 同级目录**。
        //   - "../lib/xxx.dll" → exe 在 bin\，所以 lib 在 publish\lib\
        //   - "runtime/xxx.dll" → 同样相对 exe，所以 runtime 在
        //     publish\bin\runtime\
        // 早先建在与 bin 平级的 publish\runtime\，于是 exe 找不到运行时
        // （hostpolicy 按 deps.json 的相对路径找 coreclr），
        // 装完一启动就崩。Inno 脚本一直装到 {app}\bin\runtime\ 是对的，
        // 错的是发布目录这一侧。
        var runtimeDir = Path.Combine(binDir, "runtime");

        var rootDlls = Directory.GetFiles(dir, "*.dll");
        if (rootDlls.Length == 0
            && File.Exists(Path.Combine(binDir, "TuPigVNC.exe"))
            && Directory.Exists(libDir)
            && Directory.Exists(runtimeDir)
            && Directory.Exists(Path.Combine(binDir, "zh-Hans")))
        {
            Log("  已是 bin\\ + lib\\ + runtime\\ 结构，跳过重排。", ConsoleColor.DarkGray);
            return;
        }

        if (Directory.Exists(binDir) || Directory.Exists(libDir) || Directory.Exists(runtimeDir) ||
            Directory.GetDirectories(dir).Any(d => !Path.GetFileName(d).Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)))
            throw new BuildException("平铺发布目录含非预期子目录，请使用全新暂存目录。");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(runtimeDir);

        // 先从 deps.json 读出「哪些是原生、哪些是托管」——分类依据是
        // .NET 自己的清单，不是我们猜的文件名。
        var flatDepsPath = Path.Combine(dir, "TuPigVNC.deps.json");
        if (!File.Exists(flatDepsPath))
            throw new BuildException($"找不到 deps.json：{flatDepsPath}");
        var flatDeps = JsonNode.Parse(File.ReadAllText(flatDepsPath))!;
        var flatTargets = flatDeps["targets"]!.AsObject();
        var flatWin = flatTargets.FirstOrDefault(kv =>
            kv.Key.Contains("win-x64", StringComparison.OrdinalIgnoreCase)).Value;
        if (flatWin == null)
            throw new BuildException("deps.json 里找不到 win-x64 目标");

        // 原生库名单：来自 deps.json 的 native 段，**再加上**被 .NET 放进
        // runtime 段的特例（DirectWriteForwarder.dll 就是这样——SDK 把它
        // 声明成 runtime，但它是被原生加载器加载的 .dll）。
        //
        // 为什么不按段分类：按段分会把 DirectWriteForwarder 放进 lib\，
        // 而 WPF 的原生加载器按「exe 同目录 / deps 路径」找它，放错地方
        // 就是安装完一启动就崩。
        var nativeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, pkg) in flatWin.AsObject())
        {
            if (pkg?["native"] is JsonObject natives)
                foreach (var (key, _) in natives)
                    nativeNames.Add(Path.GetFileName(key));
        }
        foreach (var special in new[] { "DirectWriteForwarder.dll" })
            nativeNames.Add(special);

        // 产品运行**不需要**的诊断/调试组件，发布时直接丢弃（2026-12-30）。
        //
        // 不变量：被丢弃的文件必须同时满足三条 ——
        //   ① 只在 deps.json 的 native 段出现（不会有托管代码引用它）；
        //   ② 不是运行时的启动前提（coreclr/clrjit/CoreLib/host* 之外）；
        //   ③ 删掉后程序能编译、启动、跑通实际功能。
        // 任一不满足就必须从本表移除。
        //
        // 逐个说明为什么可以不要：
        //   · mscordaccore.dll —— 与带版本号的
        //     mscordaccore_amd64_amd64_11.0.126.57004.dll **字节完全相同**
        //     （SHA-256 均为 73e1adb3…），是 DAC 的无版本别名。运行时按
        //     带版本的名字加载，短名留给调试器手工附加。
        //   · mscordbi.dll —— 托管调试接口（ICorDebug）。只有调试器用；
        //     产品自身的崩溃处理走文本日志，不依赖它。
        //   · Microsoft.DiaSymReader.Native.amd64.dll —— PDB 符号读取器，
        //     只在需要解析调试符号时加载。发布目录**不含 pdb**
        //     （见 KeepInBin 注释），所以它在这里没有任何用处。
        //   · createdump.exe —— 崩溃转储生成工具，命令行工具，
        //     由 DOTNET_DbgEnableMiniDump 之类的调试开关触发，产品不启用。
        //
        // 合计节省约 4.97 MiB（1.40 + 1.22 + 2.28 + 0.07）。
        var droppedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mscordaccore.dll",
            "mscordbi.dll",
            "Microsoft.DiaSymReader.Native.amd64.dll",
            "createdump.exe",
        };

        var movedLib = 0;
        var movedRuntime = 0;
        foreach (var file in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(file);
            if (droppedNames.Contains(name))
            {
                // 诊断组件：不搬、不登记，直接从发布目录删掉。
                File.Delete(file);
                continue;
            }
            if (KeepInBin(name))
            {
                File.Move(file, Path.Combine(binDir, name), overwrite: true);
            }
            else if (nativeNames.Contains(name)
                     || name.Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))
            {
                // 原生运行库 → runtime\
                // System.Private.CoreLib.dll 也归这里：hostpolicy 按 native 段
                // 基准找它，而 native 段的键都是 runtime/xxx.dll
                // （见上面 deps.json 改写处的说明）。
                File.Move(file, Path.Combine(runtimeDir, name), overwrite: true);
                movedRuntime++;
            }
            else if (Path.GetExtension(name).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            {
                // 托管程序集 → lib\
                File.Move(file, Path.Combine(libDir, name), overwrite: true);
                movedLib++;
            }
            else
            {
                File.Move(file, Path.Combine(binDir, name), overwrite: true);
            }
        }
        Log($"  移入 lib\\: {movedLib} 个托管程序集，runtime\\: {movedRuntime} 个原生库", ConsoleColor.Green);

        foreach (var cultureDir in Directory.GetDirectories(dir))
        {
            var name = Path.GetFileName(cultureDir);
            if (name is "bin" or "lib" or "runtime") continue;
            Directory.Move(cultureDir, Path.Combine(binDir, name));
        }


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

        // 不变量：资源（resources）路径和元数据原样保留；runtime 段指向
        // ../lib/（托管程序集在 lib\，相对 bin\ 是上一级）；native 段指向
        // runtime/（原生库就在 bin\runtime\）。
        //
        // 关键：native 段**以前从不改写**，原生 DLL 全部留在 bin\。
        // 现在原生库搬进 runtime\，就必须同步改 native 段的路径，
        // 否则运行时按旧路径找、找不到就启动失败。
        var rewritten = 0;
        var rewrittenNative = 0;
        foreach (var (_, pkg) in winTarget.AsObject())
        {
            // 托管程序集：bin\ → lib\，路径写成 ../lib/xxx.dll
            // 但原生特例（DirectWriteForwarder）要写 runtime/xxx.dll。
            if (pkg?["runtime"] is JsonObject runtimeEntries)
            {
                var newRuntime = new JsonObject();
                foreach (var (propName, propValue) in runtimeEntries)
                {
                    var flatName = Path.GetFileName(propName);
                    if (propName.StartsWith("../lib/", StringComparison.Ordinal))
                    {
                        newRuntime[propName] = propValue?.DeepClone();
                    }
                    else if (KeepInBin(flatName))
                    {
                        // 产品程序集留在 bin\，路径保持扁平名
                        newRuntime[flatName] = propValue?.DeepClone();
                    }
                    else if (nativeNames.Contains(flatName))
                    {
                        // 原生特例：即使声明在 runtime 段，也要指到 runtime\
                        newRuntime[$"runtime/{flatName}"] = propValue?.DeepClone();
                        rewritten++;
                    }
                    else if (flatName.Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        // ⚠️ System.Private.CoreLib.dll 特殊处理：
                        // 它在 deps.json 里声明在 runtime 段（托管程序集），
                        // 但 hostpolicy 加载它时按 **native 段** 的路径基准找
                        // （native 段的键都是 runtime/xxx.dll）。
                        // 所以它的声明必须写成 runtime/xxx.dll，
                        // 文件也必须物理待在 bin\runtime\。
                        //
                        // 2026-12-20 实测：声明留在 ../lib/ 时，
                        // 启动报「Failed to load System.Private.CoreLib.dll
                        // Path: <app>\bin\runtime\System.Private.CoreLib.dll」
                        // —— 它按 native 段基准找 runtime\，那里没有就失败。
                        newRuntime[$"runtime/{flatName}"] = propValue?.DeepClone();
                        rewritten++;
                    }
                    else
                    {
                        newRuntime[$"../lib/{flatName}"] = propValue?.DeepClone();
                        rewritten++;
                    }
                }
                pkg["runtime"] = newRuntime;
            }

            // 原生库：bin\ → runtime\，路径写成 runtime/xxx.dll
            //
            // ⚠️ 两个例外（2026-12-20 实测）：
            //   · hostfxr.dll / hostpolicy.dll 留在 bin\ 根（exe 同级），
            //     声明也保持扁平名——apphost 只在 exe 同级找它们。
            //   · System.Private.CoreLib.dll 虽然在 runtime 段声明，
            //     但 hostpolicy 按 **native 段** 的路径基准找它，
            //     所以它的声明必须写成 runtime/xxx.dll，且文件真在 bin\runtime\。
            if (pkg?["native"] is JsonObject nativeEntries)
            {
                var newNative = new JsonObject();
                foreach (var (propName, propValue) in nativeEntries)
                {
                    var flatName = Path.GetFileName(propName);
                    if (droppedNames.Contains(flatName))
                    {
                        // 诊断组件：文件已删除，声明也必须一并剔除。
                        // 留着声明而文件不存在，启动时按清单解析会报缺文件。
                        continue;
                    }
                    if (KeepInBin(flatName))
                    {
                        // 宿主文件：留在 exe 同级，声明保持扁平名
                        newNative[flatName] = propValue?.DeepClone();
                    }
                    else if (propName.StartsWith("runtime/", StringComparison.Ordinal))
                    {
                        newNative[propName] = propValue?.DeepClone();
                    }
                    else
                    {
                        newNative[$"runtime/{flatName}"] = propValue?.DeepClone();
                        rewrittenNative++;
                    }
                }
                pkg["native"] = newNative;
            }
        }
        File.WriteAllText(depsPath, deps.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Log($"  deps.json 重写: runtime {rewritten} 条 → ../lib/，native {rewrittenNative} 条 → runtime/", ConsoleColor.Green);

        // 残留检查：bin\ 只允许产品程序集，运行库必须已分到 runtime\ / lib\。
        var leftover = Directory.GetFiles(binDir, "*.dll")
            .Select(Path.GetFileName)
            .Where(n => !KeepInBin(n!))
            .ToList();
        if (leftover.Count > 0)
        {
            throw new BuildException($"bin\\ 仍残留未重排的 DLL：{string.Join(", ", leftover)}");
        }

        // runtime\ 里的每个原生库都必须在 deps.json 的 native 段里声明为
        // runtime/xxx.dll——对不上就是启动时找不到文件。
        //
        // ⚠️ 例外：hostfxr.dll / hostpolicy.dll 声明成**扁平名**、文件在
        // bin\ 根（exe 同级）。这是 .NET apphost 的硬要求——它只在 exe
        // 同级目录找这两个文件，放进子目录就弹假的
        // 「You must install .NET Desktop Runtime」（见 issue #60）。
        foreach (var (_, pkg) in winTarget.AsObject())
        {
            if (pkg?["native"] is not JsonObject natives) continue;
            foreach (var (key, _) in natives)
            {
                var flat = Path.GetFileName(key);
                if (KeepInBin(flat))
                {
                    // 宿主文件：必须在 bin\ 根，且声明是扁平名
                    if (key.Contains('/') || key.Contains('\\'))
                        throw new BuildException($"deps.json native 的宿主文件路径必须是扁平名：{key}");
                    if (!File.Exists(Path.Combine(binDir, flat)))
                        throw new BuildException($"bin\\ 缺少宿主文件：{flat}（它必须在 exe 同级目录）");
                    continue;
                }
                if (!key.StartsWith("runtime/", StringComparison.Ordinal))
                    throw new BuildException($"deps.json native 路径未指向 runtime\\：{key}");
                var file = Path.Combine(runtimeDir, Path.GetFileName(key));
                if (!File.Exists(file))
                    throw new BuildException($"runtime\\ 缺少原生库：{Path.GetFileName(key)}");
            }
        }

        // ⚠️ 硬校验（2026-12-20，issue #60）：CoreLib 必须在 bin\runtime\ 且
        // 声明为 runtime/xxx.dll。hostpolicy 按 native 段基准找它，
        // 放错位置就报「Failed to load System.Private.CoreLib.dll」。
        {
            string coreLibFlat = "System.Private.CoreLib.dll";
            if (!File.Exists(Path.Combine(runtimeDir, coreLibFlat)))
                throw new BuildException($"runtime\\ 缺少 {coreLibFlat}（hostpolicy 按 native 段基准找它）");
            if (File.Exists(Path.Combine(libDir, coreLibFlat)))
                throw new BuildException($"lib\\ 不该有 {coreLibFlat}（它必须在 runtime\\）");
            bool declared = false;
            foreach (var (_, pkg) in winTarget.AsObject())
            {
                if (pkg?["runtime"] is not JsonObject entries) continue;
                foreach (var (key, _) in entries)
                    if (key.EndsWith("/" + coreLibFlat, StringComparison.OrdinalIgnoreCase)
                        && key.StartsWith("runtime/", StringComparison.Ordinal))
                        declared = true;
            }
            if (!declared)
                throw new BuildException($"deps.json runtime 段里 {coreLibFlat} 的声明必须是 runtime/{coreLibFlat}");
        }

        // ⚠️ runtime 段的文件存在性验证（2026-12-20 建议）：
        // native 段每条都验了「声明的文件真的在」，runtime 段原来没验——
        // 某个文件移动漏了，声明还在、文件缺失，要到用户装完启动才炸
        // （和 #60 同类症状：构建绿、装完崩）。三种前缀各自对应一个目录：
        //   ../lib/xxx.dll → lib\xxx.dll
        //   runtime/xxx.dll → bin\runtime\xxx.dll
        //   xxx.dll         → bin\xxx.dll
        foreach (var (_, pkg) in winTarget.AsObject())
        {
            if (pkg?["runtime"] is not JsonObject entries) continue;
            foreach (var (key, _) in entries)
            {
                string expected;
                if (key.StartsWith("../lib/", StringComparison.Ordinal))
                    expected = Path.Combine(libDir, key["../lib/".Length..]);
                else if (key.StartsWith("runtime/", StringComparison.Ordinal))
                    expected = Path.Combine(runtimeDir, key["runtime/".Length..]);
                else
                    expected = Path.Combine(binDir, key);
                if (!File.Exists(expected))
                    throw new BuildException($"deps.json runtime 段声明的文件不存在：{key}（应在 {expected}）");
            }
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
        // 不变量：只访问 stage 中列出的目标路径；任何路径层级是链接时拒绝切换。
        //
        // ⚠️ 目录列表必须是 {bin, lib, runtime} 三个，**不能漏 runtime**。
        // 2026-12-18 修的 bug：这里原来只列 {bin, lib}，于是 stage 里
        // 重排好的 runtime\（coreclr.dll、hostfxr.dll、hostpolicy.dll、
        // clrjit.dll 等自包含 .NET 运行时核心）**根本没被搬到发布目录**。
        //
        // 为什么没被发现：产物校验 VerifyPublishOutput 查的是 **stage**
        // （那时 runtime 还在），而丢失发生在随后的 Promote 里，之后没人
        // 再校验发布目录。结果是构建「成功」但发布产物缺少 .NET 运行时
        // 核心——装上去一启动就崩。
        //
        // 教训：凡是「切换/发布」这类搬运动作，搬完必须再校验一次目标，
        // 不能只校验来源。
        // runtime 现在在 bin\runtime\ 下（deps.json 的路径基准要求如此），
        // 是 bin 的子目录——所以搬 bin 时就自动带上了，不需要单独列。
        //
        // ⚠️ **stage 根下的文件也必须搬**（2026-12-21 修）：
        // 原来只枚举 stage/bin 和 stage/lib，stage 根下的 **WpfManifest.json**
        // 没被搬过去 —— 发布目录里留着 12-19 的旧清单。
        // 后果不是「产物少了个文件」，而是**旧文件清理清单基于过期数据生成**：
        // 生成器拿旧 WpfManifest 判断「本轮发布了什么」，把实际已不发布的
        // 文件当成「本轮发布的」而跳过清理 → 升级后旧文件删不掉
        // （实测：bin\runtime\hostfxr.dll 等三个旧残留清不掉）。
        var files = new[] { "bin", "lib" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(stage, dir), "*", SearchOption.AllDirectories))
            .Select(file => Path.GetRelativePath(stage, file))
            .Concat(Directory.EnumerateFiles(stage, "*", SearchOption.TopDirectoryOnly)
                .Select(file => Path.GetRelativePath(stage, file)))
            .OrderBy(relative => Path.GetFileName(relative).Equals("TuPigVNC.exe", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // 切换前的快照：每个**顶层**子目录下的相对路径文件集合。
        // 搬文件用的是 File.Move（移动不是复制），搬完 stage 就空了——
        // 要校验发布目录是否完整，只能靠搬之前拍下的这份快照。
        //
        // 按顶层拍（bin、lib）而不是 bin/lib/runtime：runtime 现在在
        // bin\runtime\ 下，是 bin 的子目录，已经被 bin 这一项覆盖。
        var snapshot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in new[] { "bin", "lib" })
        {
            var dirPath = Path.Combine(stage, dir);
            if (!Directory.Exists(dirPath))
            {
                continue;
            }
            snapshot[dir] = Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dirPath, f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        // 从项目根向叶检查，遇链接立即停止，绝不先探测链接下的子项。
        static void CheckPath(string path)
        {
            var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new BuildException($"发布路径不在项目内：{full}");
            var current = root;
            foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new BuildException($"发布路径包含重解析点：{current}");
                }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
            }
        }
        foreach (var relative in files)
        {
            CheckPath(Path.Combine(stage, relative));
            CheckPath(Path.Combine(PublishDir, relative));
            CheckPath(Path.Combine(previous, relative));
        }
        var journal = new Stack<(string From, string To)>();

        void Move(string from, string to)
        {
            CheckPath(from);
            CheckPath(to);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            journal.Push((from, to));
        }

        // 清理旧结构残留：把发布目录里「本版已不采用、但上一版用过」的
        // 顶层目录整体挪到 previous。
        //
        // 为什么需要：2026-12-18 之前 runtime 是与 bin 平级的
        // （publish\runtime\），现在改成 deps.json 要求的 publish\bin\runtime\。
        // 切换只搬 files 列表里的路径（bin\lib），旧版的 publish\runtime\
        // 不在列表里，就会一直留在发布目录里——安装包会把同一份 .NET 运行时
        // 打进去两遍（一遍在 bin\runtime\，一遍在顶层 runtime\）。
        //
        // 只处理**明确列举**的旧目录名，绝不整目录清空发布目录——
        // 用户数据（User\、logs\）和任何未知内容都不能动。
        //
        // 放进 journal：万一后面的切换失败，回滚时旧目录要能挪回来。
        foreach (var legacyDir in new[] { "runtime" })
        {
            var legacyPath = Path.Combine(PublishDir, legacyDir);
            if (!Directory.Exists(legacyPath))
            {
                continue;
            }
            CheckPath(legacyPath);
            var legacyDest = Path.Combine(previous, legacyDir);
            CheckPath(legacyDest);
            Directory.CreateDirectory(previous);
            Directory.Move(legacyPath, legacyDest);
            journal.Push((legacyPath, legacyDest));
            Log($"  清理旧结构残留：{legacyDir}\\", ConsoleColor.Gray);
        }

        try
        {
            // 先撤旧入口，再撤其他目标；全部旧文件就位后，最后放新入口。
            foreach (var relative in files.Reverse())
            {
                var destination = Path.Combine(PublishDir, relative);
                CheckPath(destination);
                if (File.Exists(destination)) Move(destination, Path.Combine(previous, relative));
            }

            // 撤掉「上一版有、这一版没有」的文件。
            //
            // 为什么必须做：上面的循环只撤「本版 files 列表里」的旧文件。
            // 上一版存在、这一版挪走或不再发布的文件不在列表里，就会**留在
            // 发布目录里**，被安装包一起打进去。
            //
            // 2026-12-20 实例（issue #60 的修法）：hostfxr.dll / hostpolicy.dll
            // 从 bin\runtime\ 挪到 bin\ 根后，旧的 bin\runtime\hostfxr.dll
            // 就成了「上一版有、这一版没有」的文件——它留在发布目录里，
            // 于是安装出来的包**同时有两份 hostfxr**（bin\ 根一份、
            // bin\runtime\ 一份），而 deps.json 只声明了 bin\ 根那份。
            //
            // 只动 bin\lib 两个目录下的**文件**（不碰目录本身），
            // 用户数据（User\、logs\）和任何其它内容都不在范围内。
            var newFileSet = files.Select(f => f.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new[] { "bin", "lib" })
            {
                var dirPath = Path.Combine(PublishDir, dir);
                if (!Directory.Exists(dirPath)) continue;
                foreach (var stale in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(PublishDir, stale).Replace('\\', '/');
                    if (newFileSet.Contains(rel)) continue;      // 本版要用的，撤旧入口那步已处理
                    CheckPath(stale);
                    var dest = Path.Combine(previous, rel);
                    CheckPath(dest);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Move(stale, dest);
                    journal.Push((stale, dest));
                    Log($"  清理上一版残留文件：{rel}", ConsoleColor.Gray);
                }
            }

            // 发布目录**根**下的旧文件：只清理「本版 stage 根有同名文件」的
            // （即本版要替换的旧版本），根下 stage 没有的一律不动 ——
            // 发布目录根可能有非产品文件，不该被顺手删掉。
            //
            // 2026-12-21 实例：stage 根的 WpfManifest.json 没被搬到发布目录，
            // 发布目录里留着 12-19 的旧清单 → 旧文件清理清单基于过期数据生成
            // → 实际已不发布的文件被误判成「本轮发布的」而跳过清理
            // → 升级后 bin\runtime\hostfxr.dll 等三个旧残留删不掉。
            //
            // ⚠️ 必须先判目录存在（2026-12-21 修的真实故障）：
            // 干净 clone / -Clean 之后 logs\cache\build\publish 根本不存在，
            // Directory.EnumerateFiles 会抛 DirectoryNotFoundException
            // → **从零构建必然失败**。本机一直构建过所以目录在，把这个问题
            // 掩盖了很久（干净 clone 实测才暴露）。
            // 其余几处枚举已经各自判过存在，只有这里漏了。
            if (Directory.Exists(PublishDir))
            {
                foreach (var stale in Directory.EnumerateFiles(PublishDir, "*", SearchOption.TopDirectoryOnly))
                {
                    var rel = Path.GetRelativePath(PublishDir, stale).Replace('\\', '/');
                    if (newFileSet.Contains(rel)) continue;          // 本版要用的，撤旧入口那步已处理
                    if (!File.Exists(Path.Combine(stage, rel))) continue;  // 本版没有，不动
                    CheckPath(stale);
                    var dest = Path.Combine(previous, rel);
                    CheckPath(dest);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Move(stale, dest);
                    journal.Push((stale, dest));
                    Log($"  清理上一版残留文件：{rel}", ConsoleColor.Gray);
                }
            }

            foreach (var relative in files)
                Move(Path.Combine(stage, relative), Path.Combine(PublishDir, relative));
        }
        catch (Exception original)
        {
            var failures = new List<Exception>();
            foreach (var (from, to) in journal)
            {
                try
                {
                    CheckPath(from);
                    CheckPath(to);
                    // 目录与文件要分别处理：旧结构残留挪的是整个目录，
                    // 用 File.Move 会失败。
                    if (Directory.Exists(to))
                        Directory.Move(to, from);
                    else
                        File.Move(to, from);
                }
                catch (Exception rollback) { failures.Add(rollback); }
            }
            if (failures.Count > 0)
                throw new AggregateException($"发布失败，部分回滚失败；备份保留在 {previous}",
                    new[] { original }.Concat(failures));
            throw;
        }
        if (Directory.Exists(previous)) Log($"  上一版：{previous}", ConsoleColor.Gray);

        // 清理上一版备份与构建暂存目录（2026-12-23 加）。
        //
        // 为什么需要：previous（回滚备份）和 publish-stage-*（构建暂存）
        // 每次构建都产生一个，从来没人删——实测累积到 30 个 previous
        // （每个 166 MB）和 29 个 stage，共占 4.9 GB，logs/ 整个涨到 7.3 GB。
        //
        // 保留策略：previous 留最近 1 份（构建刚失败时还能回滚），
        // 多余的全删；stage 用完即删（它只是搬运的中转，发布完成就没用了）。
        //
        // 不变量：只删 logs/ 下名字以 publish-previous- / publish-stage- 开头的
        // 目录，且**不碰当前这次的 previous**。
        try
        {
            CleanupBuildScratchDirs(logs, previous);
        }
        catch (Exception ex)
        {
            // 清理失败不该让整个构建失败——发布已经成功，残留只是占空间。
            Log($"  [警告] 清理构建临时目录失败：{ex.Message}", ConsoleColor.Yellow);
        }

        // 切换后再校验一次发布目录。
        //
        // 不变量（可判定）：发布目录 bin\、lib\、runtime\ 三者的**文件集合**
        // 必须与切换前的 stage 快照完全一致——一个不多一个不少。
        //
        // 为什么必须在这里再校验：产物校验查的是 stage，而丢失可能发生在
        // 切换这一步（2026-12-18 就真的漏了 runtime\）。只校验来源不校验
        // 目标，切换环节就成了盲区。
        //
        // ⚠️ 必须用**切换前的快照**，不能现查 stage：Promote 搬文件用的是
        // File.Move（移动不是复制），搬完 stage 已经被搬空了——现查会得到
        // 空集合，把正常的发布也判成不一致。
        VerifyPromotedMatchesSnapshot(snapshot);
    }

    /// <summary>
    /// 清理构建产生的临时目录：publish-previous-*（回滚备份）与
    /// publish-stage-*（搬运中转目录）。
    ///
    /// 不变量（可判定）：
    /// ① 只删 logs\ 下名字以 "publish-previous-" 或 "publish-stage-" 开头的目录；
    /// ② **本次的 previous 不删**（构建刚完成，留着以便人工回滚）；
    /// ③ previous 只保留最近 1 份（按修改时间），其余全删；
    /// ④ stage 目录一律删（发布完成后中转目录就没用了）。
    /// </summary>
    static void CleanupBuildScratchDirs(string logs, string currentPrevious)
    {
        // stage：发布完成即无用，全部删。
        foreach (var dir in Directory.EnumerateDirectories(logs, "publish-stage-*"))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* 被占用就留着，下次构建再清 */ }
        }

        // previous：保留最近 1 份 + 本次那份。
        var previousDirs = Directory.EnumerateDirectories(logs, "publish-previous-*")
            .Select(d => new { Path = d, Time = Directory.GetLastWriteTimeUtc(d) })
            .OrderByDescending(d => d.Time)
            .ToList();
        for (int i = 0; i < previousDirs.Count; i++)
        {
            var dir = previousDirs[i].Path;
            if (i == 0) continue;                       // 最近 1 份保留
            if (string.Equals(dir, currentPrevious, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* 同上 */ }
        }
    }

    /// <summary>
    /// 校验切换后的发布目录与切换前的快照完全一致。
    ///
    /// 不变量（可判定）：对 bin、lib、runtime 三个子目录，
    /// 快照与 PublishDir 下的相对路径文件集合完全相等。
    /// 任何一个文件只出现在一边，都算切换不完整。
    /// </summary>
    static void VerifyPromotedMatchesSnapshot(
        Dictionary<string, HashSet<string>> snapshot)
    {
        foreach (var (dir, expected) in snapshot)
        {
            var publishedDir = Path.Combine(PublishDir, dir);
            if (!Directory.Exists(publishedDir))
            {
                throw new BuildException($"发布目录缺少 {dir} 子目录：{publishedDir}");
            }

            var publishedFiles = Directory.EnumerateFiles(publishedDir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(publishedDir, f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var missing = expected.Except(publishedFiles).ToList();
            var extra = publishedFiles.Except(expected).ToList();
            if (missing.Count > 0 || extra.Count > 0)
            {
                throw new BuildException(
                    $"发布目录与暂存目录不一致（{dir}）：" +
                    $"缺少 {missing.Count} 个（如 {string.Join(", ", missing.Take(3))}），" +
                    $"多出 {extra.Count} 个（如 {string.Join(", ", extra.Take(3))}）");
            }
        }
    }

    // 发布不变量：核心与本轮原生输出逐字节一致，所有 vnc_ 导入均由该库提供。
    static void VerifyCore(string publishDir, string nativePath)
    {
        // 本地与 CI 一致：不允许发布符号、旧核心或额外资源目录；发现混入时拒绝打包，不递归删除。
        var bin = Path.Combine(publishDir, "bin");
        var zh = Path.Combine(bin, "zh-Hans");
        var runtime = Path.Combine(bin, "runtime");
        // bin 下允许的两个子目录：zh-Hans（简中卫星资源）和 runtime（原生运行库）。
        // runtime 在 bin 下面是 deps.json 的路径基准决定的（键是
        // "runtime/xxx.dll"，相对 exe 同级目录）。
        var allowedBinDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zh-Hans", "runtime" };
        foreach (var dir in new[] { bin, Path.Combine(publishDir, "lib"), zh, runtime })
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new BuildException($"发布目录不能是链接：{dir}");
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var attrs = File.GetAttributes(entry);
                var isDir = attrs.HasFlag(FileAttributes.Directory);
                var name = Path.GetFileName(entry);
                // bin 下的子目录：只允许 zh-Hans 和 runtime；其它子目录一律拒绝。
                var binDirOk = dir == bin && isDir && allowedBinDirs.Contains(name);
                if (attrs.HasFlag(FileAttributes.ReparsePoint) ||
                    (isDir && !binDirOk && entry != zh && entry != runtime) ||
                    entry.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TuPigVNC.Core.dll", StringComparison.OrdinalIgnoreCase))
                    throw new BuildException($"发布目录含非预期条目：{entry}");
            }
        }
        // 不变量：干净 stage 的 zh-Hans 恰好是下列 12 个固定卫星资源——多一个条目或缺一个名字都拒绝打包，只报错不删文件。
        var zhNames = new[] { "PresentationCore", "PresentationFramework", "PresentationUI", "ReachFramework",
                     "System.Windows.Controls.Ribbon", "System.Windows.Input.Manipulations", "System.Xaml",
                     "UIAutomationClient", "UIAutomationClientSideProviders", "UIAutomationProvider", "UIAutomationTypes", "WindowsBase" };
        var expectedZh = zhNames.Select(name => name + ".resources.dll")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.EnumerateFileSystemEntries(zh))
            if (!expectedZh.Contains(Path.GetFileName(entry)))
                throw new BuildException($"发布目录含非预期条目：{entry}");
        foreach (var name in zhNames)
            if (!File.Exists(Path.Combine(zh, name + ".resources.dll")))
                throw new BuildException($"缺少 WPF 简体中文资源：{name}");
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
    // 6.1 WPF 发布清单
    // ============================================================

    /// <summary>
    /// 生成可复现的 WPF 发布清单（WpfManifest.json，落 stage 根）。
    ///
    /// 覆盖范围：仅本地构建与 CI --restructure 两条路径共用的
    /// bin\ + lib\ 发布 stage——清单不进 bin\lib\，安装器 Source 只采集
    /// bin\* 与 lib\*，所以它不进安装包、不改变安装器行为。
    ///
    /// 不变量：同一 stage 内容逐字节一致时，两次生成的清单逐字节一致
    /// （按相对路径 ordinal 排序、无时间戳、无绝对路径、UTF-8 无 BOM）。
    ///
    /// 精确集合：期望文件集 = deps.json 的 runtime/resources/native 路径
    /// （../lib/ 前缀进 lib，扁平名进 bin）+ 明确的主程序/核心/配置 5 项
    /// + 简中卫星 12 项；额外文件、缺失项、deps 越界路径一律拒绝，
    /// 只报错不删文件；全部校验通过后才写清单。
    ///
    /// 版本：appVersion 取 bin\TuPigVNC.exe 的 FileVersion 并与源码
    /// CMakeLists VERSION 核对，不一致拒绝——只读源码不算数。
    ///
    /// 拒绝：stage 内任何链接（重解析点）、stage 根的非产品条目
    /// （根下只允许 bin、lib 和本清单）、产品目录的非预期子目录。
    ///
    /// 边界：这是 WPF 发布清单，不是完整安装清单——被控端、文档、
    /// locale 等安装器额外文件不在其中，任何场景都不得拿它冒充安装清单。
    /// </summary>
    static void GenerateWpfManifest(string stage)
    {
        Log("=== 生成 WPF 发布清单 ===", ConsoleColor.Cyan);
        const string manifestName = "WpfManifest.json";
        var root = Path.GetFullPath(stage);
        if (!Directory.Exists(root))
            throw new BuildException($"清单拒绝：stage 不存在 {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new BuildException($"清单拒绝：stage 是链接 {root}");

        var binDir = Path.Combine(root, "bin");
        var libDir = Path.Combine(root, "lib");
        var runtimeDir = Path.Combine(binDir, "runtime");
        foreach (var dir in new[] { binDir, libDir, runtimeDir })
        {
            if (!Directory.Exists(dir))
                throw new BuildException($"清单拒绝：缺少产品目录 {dir}");
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new BuildException($"清单拒绝：产品目录是链接 {dir}");
        }

        // stage 根只允许 bin、lib、runtime 和本清单——其他条目按非产品数据拒绝。
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(entry);
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new BuildException($"清单拒绝：stage 根含链接 {entry}");
            if (name is "bin" or "lib" ||
                string.Equals(name, manifestName, StringComparison.OrdinalIgnoreCase))
                continue;
            throw new BuildException($"清单拒绝：stage 根含非产品数据 {entry}");
        }

        // ---- 期望集合：deps.json 路径 + 明确名单 + 简中 12 项 ----
        var expectBin = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectLib = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectRuntime = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 被控端和 wm_hooks 由安装器单独提供（[Files] 里有独立 Source 行），
        // 不属于 WPF 发布内容，不该出现在 WPF 清单里。
        var installedSeparately = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TuPigVNCServer.exe", "wm_hooks.dll"
        };

        // 明确的主程序/核心/配置：不依赖 deps.json 的自有文件。
        foreach (var name in new[] { "TuPigVNC.exe", "TuPigVNC.dll", "TuPigVNCCore.dll",
                                     "TuPigVNC.deps.json", "TuPigVNC.runtimeconfig.json" })
            expectBin.Add(name);

        // resources 可省略；一旦声明，只能引用这 12 个简中卫星文件。
        var satellites = new[] { "PresentationCore", "PresentationFramework", "PresentationUI",
                     "ReachFramework", "System.Windows.Controls.Ribbon",
                     "System.Windows.Input.Manipulations", "System.Xaml", "UIAutomationClient",
                     "UIAutomationClientSideProviders", "UIAutomationProvider",
                     "UIAutomationTypes", "WindowsBase" }
            .Select(name => $"zh-Hans/{name}.resources.dll")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        expectBin.UnionWith(satellites);
        // 原生文件白名单：deps.json 的 native 段只允许这些。
        //
        // 注意这里**不含**被 droppedNames 丢弃的四个诊断文件
        // （mscordaccore.dll / mscordbi.dll /
        // Microsoft.DiaSymReader.Native.amd64.dll / createdump.exe）——
        // 它们已在重排阶段从文件和 deps.json 声明里一并移除，
        // 若仍列在这里，白名单会要求「发布目录里必须有」而校验失败。
        var nativeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.IO.Compression.Native.dll",
            "clretwrc.dll", "clrgc.dll", "clrgcexp.dll", "clrjit.dll", "coreclr.dll",
            "hostfxr.dll", "hostpolicy.dll",
            "msquic.dll", "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll",
            "PresentationNative_cor3.dll", "ijwhost.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll",
            // .NET 把这个原生库声明在 runtime 段，但它是原生加载器加载的，
            // 实际文件在 runtime\，不算托管程序集。
            "DirectWriteForwarder.dll"
        };

        var depsPath = Path.Combine(binDir, "TuPigVNC.deps.json");
        if (!File.Exists(depsPath))
            throw new BuildException($"清单拒绝：缺少 {depsPath}");
        var deps = JsonNode.Parse(File.ReadAllText(depsPath))!;
        var winTarget = deps["targets"]?.AsObject().FirstOrDefault(
            kv => kv.Key.Contains("win-x64", StringComparison.OrdinalIgnoreCase)).Value;
        if (winTarget == null)
            throw new BuildException("清单拒绝：deps.json 里找不到 win-x64 目标");
        foreach (var (_, pkg) in winTarget.AsObject())
        {
            foreach (var section in new[] { "runtime", "resources", "native" })
            {
                if (pkg?[section] is not JsonObject entries) continue;
                foreach (var (propName, _) in entries)
                {
                    // 不变量：声明不能扩大产品类型；资源只能是固定简中项，
                    // runtime 只能是 DLL，native 只能是固定原生文件或版本化 DAC。
                    if (section == "resources")
                    {
                        if (!satellites.Contains(propName))
                            throw new BuildException($"清单拒绝：deps.json resources 非预期资源 {propName}");
                        continue;
                    }
                    // native 段的路径统一是 runtime/xxx.dll（原生库在 runtime\）。
                    // 比对时取文件名，白名单也按文件名写。
                    var nativeFileName = propName.StartsWith("runtime/", StringComparison.Ordinal)
                        ? propName["runtime/".Length..] : propName;
                    if (section == "native" && !nativeNames.Contains(nativeFileName) &&
                        !System.Text.RegularExpressions.Regex.IsMatch(nativeFileName,
                            @"\Amscordaccore_amd64_amd64_\d+\.\d+\.\d+\.\d+\.dll\z",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                        throw new BuildException($"清单拒绝：deps.json native 非预期文件 {propName}");
                    if (section == "runtime" && !propName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        throw new BuildException($"清单拒绝：deps.json runtime 非程序集 DLL {propName}");

                    // 路径规则（与重排逻辑一致）：
                    //   ../lib/xxx.dll   → 托管程序集在 lib\
                    //   runtime/xxx.dll  → 原生库在 runtime\
                    //   xxx.dll          → 产品程序集在 bin\
                    if (propName.StartsWith("../lib/", StringComparison.Ordinal))
                    {
                        var libName = propName["../lib/".Length..];
                        if (section == "native" || libName.Length == 0 ||
                            libName.Contains('/') || libName.Contains('\\') ||
                            libName.Contains("..", StringComparison.Ordinal))
                            throw new BuildException($"清单拒绝：deps.json {section} 路径越界 {propName}");
                        expectLib.Add(libName);
                    }
                    else if (propName.StartsWith("runtime/", StringComparison.Ordinal))
                    {
                        var rtName = propName["runtime/".Length..];
                        // runtime/ 前缀出现在 native 段（原生库）和 runtime 段
                        // （DirectWriteForwarder 这类特例）——两种都指向 runtime\。
                        if (rtName.Length == 0 ||
                            rtName.Contains('/') || rtName.Contains('\\') ||
                            rtName.Contains("..", StringComparison.Ordinal))
                            throw new BuildException($"清单拒绝：deps.json {section} 路径越界 {propName}");
                        expectRuntime.Add(rtName);
                        // runtime\ 是 bin 的子目录，所以这些文件在发布目录里的
                        // 相对路径就是 bin\runtime\xxx.dll——期望集合要带上
                        // 这个前缀，否则和实际集合（actualBin，元素形如
                        // "runtime/xxx.dll"）对不上。
                        expectBin.Add("runtime/" + rtName);
                    }
                    else if (section == "runtime" && nativeNames.Contains(propName))
                    {
                        // 原生特例被声明在 runtime 段，实际文件在 bin\runtime\
                        expectRuntime.Add(propName);
                        expectBin.Add("runtime/" + propName);
                    }
                    else
                    {
                        if (propName.Contains('/') || propName.Contains('\\') ||
                            propName.Contains("..", StringComparison.Ordinal))
                            throw new BuildException($"清单拒绝：deps.json {section} 路径越界 {propName}");
                        expectBin.Add(propName);
                    }
                }
            }
        }

        // ---- 实际集合（链接、子目录规则在此把关）----
        static HashSet<string> CollectFiles(string dir, bool allowZhHans,
            HashSet<string> installedSeparately)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new BuildException($"清单拒绝：路径是链接 {entry}");
                if (Directory.Exists(entry))
                {
                    var relDir = Path.GetRelativePath(dir, entry).Replace('\\', '/');
                    if (allowZhHans && string.Equals(relDir, "zh-Hans", StringComparison.OrdinalIgnoreCase))
                        continue;
                    // runtime\ 是 bin 的合法子目录（原生运行库放这里，路径基准
                    // 与 deps.json 的 "runtime/xxx.dll" 一致）。允许它，
                    // 其下的文件会按 AllDirectories 递归收集到 bin 集合里，
                    // 相对路径自然是 "runtime/xxx.dll"。
                    if (string.Equals(relDir, "runtime", StringComparison.OrdinalIgnoreCase))
                        continue;
                    throw new BuildException($"清单拒绝：产品目录含非预期子目录 {entry}");
                }
                var rel = Path.GetRelativePath(dir, entry).Replace('\\', '/');
                // 被控端和 wm_hooks 由安装器单独提供，不属于 WPF 发布内容。
                if (installedSeparately.Contains(Path.GetFileName(rel)))
                    continue;
                set.Add(rel);
            }
            return set;
        }
        var actualBin = CollectFiles(binDir, allowZhHans: true, installedSeparately);
        var actualLib = CollectFiles(libDir, allowZhHans: false, installedSeparately);
        var actualRuntime = CollectFiles(runtimeDir, allowZhHans: false, installedSeparately);

        // ---- 精确集合比对：额外 / 缺失都拒绝，只报错不删文件 ----
        static void Compare(string label, HashSet<string> actual, HashSet<string> expected)
        {
            var extra = actual.Except(expected, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (extra.Length > 0)
                throw new BuildException($"清单拒绝：{label} 存在额外文件 {string.Join(", ", extra)}");
            var missing = expected.Except(actual, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                throw new BuildException($"清单拒绝：{label} 缺少文件 {string.Join(", ", missing)}");
        }
        Compare("bin", actualBin, expectBin);
        Compare("lib", actualLib, expectLib);
        // runtime 的文件已经在 actualBin 里（相对路径 runtime/xxx.dll，
        // 因为 runtime\ 是 bin 的子目录），所以这里只比文件名集合，
        // 不再单独比 actualRuntime（那已经是 actualBin 的子集）。
        var actualRuntimeNames = actualRuntime
            .Select(r => Path.GetFileName(r))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectRuntimeNames = expectRuntime
            .Select(r => Path.GetFileName(r))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Compare("runtime", actualRuntimeNames, expectRuntimeNames);

        // 版本以 EXE 实际字节为准，并与源码 VERSION 核对——只读源码不算数。
        var exeVersion = FileVersionInfo.GetVersionInfo(Path.Combine(binDir, "TuPigVNC.exe")).FileVersion;
        var sourceVersion = ReadVersion();
        if (exeVersion != sourceVersion)
            throw new BuildException(
                $"清单拒绝：EXE 版本 {exeVersion ?? "(无)"} 与源码 VERSION {sourceVersion} 不一致");

        // ---- 全部校验通过，才组装并写清单 ----
        var files = new List<(string Rel, long Size, string Sha256)>();
        foreach (var (dir, prefix, set) in new[]
                 { (binDir, "bin", actualBin), (libDir, "lib", actualLib) })
        {
            foreach (var rel in set)
            {
                var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                files.Add(($"{prefix}/{rel}", new FileInfo(full).Length,
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)))));
            }
        }
        var ordered = files.OrderBy(f => f.Rel, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0)
            throw new BuildException("清单拒绝：stage 内没有可列入的产品文件");
        var satelliteCount = actualBin.Count(r => r.StartsWith("zh-Hans/", StringComparison.OrdinalIgnoreCase));
        var runtimeCount = actualBin.Count(r => r.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase));
        var binTop = actualBin.Count - satelliteCount - runtimeCount;

        var doc = new JsonObject
        {
            ["schema"] = "tupigvnc-wpf-publish-manifest",
            ["schemaVersion"] = 1,
            ["layoutVersion"] = 1,
            ["scope"] = "wpf-only",
            ["note"] = "仅覆盖 WPF 发布 stage（bin+runtime+lib），不是完整安装清单；" +
                       "安装器额外文件（被控端、文档、locale）不在其中。",
            ["appVersion"] = exeVersion,
            ["fileCount"] = ordered.Length,
            ["components"] = new JsonObject
            {
                ["bin"] = binTop,
                ["satellites"] = satelliteCount,
                ["runtime"] = runtimeCount,
                ["lib"] = actualLib.Count,
            },
            ["files"] = new JsonArray(ordered.Select(f => (JsonNode)new JsonObject
            {
                ["path"] = f.Rel,
                ["size"] = f.Size,
                ["sha256"] = f.Sha256,
            }).ToArray()),
        };
        File.WriteAllText(Path.Combine(root, manifestName),
            doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Log($"  [OK] {manifestName}（{ordered.Length} 个文件：bin {binTop} / 卫星 {satelliteCount} / lib {actualLib.Count}）",
            ConsoleColor.Green);
    }

    // ============================================================
    // 7. Inno 安装包
    // ============================================================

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

    /// <summary>
    /// 枚举构建目录里由 CMake / MSBuild 生成的文本文件。
    ///
    /// 范围：只扫 *.cmake、*.txt、*.vcxproj、*.props、*.targets、*.filters、
    /// *.json、*.cache、*.log、*.yaml。刻意不扫 .obj/.lib/.dll/.exe 这些
    /// 二进制——它们是编译产物，里面的路径是字符串常量，改写没有意义
    /// （重新编译自然就对了），硬改反而可能弄坏二进制。
    ///
    /// 刻意不扫 *.tlog：那是 MSBuild 的增量编译跟踪文件（UTF-16 LE），
    /// 里面记的是每个源文件「上次编译用的命令行」。改它没有收益
    /// （重新编译就重新生成了），但如果编码处理不当会破坏增量跟踪，
    /// 最坏情况是全量重编或解析报错。
    ///
    /// 扫描范围是 buildDir 全递归，按扩展名过滤。
    /// </summary>
    static IEnumerable<string> EnumerateGeneratedTextFiles(string buildDir)
    {
        if (!Directory.Exists(buildDir))
        {
            yield break;
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cmake", ".txt", ".vcxproj", ".props", ".targets", ".filters",
            ".json", ".cache", ".log", ".yaml", ".yml", ".sln", ".slnx",
        };

        IEnumerable<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(buildDir, "*", SearchOption.AllDirectories);
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in candidates)
        {
            if (!extensions.Contains(Path.GetExtension(file)))
            {
                continue;
            }
            yield return file;
        }
    }

    /// <summary>
    /// 从生成物里找出「旧的仓库根目录」，用于路径漂移的整体替换。
    ///
    /// 为什么需要：仓库可能整体搬家（换盘符、换目录名、tool → third_party）。
    /// 生成物里写死的是**旧根目录 + 相对路径**，只按某个固定前缀替换
    /// 覆盖不全——旧根目录变了，前缀也对不上。
    ///
    /// 判据：CMakeSystem.cmake 里 include 的工具链路径形如
    ///   include("&lt;旧根&gt;/third_party/vcpkg/scripts/buildsystems/vcpkg.cmake")
    /// 只要它不等于当前期望的路径，就说明旧根目录 = 该路径去掉
    /// "/third_party/vcpkg/scripts/buildsystems/vcpkg.cmake" 后缀的部分。
    ///
    /// 返回 null 表示没找到旧路径（不需要修正）。
    /// </summary>
    static string? DetectOldRepoRoot(string buildDir, string expectedToolchainPath)
    {
        var platformInfoDir = Path.Combine(buildDir, "CMakeFiles");
        if (!Directory.Exists(platformInfoDir))
        {
            return null;
        }

        string? systemFile = null;
        try
        {
            systemFile = Directory.EnumerateFiles(platformInfoDir, "CMakeSystem.cmake",
                SearchOption.AllDirectories).FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        if (systemFile is null)
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(systemFile);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        // 找出 include("...") 里指向 vcpkg.cmake 的那一行，取出路径。
        var match = System.Text.RegularExpressions.Regex.Match(
            text, @"include\(""([^""]*vcpkg[/\\]scripts[/\\]buildsystems[/\\]vcpkg\.cmake)""\)");
        if (!match.Success)
        {
            return null;
        }

        var currentToolchain = match.Groups[1].Value;
        if (string.Equals(currentToolchain, expectedToolchainPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;   // 没漂移
        }

        // 旧根目录 = 当前工具链路径去掉 "/third_party/vcpkg/..." 后缀
        const string kSuffix = "/third_party/vcpkg/scripts/buildsystems/vcpkg.cmake";
        const string kSuffixWin = "\\third_party\\vcpkg\\scripts\\buildsystems\\vcpkg.cmake";
        string oldRoot;
        if (currentToolchain.EndsWith(kSuffix, StringComparison.OrdinalIgnoreCase))
        {
            oldRoot = currentToolchain[..^kSuffix.Length];
        }
        else if (currentToolchain.EndsWith(kSuffixWin, StringComparison.OrdinalIgnoreCase))
        {
            oldRoot = currentToolchain[..^kSuffixWin.Length];
        }
        else
        {
            return null;   // 不是本仓库的结构，不动
        }

        return oldRoot.Length > 0 ? oldRoot : null;
    }

    /// <summary>字节序列里是否含有 ASCII 子串（大小写不敏感）。</summary>
    static bool ContainsAscii(byte[] haystack, string needle)
    {
        return IndexOfAscii(haystack, needle) >= 0;
    }

    /// <summary>找 ASCII 子串的起始下标（大小写不敏感），找不到返回 -1。</summary>
    static int IndexOfAscii(byte[] haystack, string needle)
    {
        var n = needle.Length;
        if (n == 0 || haystack.Length < n)
        {
            return -1;
        }
        for (var i = 0; i <= haystack.Length - n; i++)
        {
            var matched = true;
            for (var j = 0; j < n; j++)
            {
                var c = haystack[i + j];
                if (c != (byte)char.ToLowerInvariant(needle[j]) &&
                    c != (byte)char.ToUpperInvariant(needle[j]))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// 字节级替换 ASCII 子串，保持文件其余字节（包括 BOM）原样。
    ///
    /// 为什么不用 File.ReadAllText/WriteAllText：那会按 UTF-8 解码再编码，
    /// 把 UTF-16 的文件（*.tlog）毁掉、把 UTF-8 BOM 的文件（*.vcxproj）
    /// 的 BOM 丢掉。字节级替换对两种编码都安全——路径里的 ASCII 字符
    /// 在 UTF-8 和 UTF-16 LE 下都是单字节连续排列。
    /// </summary>
    static byte[] ReplaceAscii(byte[] data, string oldValue, string newValue)
    {
        var oldBytes = System.Text.Encoding.ASCII.GetBytes(oldValue);
        var newBytes = System.Text.Encoding.ASCII.GetBytes(newValue);
        using var output = new MemoryStream(data.Length + 64);
        var index = 0;
        while (index < data.Length)
        {
            var tail = data.AsSpan(index).ToArray();
            var pos = IndexOfAscii(tail, oldValue);
            if (pos < 0)
            {
                output.Write(tail, 0, tail.Length);
                break;
            }
            output.Write(tail, 0, pos);
            output.Write(newBytes, 0, newBytes.Length);
            index += pos + oldBytes.Length;
        }
        return output.ToArray();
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
        // 缓存统一落 logs\cache\<依赖名>\：依赖本体在 third_party\，
        // 缓存（可重建的中间物）不进版本库、也不散在仓库根或 third_party\ 里。
        var cacheRoot = Path.Combine(root, "logs", "cache");
        Directory.CreateDirectory(cacheRoot);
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
            ["DOTNET_CLI_HOME"] = Path.Combine(cacheRoot, "dotnet", "cli-home"),

            // NuGet 缓存全部落到 logs\cache\nuget
            ["NUGET_PACKAGES"] = Path.Combine(cacheRoot, "nuget", "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(cacheRoot, "nuget", "http-cache"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(cacheRoot, "nuget", "plugins-cache"),

            // 注意：TEMP/TMP 不在这里设。dotnet run --file 会在 Main 之前
            // 把本脚本编译进 %TEMP%\dotnet\runfile\，而 -Clean 要删
            // logs\cache\build\——若 TEMP 落在那里，正在运行的 build.dll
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
