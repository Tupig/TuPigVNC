# .NET SDK 11.0.101（Windows x64 完整展开树）

- 来源：.NET 官方 <https://dotnet.microsoft.com/download/dotnet/11.0>，
  SDK 11.0.101 Windows x64 zip（二进制发行版，非安装器）。
- 许可：MIT（`LICENSE.txt`）；第三方声明见 `ThirdPartyNotices.txt`。
  2026-12-30 核对：LICENSE.txt 为 .NET Library 条款，正文明确允许
  "install and use any number of copies" 与以 object code form 复制分发
  Distributable Code（限制与 VS 条款一致：不得以受 Excluded License 约束的
  方式分发源码、不得 "publish the software for others to copy"——本仓库
  分发的是构建工具而非冒充微软产品的副本，第三方声明文件随树入库）；
  `ThirdPartyNotices.txt`（1377 行）逐项列出 ASP.NET(MIT)、Slicing-by-8(BSD)、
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

## 更新流程

见 `../MANIFEST.md` 第 2 条；升级操作的坑（火绒删除锁）见
`.claude/handoff-keng.md` K-130。
