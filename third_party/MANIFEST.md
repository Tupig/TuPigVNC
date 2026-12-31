# third_party/ 入库依赖台账

> **定位**：本仓库「克隆即可用」（构建期零网络请求）依赖目录的正式台账。
> 来源、版本、锚点哈希与更新流程以本文件为准；`.claude/rules/` 里的记录
> 是过程材料，与台账冲突时**以台账为准**。
>
> **更新纪律**：任何 `third_party/` 内容变更必须同步更新本台账对应条目
> （含锚点哈希重算），提交信息里写明「更新台账」。
>
> **校验方式**：本台账只锁**锚点文件**（见下），不做全树摘要——
> 全树 25,000+ 文件每次构建都算一遍太重，锚点足以回答「依赖被本地改过没有」。
> 锚点哈希校验命令：`sha256sum -c`（逐行）或用 CI 的校验步（待建）。
> NuGet 的 11 个包是**全量哈希**（文件少且是网络下载件，风险最高）。

## 台账

| 依赖 | 内容 | 版本 | 锚点文件 | 许可证 | 登记日期 |
|---|---|---|---|---|---|
| cmake | 构建系统完整展开树（4140 文件，51 MiB） | 4.4.3 | `cmake/bin/cmake.exe` | OSI（见 `third_party/cmake` 内各 LICENSE） | 2026-12-28 |
| dotnet | .NET SDK 11.0.101 **不入库**，首次构建自动下载（见下方「不入库项」说明） | 11.0.101 | 官方 zip 的 SHA-512（见 `src/build/get-dotnet.cmd`） | Microsoft .NET Library 条款（**不允许再分发**，故不入库） | 2026-12-31 |
| innosetup | 安装器编译器（98 文件，71 MiB） | 7.1.1（`ISCC.exe --version`） | `innosetup/ISCC.exe` | Inno Setup License（见 `innosetup/`内文件） | 2026-12-28 |
| nuget | 离线包源（11 个 nupkg）——逐包全量哈希锁版本 | 见下表 | 逐包 | 各包许可见包内声明 | 2026-12-29 |
| vcpkg | C++ 依赖**已安装树**（15390 文件，294 MiB）——`installed/` 是依赖本体不是缓存（见 dependency-cache-layout 规则） | zlib 1.4 等见 `vcpkg/installed/vcpkg/status` | 3 个（见下） | 各端口对应（zlib=Zlib，pixman=MIT，见 status） | 2026-12-28 |

## 锚点哈希（sha256，2026-12-28 实算）

```
cmake/bin/cmake.exe          ab8247ca4554871e5d75c0ee118ee8663727bd6fdf37ad76b17e9cc8d5f286a8
（dotnet 改为不入库。官方 zip 的 SHA-512 见 src/build/get-dotnet.cmd；
  解压后的 dotnet.exe 锚点（SHA-256）如下——CI 用它校验缓存命中时的 SDK：
dotnet/dotnet.exe            918cd72751776db91ae11360944a7a559235320d243751321ed04bcaa390a962)
innosetup/ISCC.exe           e0f9f1dc32032650c6629f6dee41eb6d20ba140e4e3c07c25d8a24f9ba781644
innosetup/Default.isl        f2bbf8236200fd41919ac9cfde05841066ae4194deb36d06dc9445fdef99883b
vcpkg/installed/vcpkg/status                       f7fccb2f9148dfb1b55656aaa4886260d29c564e0ef2922991ce23b3f50f72d5
vcpkg/installed/x64-windows-static/include/zlib.h  2c404dcaa08709c2a129aea18f3dad4fb5acc5cb52ef12b6223bf8e78c195801
vcpkg/installed/x64-windows-static/lib/libzs.lib   c0caaf0580c38975bea605c4cdc065b885d0a7ea208189bf48018e0cdcbc56c0
```

> zlib.h 与 libzs.lib 的成对锁定是有意的：**头文件与静态库必须同源**，
> 单锁一个会出现「头声明了新 ABI、库还是旧实现」的链接期错位。

## NuGet 包全量哈希（逐包 sha256）

