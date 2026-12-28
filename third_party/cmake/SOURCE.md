# CMake 4.4.3（Windows x64 完整展开树）

- 来源：CMake 官方 <https://cmake.org/download/>，Windows x64 zip 发行版。
- 许可：OSI 许可（树内各组件的 LICENSE/版权正文见 `doc/cmake/html` 与
  `share/cmake-4.4/Templates/`）。
- 实测：`bin/cmake.exe --version` 输出 `cmake version 4.4.3`。

## 为什么入库

「克隆即可用」的硬性标准（见 `.claude/rules/dependency-cache-layout.md`
第零节）要求构建期零网络请求。CMake 是原生构建的发起者，必须离线在位。

## 为什么是完整展开树

构建时经 `src/build/build.cs` 显式传 `-DCMAKE_GENERATOR_INSTANCE` /
工具链路径，全部指向本树内路径——删减文件（doc/man 之外）会破坏
「任何人 clone 下来就能用」的可移植性（绝对路径不落盘，相对路径解析依赖完整树）。

## 更新流程

见 `../MANIFEST.md`「更新流程」第 1 条。锚点哈希变更必须同步台账。
