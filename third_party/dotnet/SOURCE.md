# .NET SDK 11.0.101（Windows x64）——**不入库，构建时自动下载**

> **2026-12-31 更新（#89）**：本 SDK 树原先整棵入库（871 MB）。因仓库是公开的，
> 而其许可禁止再分发，已改为**首次构建自动下载 + 官方哈希校验**。
> 本文件、`LICENSE.txt`、`ThirdPartyNotices.txt` 三个说明文档仍随仓库保留，
> 供许可追溯。

## 现在的获取方式

`build.cmd` 检测到 `third_party\dotnet\dotnet.exe` 不存在时，调用
`src\build\get-dotnet.cmd`：

1. 从微软官方 CDN 下载固定版本：
   `https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-win-x64.zip`
   （备用源 `https://dotnetcli.azureedge.net/...`，同一份文件）
2. 用**微软官方公布的 SHA-512** 校验（哈希值钉在 `get-dotnet.cmd` 里，
   来源见该文件内的注释；**不能用「下载后自己算的哈希」**——那只是证明文件等于自己）
3. 校验通过才解压安装到 `third_party\dotnet\`；不通过就删掉并报错退出
4. 只用 Windows 自带工具（`curl.exe` / `certutil.exe` / `tar.exe`）——
   **不能依赖 dotnet**，因为它就是去下载 dotnet 的那个东西

- 许可（结论已按 2026-12-30 的逐条核实记录在此，供追溯）：
  - 根目录 `LICENSE.txt` 是 **Microsoft .NET Library 条款**（不是 MIT）。
    第 3 条允许以 object code 形式随你开发的程序分发 Distributable Code；
    第 4 条 "SCOPE OF LICENSE" 明确列出禁止项，其中包含
    **"publish the software for others to copy"**。
  - 把整个 SDK 树放进**公开仓库**与该条禁止项冲突，**未取得微软对此场景的
    书面许可**。因此本项目选择移出整树、改由构建时下载——这是不依赖
    微软答复即可消除风险的路径。
  - 树内另有 7 个独立 `LICENSE.txt`（Microsoft.Build.Tasks.Git 与 6 个
    Microsoft.SourceLink.*），正文均为 **MIT**（.NET Foundation 版权）。
  - `ThirdPartyNotices.txt`（1377 行）逐项列出 ASP.NET(MIT)、Slicing-by-8(BSD)、
    Unicode 数据等。
- bundled runtime：**11.0.1**（`shared/Microsoft.NETCore.App/11.0.1/`）。

## 为什么版本必须钉死

CI 与本地必须拿到**同一份** SDK：bundled runtime 的 DAC 文件名
（`mscordaccore_amd64_amd64_*.dll`）随补丁版变化，同一条「本轮发布了什么」
的判定在两边语义相反（详见 `.claude/rules/dependency-cache-layout.md`
「CI 的 .NET SDK 必须用入库的那份」）。所以：
- 版本固定 **11.0.101**，不用 `latest`；
- 哈希钉死，不用「下载后自己算的」；
- 本地与 CI 都走 `get-dotnet.cmd`，路径与版本天然一致。

## 配套一致性（升级时三处必须同步改）

1. `src\build\get-dotnet.cmd` 里的 `SHA512` 常量与版本号；
2. `third_party/nuget/` 里对应的 3 个 runtime pack（netcore/windowsdesktop/aspnetcore），
   以及 SDK 对文件级 C# 脚本隐式要求的 ilcompiler / illink / nativeaot 包；
3. `Directory.Build.props` 的运行时版本说明（当前未钉 `RuntimeFrameworkVersion`）。

三者不同步的表现：publish 出的包文件清单漂移、CI 与本地产物不一致。

## 各子目录必要性（2026-12-30 实测结论，下载后仍然适用）

| 目录 | 体积 | 能否移出 | 依据 |
|---|---|---|---|
| `templates/` | 21 MB | **可以** | 实测移除后 `build.cmd` 仍通过；构建脚本、csproj、CI 均无引用 |
| `shared/` | 208 MB | **不可以** | 实测移除后 `dotnet.exe` 本身无法启动：`No frameworks were found`。它是 SDK 自身运行所需 |
| `sdk/` | 473 MB | 不可以 | 编译器、MSBuild、Roslyn 所在，构建核心 |
| `packs/` | 169 MB | 不可以 | Ref（引用程序集）与 apphost 模板，编译与 apphost 生成所需 |
| `sdk-manifests/` | 856K | 未单独实测 | 工作负载清单 |
| `host/` | 364K | 不可以 | `hostfxr.dll` 来源 |

**注意**：self-contained 发布用的运行时来自 `third_party/nuget` 里的
runtime pack（`microsoft.netcore.app.runtime.win-x64` 等），**不是** `shared/`。
但 `shared/` 仍是 `dotnet.exe` 启动的前提，两者不能混为一谈。

## 更新流程

见 `../MANIFEST.md` 第 2 条；升级操作的坑（火绒删除锁）见
`.claude/handoff-keng.md` K-130。