```
microsoft.aspnetcore.app.runtime.win-x64.11.0.0.nupkg       b121c568f8a9f02ffc24d72c29063157ad489d97904acc2d06ea0bc220049f35
microsoft.aspnetcore.app.runtime.win-x64.11.0.1.nupkg       d2261b69db0cad54c12343540050ccd979613ad420f691547a363d260f7ff4c3
microsoft.dotnet.ilcompiler.11.0.1.nupkg                    b0fd4cd29b3b23df58cdd29e9b37a97bb8f2c76b6214277bafc1714974177cfe
microsoft.net.illink.tasks.11.0.1.nupkg                    d46dbab242b683c793f522ce1e5a8f25486ec7b87a2cf1b6e72ac15503605016
microsoft.netcore.app.runtime.nativeaot.win-x64.11.0.1.nupkg 33e902cfa62f196f093f9c1c9407ab27e62df0de35e9d60cacad096cbb050974
runtime.win-x64.microsoft.dotnet.ilcompiler.11.0.1.nupkg   40b9ca3182b12c9a9cbbba4930701a73ece93b52c81786938b5cb7751f2c9752
microsoft.netcore.app.runtime.win-x64.11.0.0.nupkg          1acb5da59cd994d3d50c9c52a9701bc8342948a1d8e4165f49bedf267c286b36
microsoft.netcore.app.runtime.win-x64.11.0.1.nupkg          1078cb1b159bb7936fd5671ec9ff73f9352f55efb74a49c4672391f7167e9746
microsoft.windows.sdk.net.ref.10.0.19041.87.nupkg           a40057b09a13efede843b5189839e73e04d013d5c6420f45b6009abc8ddba220
microsoft.windowsdesktop.app.runtime.win-x64.11.0.0.nupkg   1a5954e7945ecb3788cb88c66847e4c62d89e6739156355831029eb7d16d0c05
microsoft.windowsdesktop.app.runtime.win-x64.11.0.1.nupkg   ab05ab0c5f99d3a5c38944507719e5e2440c9cdd0263f87c0228d4dbfa415adb
```

仓库保留 11.0.0 和 11.0.1 两组运行时包。`Directory.Build.props` 未固定
`RuntimeFrameworkVersion`；实际选用版本由入库 SDK 的配置及发布参数决定。

## 更新流程（联网机上操作，产物拷回仓库提交）

1. **cmake**：从 cmake.org 官方 zip 取目标版本，覆盖 `third_party/cmake/`；
   重算锚点哈希更新本表；跑「干净 clone 从零构建」（dependency-cache-layout 第零节）。
2. **dotnet**（**不入库，2026-12-31 起**）：改为首次构建时由
   `src/build/get-dotnet.cmd` 从微软官方 CDN 下载固定版本 11.0.101，
   并用官方公布的 SHA-512 校验。**必须同步**：本表的锚点说明、
   `src/build/get-dotnet.cmd` 里的 `SHA512` 与 `PinnedSha512_11_0_101` 常量、
   `Directory.Build.props` 的运行时版本说明、
   `third_party/nuget/` 的对应 runtime pack 三件套、
   `.claude/handoff-keng.md` K-130 的升级步骤。
   ⚠️ **不要改成「自己下载后算出的哈希」**——那只是证明文件等于自己。
3. **innosetup**：从 jrsoftware.org 取；ISCC.exe 换新后**必须重跑发版流程**
   （安装清单核对会读 ISetup.chm 的语义，跨大版本先解包核对）。
4. **nuget**：从 nuget.org flatcontainer 取；sha256 官方页可对照；
   版本变更必须与 dotnet SDK 的 bundled runtime 配套。
5. **vcpkg**：`installed/` 不允许手动改（规则：dependency 本体）。
   升级端口 = 改 vcpkg.json + 全新 binary cache 重装，装完重算三个锚点。

## 不入库项：MSVC 编译器与 Windows SDK（2026-12-30 许可核实）

项目实际使用 MSVC 19.52.37032（VS 2026 Community，工具目录 14.52.37025）与
Windows SDK 10.0.26100。已取得并查阅两者许可正文：

- **Visual Studio 2026 Community 条款**
  （官方 DOCX：`Visual_Studio_2026-License-Community_ENU-2-1.docx`）：
  安装使用权利限于许可用户自有设备、Azure 或授权外包商的构建设备；
  「Separation of Components」条款明确组件作为单一单元许可、不得拆分安装到不同设备；
  可再分发白名单（aka.ms/vs/18/redistribution）只含随程序分发的运行库等
  Distributable Code，不含 `cl.exe` 编译器。
- **Windows SDK 条款**（`aka.ms/WinSDKLicenseURL` → download.microsoft.com `sdk_license.rtf`）：
  「SCOPE OF LICENSE」明确禁止"publish the software for others to copy"；
  安装权利限于自有设备与内部网络/构建服务器；REDIST 白名单同样不含整套 SDK。
