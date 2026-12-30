# NuGet 离线包源（11 个 nupkg）

- 来源：nuget.org 官方 flatcontainer
  <https://api.nuget.org/v3-flatcontainer/{包名小写}/{版本}/{文件名}>。
- 许可（2026-12-30 逐包读取 nuspec 与包内许可文件核对）：
  netcore / aspnetcore / windowsdesktop / nativeaot runtime pack、
  ilcompiler / illink.tasks / ilcompiler runtime = **MIT**
  （nuspec `<license>MIT</license>`，runtime pack 另带 LICENSE.txt 全文）；
  microsoft.windows.sdk.net.ref = **Windows SDK 许可**（nuspec 指向
  `aka.ms/WinSDKLicenseURL`）。2026-12-30 拆包核对：91 个条目中 78 个是
  `.winmd`（API 元数据），4 个 DLL 是 .NET 互操作投影
  （Microsoft.Windows.SDK.NET.dll / WinRT.Runtime.dll 等）。
  **该包随产品发布**（publish 目录的 lib/ 里有这两个 DLL，WpfManifest 已登记），
  因此受 WinSDK 条款第 3 条「随程序分发」约束而非第 4 条「单纯发布」。
  条款的白名单未逐一列出这些投影文件，**redistributability 仍属待确认项**；
  但它是微软在 nuget.org 官方账号公开发布的 targeting pack，从官方渠道取包
  入库的事实已记录，不做「已获授权」宣称。
  dotnet/nuget 各包的第三方声明：`../dotnet/ThirdPartyNotices.txt`
  （ASP.NET=MIT、Slicing-by-8=BSD、Unicode 数据许可等，共 1377 行）已随
  SDK 树入库。
- 消费方：`src/build/NuGet.Config` 的 `globalPackagesFolder` 离线还原
  （RestoreConfigFile 经 `Directory.Build.props` 显式指定——
  NuGet 不会自动发现兄弟目录的配置，见 dependency-cache-layout 第五节）。

## 版本配套纪律

仓库保留 11.0.0 和 11.0.1 两组运行时包；`Directory.Build.props` 未固定
`RuntimeFrameworkVersion`，实际选用版本由入库 SDK 的配置及发布参数决定
（SDK 11.0.101 bundled 11.0.1）。windows.sdk.net.ref 是 Windows SDK 投影，
只跟 SDK 版本走（10.0.19041.87）。

2026-12-29 新增 4 个 11.0.1 包（ilcompiler / illink.tasks / nativeaot runtime /
ilcompiler runtime）：.NET SDK 对文件级 C# 脚本（`src/build/build.cs`）的
restore 会隐式要求它们；离线源缺包时干净克隆构建直接 NU1101 失败
（实测 `logs/offline-cleancheck-build-20261229.txt`）。四个包与 nuget.org
官方下载 SHA-256 一致，签名验证通过。

## 哈希

11 个包全量 sha256 见 `../MANIFEST.md`（从 `.claude/rules/` 迁入，已核对一致）。
