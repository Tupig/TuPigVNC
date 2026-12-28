# vcpkg installed 树（C++ 依赖本体）

- **这个目录是「依赖本体」，不是缓存**——`installed/x64-windows-static/` 下是
  nettle/pixman/zlib/libpng 等构建必需的静态库和头文件，
  `build.cs` 显式传 `-DVCPKG_INSTALLED_DIR` 指向这里。
  **当缓存清掉过一次，构建直接失败**（dependency-cache-layout 规则一节的踩坑记录）。

- 来源：vcpkg 端口定义 + 本地按 x64-windows-static triplet 构建
  （`vcpkg/installed/vcpkg/status` 记录每个已装包的版本与 ABI 哈希）。
- 许可：各端口对应（zlib=Zlib、nettle=GPLv3/LGPLv3 双许可、
  pixman=MIT、libpng=PNG 等，见各自 port 文件）。

## 为什么是「已安装树」而不是 ports 定义

「克隆即可用」下，从 ports 重建要联网下载源码包（下载被墙见 K-130 相关）。
把 installed 直接入库，clone 下来就是可用状态；重建路径只是兜底。

## 三个锚点（见 ../MANIFEST.md）

| 锚点 | 为什么锁它 |
|---|---|
| `installed/vcpkg/status` | 全部已装包的版本清单（锁住「装了什么版本」） |
| `installed/x64-windows-static/include/zlib.h` | 头文件（与 libzs.lib **成对锁定**——头与库必须同源） |
| `installed/x64-windows-static/lib/libzs.lib` | 链接的静态库本体 |

## 更新流程

`installed/` **不允许手动改**（任何手动改动都会让「构建可复现」失真）。
升级端口 = 改 vcpkg.json → 全新 binary cache 重装 → 重算三个锚点 → 同步台账。
见 `../MANIFEST.md` 第 5 条。