- SDK 存在官方 NuGet 分发（`Microsoft.Windows.SDK.CPP` 等 10.0.26100.x 系列），
  但其许可链接同为 `WinSDKLicenseURL`，即同一份禁止公开发布的条款，
  NuGet 渠道不改变许可边界。

**结论**：两者均无公开再分发授权，保持不入库；构建机器仍需自行安装 VS C++ 工作负载。

## 入库依赖许可逐项核实（2026-12-30）

| 依赖 | 许可证据（本仓库内） | 结论 |
|---|---|---|
| cmake | `cmake/LICENSE.rst`（Kitware BSD 三条款）+ `cmake/share/cmake-4.4/Licenses/LGPLv3.txt`（随附组件） | BSD 三条款明确允许任意再分发；随树入库 |
| dotnet | 根 `dotnet/LICENSE.txt` 是 Microsoft .NET Library 条款；第 3 条允许以 object code 随你开发的程序分发，**第 4 条明确禁止 "publish the software for others to copy"**。树内另有 7 个独立 LICENSE（Build.Tasks.Git 与 6 个 SourceLink），正文为 MIT。`ThirdPartyNotices.txt` 1377 行随树 | **已处理（2026-12-31，#89）**：整棵 SDK 树**移出仓库**，改为首次构建时从微软官方 CDN 下载固定版本 11.0.101 并用**官方公布的 SHA-512** 校验后再解压（`src/build/get-dotnet.cmd`）。仓库内只保留 `LICENSE.txt` / `ThirdPartyNotices.txt` / `SOURCE.md` 三个说明文档供许可追溯。**代价**：首次构建需联网（CI 亦然），「克隆即可用」的验收标准据此改写。猪哥已拍板此方案 |
| innosetup | `innosetup/license.txt`（31 行，允许商业用途、改动与再分发）。**包内 17 个第三方压缩 DLL 不在该文件覆盖范围**，按官方 [SBOM.spdx.json](https://github.com/jrsoftware/issrc/blob/main/SBOM.spdx.json) 逐项核对：LZMA SDK 26.06（LZMA-SDK-9.22）、LZMA SDK 4.40（公有领域+例外）、zlib 1.4（zlib）、bzip2 1.0.8（bzip2-1.0.6）、zstd 1.6.0（BSD-3-Clause）、**7-Zip 26.06（LGPL-2.1-or-later + unRAR 限制 + BSD）**、Scintilla 5.7.0（宽松）、RemObjects Pascal Script | **合规**：宽松许可为主；唯一 copyleft 的 7-Zip 是 LGPL-2.1，而本项目**只把 ISCC.exe 当构建工具**，产品安装包里不含这些 DLL（已核对 `tigervnc.iss.in` 无引用），不触发 LGPL 链接义务 |
| nuget | 逐包 nuspec/包内许可：runtime pack 与 ilcompiler 系 = MIT；`microsoft.windows.sdk.net.ref` = Windows SDK 许可（微软官方在 nuget.org 公开发布的 targeting pack，Owners: Microsoft/WindowsSDK） | MIT 包许可文本明确；**windows.sdk.net.ref 依 SDK 条款发布在公开渠道是否等同允许第三方再分装入库，尚未核实，不能以"官方发布"推断放行** |
| vcpkg installed | 每端口 `share/<port>/copyright` 与 `vcpkg.spdx.json` 均已核对，但**真正被产品链接的只有 5 个**（依据 `src/ui/TuPigVNCCore/CMakeLists.txt` 的 target_link_libraries）：jpeg（BSD-3/IJG）、zlib（Zlib）、pixman（MIT）、**nettle/hogweed（GPL-3）**。iconv/intl/gettext/fontconfig/freetype/fltk/brotli/expat 等是依赖传递或 Unix 构建用，Windows 产品不链接 | **合规**：项目自身是 GPL-3.0（`LICENCE.TXT`），与 nettle 的 GPL-3 完全兼容，静态链接合法。**先前担心的 LGPL 静态链接义务不存在** —— iconv/intl 只在 `src/build/cmake/StaticBuild.cmake`（Unix 静态构建）里引用，Windows 产品链不链 |

**未入库项**（MSVC 编译器、Windows SDK 本体）见上节，无公开再分发授权。

## 历史

- 2026-12-28：建立台账（学 PackagesServer_App 的 third_party 治理，
  适配为本项目的锚点模式；NuGet 哈希从 `.claude/rules/dependency-cache-layout.md`
  迁入，两条已核对一致：`1078cb1b…`、`ab05ab0c…`）。
