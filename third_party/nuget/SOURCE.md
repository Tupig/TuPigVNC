# NuGet 离线包源（7 个 nupkg）

- 来源：nuget.org 官方 flatcontainer
  <https://api.nuget.org/v3-flatcontainer/{包名小写}/{版本}/{文件名}>。
- 许可：netcore/aspnetcore/windowsdesktop runtime pack = MIT；
  microsoft.windows.sdk.net.ref = MIT（.NET SDK 的 Windows SDK 投影）。
- 消费方：`src/build/NuGet.Config` 的 `globalPackagesFolder` 离线还原
  （RestoreConfigFile 经 `Directory.Build.props` 显式指定——
  NuGet 不会自动发现兄弟目录的配置，见 dependency-cache-layout 第五节）。

## 版本配套纪律

**当前生效 11.0.1 三件**（与 Directory.Build.props 的
RuntimeFrameworkVersion=11.0.1、third_party/dotnet 的 bundled 11.0.1 配套）；
11.0.0 三件是 SDK 回退保险。windows.sdk.net.ref 是 Windows SDK 投影，
只跟 SDK 版本走（10.0.19041.87）。

**不钉 RuntimeFrameworkVersion 的后果**：SDK 自己挑「当前可用的」runtime pack，
本地与 CI 出的包 DAC 文件名不同，「本轮发布了什么」语义相反
（详见 dotnet/SOURCE.md 与 dependency-cache-layout 第二节 2）。

## 哈希

7 个包全量 sha256 见 `../MANIFEST.md`（从 `.claude/rules/` 迁入，已核对一致）。
