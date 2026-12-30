# .NET SDK 11.0.101（Windows x64 完整展开树）

- 来源：.NET 官方 <https://dotnet.microsoft.com/download/dotnet/11.0>，
  SDK 11.0.101 Windows x64 zip（二进制发行版，非安装器）。
- 许可（2026-12-30 逐条核对后更正）：
  - 根目录 `LICENSE.txt` 是 **Microsoft .NET Library 条款**（不是 MIT）。
    第 3 条允许以 object code 形式随你开发的程序分发 Distributable Code；
    第 4 条 "SCOPE OF LICENSE" 明确列出禁止项，其中包含
    **"publish the software for others to copy"**。
  - **结论：把整个 SDK 树放进公开仓库，与该条禁止项存在冲突，属于风险项；
    仓库未取得微软对此场景的书面许可。** 本项目按「如实记录风险」处理，
    不做「已获授权」的宣称。
  - 若要做彻底的合规处理，可选方向：移出仓库改由构建时从微软官方下载
    （代价是破坏「克隆即可用」，CI 需联网），或向微软取得书面答复后再定。
    未经许可核实完成前不改变现有布局。
  - 树内另有 7 个独立 `LICENSE.txt`（Microsoft.Build.Tasks.Git 与 6 个
    Microsoft.SourceLink.*），正文均为 **MIT**（.NET Foundation 版权），
    比根条款宽松，已随树保留。
  - `ThirdPartyNotices.txt`（1377 行）逐项列出 ASP.NET(MIT)、Slicing-by-8(BSD)、
    Unicode 数据等，已随树入库。
- bundled runtime：**11.0.1**（`shared/Microsoft.NETCore.App/11.0.1/`）。

## 为什么必须用入库的这份（不能 actions/setup-dotnet）

CI 联网装官方最新 11.0.1 补丁版与本地这份**不是同一份**：
bundled runtime 的 DAC 文件名（`mscordaccore_amd64_amd64_*.dll`）随补丁版变化，
同一条「本轮发布了什么」的判定在两边语义相反（详见
`.claude/rules/dependency-cache-layout.md`「CI 的 .NET SDK 必须用入库的那份」）。
2026-12-21 已把 CI 改为 `third_party/dotnet/dotnet.exe`，两边字节级相同。

## 配套一致性（升级时三处必须同步改）

1. 本树 + 本文件版本号；
2. `third_party/nuget/` 里对应的 3 个 runtime pack（netcore/windowsdesktop/aspnetcore），
   以及 SDK 对文件级 C# 脚本隐式要求的 ilcompiler / illink / nativeaot 包；
3. `Directory.Build.props` 的运行时版本说明（当前未钉 `RuntimeFrameworkVersion`）。

三者不同步的表现：publish 出的包文件清单漂移、CI 与本地产物不一致。

## 各子目录必要性（2026-12-30 实测结论）

| 目录 | 体积 | 能否移出 | 依据 |
|---|---|---|---|
| `templates/` | 21 MB | **可以** | 实测移除后 `build.cmd` 仍通过（68.5 秒，exit=0，无 error/warning）；构建脚本、csproj、CI 均无引用 |
| `shared/` | 208 MB | **不可以** | 实测移除后 `dotnet.exe` 本身无法启动：`No frameworks were found`，构建直接失败。它是 SDK 自身运行所需 |
| `sdk/` | 473 MB | 不可以 | 编译器、MSBuild、Roslyn 所在，构建核心 |
| `packs/` | 169 MB | 不可以 | Ref（引用程序集）与 apphost 模板，编译与 apphost 生成所需 |
| `sdk-manifests/` | 856K | 未单独实测 | 工作负载清单 |
| `host/` | 364K | 不可以 | `hostfxr.dll` 来源 |

**注意**：self-contained 发布用的运行时来自 `third_party/nuget` 里的
runtime pack（`microsoft.netcore.app.runtime.win-x64` 等），**不是** `shared/`。
但 `shared/` 仍是 `dotnet.exe` 启动的前提，两者不能混为一谈。

**可合并结论**：只移出 `templates/` 能减 21 MB（8.5%），对许可风险的改善有限；
真正决定风险的是 `sdk/` 与 `packs/`，而两者都不能移。

## 更新流程

见 `../MANIFEST.md` 第 2 条；升级操作的坑（火绒删除锁）见
`.claude/handoff-keng.md` K-130。
