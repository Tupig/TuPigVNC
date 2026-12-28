# Inno Setup 6（Windows 安装器编译器）

- 来源：jrsoftware.org <https://jrsoftware.org/isdl.php>。
- 许可：Inno Setup License（自由软件，含 BSD 风格条款；见树内 LICENSE）。
- 组成：`ISCC.exe`（命令行编译器，CI/本地发版都调它）+ 编译引擎 DLL +
  `Default.isl`（默认语言）+ `ISetup.chm`（文档）。

## ISetup.chm 是发版核对的上游依据

`src/build/release/InstallerManifest.cmake` 的安装清单三条核对
（源文件在位性 / 快捷方式指向 / [Dirs] 创建）的语义依据来自 Inno 官方文档——
**ISetup.chm 就是那份文档**（用 `hh.exe -decompile` 或 7z 解包读原文）。
跨大版本升级 ISCC 前必须先解包新 chm 核对语义是否变化
（Excludes 的 Unix 风格匹配、Flags 大小写不敏感这些行为都验证过）。

## 为什么用命令行版

发版流程（CI 与本地 `build.cmd -Installer`）只调 `ISCC.exe`，不需要 IDE。

## 更新流程

见 `../MANIFEST.md` 第 3 条。
