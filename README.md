<div align="center">

# 🐷 TuPigVNC

**Windows 上的 VNC 远程桌面客户端**

点一下，连上另一台电脑。

[![构建状态](https://github.com/TuPig/TuPigVNC/actions/workflows/msvc.yml/badge.svg)](https://github.com/TuPig/TuPigVNC/actions/workflows/msvc.yml)
[![最新版本](https://img.shields.io/github/v/release/TuPig/TuPigVNC)](https://github.com/TuPig/TuPigVNC/releases)
[![许可证](https://img.shields.io/github/license/TuPig/TuPigVNC)](https://github.com/TuPig/TuPigVNC/blob/main/LICENCE.TXT)
![平台](https://img.shields.io/badge/platform-Windows%2064--bit-6C5CE7)
![核心](https://img.shields.io/badge/core-C%2B%2B20-00599C)
![前端](https://img.shields.io/badge/UI-WPF%20%C2%B7%20.NET%2011-512BD4)

</div>

---

## 目录

- [这是什么](#这是什么)
- [主要功能](#主要功能)
- [快速开始](#快速开始)
- [命令行用法](#命令行用法)
- [从源码构建](#从源码构建)
- [目录结构](#目录结构)
- [数据与日志](#数据与日志)
- [常见问题](#常见问题)
- [许可证](#许可证)
- [贡献](#贡献)

---

## 这是什么

TuPigVNC 是一个 **Windows x64 远程桌面客户端**，基于 [TigerVNC](https://github.com/TigerVNC/tigervnc) 1.16
的 RFB 协议代码改造而来。它能连任何标准 VNC 服务器，包括：

- Windows 上常见的第三方 VNC 服务端（RealVNC、TightVNC、UltraVNC 等）
- macOS 系统自带的「屏幕共享」
- Linux 上的 TigerVNC / x11vnc / w0vncserver

程序分两块：

| 部分 | 用什么写的 | 干什么 |
| :--- | :--- | :--- |
| 原生核心 `TuPigVNCCore.dll` | C++20 | 跑 RFB 协议、收帧、发鼠标键盘，事件循环全在这儿 |
| 前端 `TuPigVNC.exe` | C# / WPF（.NET 11） | 界面、连接历史、剪贴板、文件传输、更新这些活 |

核心通过一层纯 C 接口（`VncAbi.h`）暴露给前端，前端用 P/Invoke 调它。两边分开的好处是协议层能独立编、独立演进，前端换界面不用碰协议。

> 顺手说一句：仓库里还带着被控端 `TuPigVNCServer.exe`（我们自己写的 VNC 服务端），
> 用于「本机共享」和「给别人装」两种场景。你自己连别人的机器，不用管它。

版本号唯一来源是 `CMakeLists.txt` 的 `set(VERSION ...)`，其它地方都引用它；发版由 CI 自动完成。

---

## 主要功能

### 连接与协议

| 功能 | 说明 |
| :--- | :--- |
| **标准 RFB 客户端** | Tight / ZRLE / Hextile / Raw / JPEG 编码；协商成功就用，不支持自动跳过 |
| **H.264 编码** | 编译时开启（`ENABLE_H264=ON`），带宽紧张时更流畅 |
| **RSA-AES 安全类型** | 走 nettle 实现，支持 DH(30) 认证——macOS 屏幕共享只给这一种 |
| **SSH 隧道（`-via`）** | 经 SSH 网关建本地端口转发，用系统自带 OpenSSH；密钥认证，不允许交互式密码 |
| **监听模式（`-listen`）** | 本机等着别人反向连进来，适合被远程协助 |
| **连接历史** | 最多 250 条，超出后淘汰「用得最少、最久没连」的；支持搜索、改名、删除、分页 |
| **凭据加密保存** | 用 Windows DPAPI 按当前用户加密后才落盘，勾「记住密码」才写；换用户或拷到别的机器读不出来 |
| **指纹核对** | 首次连一台机器会显示服务器指纹，要你确认过才继续，防中间人 |
| **断线自动重连** | 只重试网络类错误（超时、连接中断）；认证失败、协议不匹配这类重连也没用，直接报出来 |

### 画面与性能

| 功能 | 说明 |
| :--- | :--- |
| **适应窗口缩放** | 服务器分辨率不动，画面按窗口缩放居中，拖窗口即时重算；也能切「原始大小」 |
| **脏矩形渲染** | 只搬变化的那几块区域，4K 静态画面几乎零拷贝 |
| **性能浮层** | 帧率、带宽、Fence 往返、帧间隔、丢帧数、分辨率、累计流量、剪贴板状态，外加带宽趋势和帧间隔小图 |
| **全屏** | 可选当前显示器全屏、全部显示器全屏（设置页里配）；「选定显示器全屏」还没接通，选了会按当前显示器处理并提示 |
| **远程光标** | 服务器端光标形状同步到本机，不用猜在哪 |
| **录制与回放** | 会话窗口点「录制」录成 `.tvnc` 文件（画面 + 鼠标 + 键盘 + 时间轴）；回放入口目前在隐藏的共享页里 |

### 剪贴板与文件

| 功能 | 说明 |
| :--- | :--- |
| **文本剪贴板双向同步** | 收发可分别开关；用内容指纹 + 时间窗防回环，不会 A→B→A 来回死循环 |
| **图片与 RTF 剪贴板** | 支持多格式图片和富文本，macOS 的 Apple 私有通道专门处理过 |
| **Apple 私有通道** | macOS 屏幕共享不认标准剪贴板消息、收到 TigerVNC 扩展消息会直接断连，所以单走私有 pasteboard 通道；2 秒没响应自动降级回标准路径，绝不断连 |
| **SFTP 传文件** | 走 SSH 的 sftp，单个文件上传 / 下载，带主机指纹校验 |
| **手动补发剪贴板** | 会话窗口不在前台时复制的内容，点「发送剪贴板」补发过去 |

### 被控与部署

> ⚠️ **这一段目前在界面上是隐藏的。** 功能（被控端、远程部署、绿色版）的代码都在，
> 但主窗口左侧的「本机共享」入口已按需求收起（`NavShare` 设为 `Collapsed`）。
> 下面是这些功能本身的能力说明，恢复入口后即可使用。

| 功能 | 说明 |
| :--- | :--- |
| **本机共享** | 一键跑起随包分发的被控端，别人用任意 VNC 客户端就能连你这台；可设密码、端口、只读 |
| **远程部署被控端** | 填对方 IP 和管理员账号，程序自动探测系统、把被控端装过去并发起连接 |
| **绿色版导出** | 把被控端打成免安装包，U 盘带走双击就能用 |

### 使用体验

| 功能 | 说明 |
| :--- | :--- |
| **三栏工作台界面** | 左侧导航（最近连接 / 全部记录 / 设置 / 关于），中间记录列表，右侧详情；暗色主题，全中文 |
| **命令行参数** | 支持 `主机:显示号`、`主机::端口`、`.tigervnc` 配置文件，`-h` 看全部 |
| **自动更新** | 检查 GitHub Releases → 国内镜像加速下载（失败回退直连）→ SHA-256 校验 → 静默安装 → 自动重启；任一步不通过就不装 |
| **单文件安装包** | 自包含 .NET 运行时，目标机器不用装任何东西；静态 CRT，不依赖 VC++ 运行库 |

---

## 快速开始

### 1. 下载安装

去 [**GitHub Releases**](https://github.com/TuPig/TuPigVNC/releases) 下最新的 `TuPigVNC_x64.exe`，双击按向导装。

> 装的时候可以勾选要不要一起装被控端（TuPigVNCServer）。只连别人机器的话不勾。
>
> ⚠️ 如果装完启动时弹「缺少 .NET Desktop Runtime」，那是老版本的假提示——程序其实启动不了。别去装运行时，直接从 Releases 下最新版覆盖安装就好。

### 2. 连一台机器

1. 开始菜单启动 **TuPigVNC**；
2. 主机地址填对方的 IP 或主机名，端口留空按 `5900`；要连显示号 1 就填 `5901`，或者地址写 `主机:1`；
3. 点「连接」，需要密码的会弹窗要密码。

第一次连某台机器会让你核对指纹，确认没问题再勾「我已核对」继续。

### 3. 连上以后

会话窗口顶部一排按钮：**原始大小 / 全屏 / 性能 / 录制 / 传文件 / 发送剪贴板 / 断开**。
画面右上角有个性能浮层，默认收起成一行，点一下展开看全部指标（全屏时也能看）。

---

## 命令行用法

```text
TuPigVNC.exe [参数] [主机][:显示号]
TuPigVNC.exe [参数] [主机][::端口]
TuPigVNC.exe [参数] -listen [端口]
TuPigVNC.exe [参数] [.tigervnc 配置文件]
```

| 参数 | 作用 |
| :--- | :--- |
| `-listen [端口]` | 监听模式等别人连进来，默认端口 5500 |
| `-via <网关>` | 经 SSH 网关建隧道，需要 OpenSSH 和配好的密钥 |
| `-h` / `--help` | 帮助 |
| `-v` / `--version` | 版本号 |

两种端口写法别搞混：`主机:1` 是**显示号**（端口 = 5900 + 1），`主机::5901` 是**直接指定端口**。

本版不支持用命令行覆盖原生配置项，其它设置请在界面里改——遇到不认识的参数会直接报错，不会静默忽略。

---

## 从源码构建

### 前置条件

| 需要什么 | 说明 |
| :--- | :--- |
| **Visual Studio 2022 / 2026** | 必须装「使用 C++ 的桌面开发」工作负载（MSVC x64 编译器 + Windows SDK）。**这个不在仓库里，必须自己装** |
| 其它工具链 | CMake、.NET SDK、Inno Setup、离线 NuGet 包、vcpkg 静态库——**全在 `third_party/` 里，仓库自带** |

也就是说，机器上只要有 VS 的 C++ 工作负载，clone 下来就能编，不用再装任何东西。

> **工具链许可说明**：MSVC 和 Windows SDK 目前不在仓库中，构建时需要另行安装。
> 已查阅对应版本的微软许可正文（Visual Studio 2026 Community 条款、Windows SDK 条款）：
> 两者的安装与使用权利均限于许可用户自己的设备或内部网络/构建服务器，
> 许可条款明确要求"软件组件作为整体单元许可，不得拆分安装到不同设备"（VS），
> 并禁止"为他人复制而发布软件"（SDK）；可再分发白名单只覆盖随应用程序分发的
> 运行库等 Distributable Code，不含编译器和整套 SDK。因此整套工具链不适合放入公开仓库；
> 其他依赖的再分发条件也应逐项查阅其许可证及第三方声明。

### 一键构建

仓库根目录执行：

```bat
build.cmd
```

产物：

| 路径 | 内容 |
| :--- | :--- |
| `logs/cache/build/native/` | 原生构建树（`TuPigVNCCore.dll` 等） |
| `logs/cache/build/publish/` | 自包含发布目录，`bin\TuPigVNC.exe` 双击就能跑 |

参数：

| 参数 | 作用 |
| :--- | :--- |
| `-Installer` | 额外打 Inno Setup 安装包，输出 `logs/cache/build/native/release/TuPigVNC_x64.exe` |
| `-Clean` | 先清空 `logs/cache/build/` 再编 |

`build.cmd` 只是个参数解析壳（纯 ASCII，因为 cmd 按 GBK 读文件，中文注释会被当成命令执行）。真正的逻辑在 `src/build/build.cs`——.NET 10+ 的文件级 C# 脚本，用 `third_party/dotnet` 下的 SDK 跑，不需要项目文件。

> **首次构建会联网一次**：.NET SDK 不随仓库分发（微软许可不允许再分发），缺失时 `build.cmd` 会自动从微软官方 CDN 下载固定版本 11.0.101 并用官方公布的 SHA-512 校验后安装。详见 `src/build/get-dotnet.cmd`。其余工具链（CMake、vcpkg、Inno Setup、NuGet 离线包）都在仓库里，无需联网。

### 上游 CMake 配方（可选）

想自己控制构建目录的话，直接调 CMake 也行：

```bat
set VCPKG_ROOT=%CD%\third_party\vcpkg

cmake -S . -B logs/cache/build/native -A x64 ^
  -DCMAKE_TOOLCHAIN_FILE=%VCPKG_ROOT%/scripts/buildsystems/vcpkg.cmake ^
  -DVCPKG_TARGET_TRIPLET=x64-windows-static ^
  -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded ^
  -DENABLE_H264=ON -DENABLE_AUDIO=ON -DENABLE_GNUTLS=OFF -DENABLE_NETTLE=ON

cmake --build logs/cache/build/native --config Release
```

`CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded` 是静态 CRT（`/MT`），必须配 CMake ≥ 3.21，更早的版本会忽略这个变量，最后报 `LNK2038`。

> 各平台更细的说明见 [`doc/BUILDING.txt`](doc/BUILDING.txt)，架构与发布布局见 [`doc/ARCHITECTURE.md`](doc/ARCHITECTURE.md)。

---

## 目录结构

```text
TuPigVNC/
├── src/
│   ├── common/          # 公共库：rfb 协议、core 基础设施、rdr
│   ├── platform/        # 平台相关：windows / unix
│   ├── vncviewer/       # 被核心复用的音频、手势、快捷键
│   ├── contrib/         # 第三方兼容层
│   ├── ui/
│   │   ├── TuPigVNCCore/    # 原生核心：VncSession（会话+事件循环）、VncAbi（C 接口）
│   │   └── TuPigVNCWpf/     # WPF 前端：主窗口、会话窗口、Services 业务逻辑
│   ├── assets/          # 品牌图标、界面图标、安全状态图
│   └── build/           # build.cs 构建脚本 + 安装包配置
├── doc/                 # 架构、铁律、构建指南、更新日志
├── third_party/         # 入库的离线工具链（cmake / dotnet / innosetup / nuget / vcpkg）
└── logs/                # 不入库：构建缓存（logs/cache/<依赖名>/）与运行日志
```

约定：**依赖进 `third_party/` 并入库，缓存进 `logs/cache/` 不入库**。判据是「丢了能不能从别处重新弄出来」——能重建的算缓存，不能的算依赖。

---

## 数据与日志

程序的数据都放在安装目录下，安装目录不可写（比如装在 `Program Files` 又没权限）才回退到 `%LOCALAPPDATA%\TuPigVNC`。

| 位置 | 内容 |
| :--- | :--- |
| `User\history.json` | 连接历史（最多 250 条） |
| `User\` | 配置、加密后的凭据 |
| `logs\TuPigVNC-yyyyMMdd.log` | 运行日志，按天一个文件，只留最近 14 天 |
| `logs\install.log` | 静默安装的记录 |
| `logs\crash-*.log` | 崩溃记录，只写本地、从不自动上传；要反馈问题时点「准备反馈摘要」才生成脱敏版 |

`User\` 和 `logs\` 默认保留：图形界面卸载时会问一句「是否同时删除用户数据和日志」，默认答「否」。静默卸载（`/SILENT`）不弹框，一律保留。绿色版则全部跟着 exe 目录走，整个文件夹搬走历史也一起搬。

排查问题时，把对应那天的 `TuPigVNC-*.log` 贴进 issue 就很有用。

---

## 常见问题

**要装 .NET 运行时吗？**
不用。发布版是自包含的，.NET 运行时已经打包在里面；静态 CRT，也不依赖 VC++ 运行库。

**只有 64 位吗？**
是。32 位目标已彻底移除，CMake 里检测到非 64 位会直接报错。

Linux / macOS 只是「可以连接的远端系统」，不是本项目的分发目标 —— 客户端只有 Windows x64 一版，Linux/macOS 上没有安装包，也不在 CI 里验证。

上游 TigerVNC 的 Unix 服务端源码（`x0vncserver` / `vncserver` / `w0vncserver` 等）已于 2026-12-24 整块移除：上游早已停更，本项目与它也早已天差地别，留着只会让人误以为这里支持 Unix 发布。

**连 macOS 的屏幕共享，剪贴板是好的吗？**
是，走专门的 Apple 私有通道。如果通道没协商成功，2 秒后自动降级回标准路径并提示「已降级」，不会断连。

**自动更新卡住了？**
更新走 GitHub Releases，先试国内镜像，失败回退直连。网络实在不行就手动下最新安装包覆盖装——安装器会先关掉正在运行的旧实例，`User` 里的数据保留。

**为什么 WinUI 3 不用，用 WPF？**
开发机上 WinUI 3 的渲染管线是坏的，只能软件渲染；WPF 在同环境正常。

**日志里那个 `Fence` 是什么？**
RFB 协议里用来测一次往返延迟的机制，浮层上的「Fence」就是它量出来的毫秒数。

---

## 许可证

TuPigVNC 按 **GNU 通用公共许可证第 3 版（GPL-3.0）** 发布，完整条款见 [LICENCE.TXT](LICENCE.TXT)。

上游 TigerVNC 是 GPL-2.0-or-later，与本项目的 GPL-3.0 兼容，版权声明见 [LICENCE.TXT](LICENCE.TXT) 和各源文件头部。提交代码即表示同意以同一许可证发布。

---

## 贡献

动手前先看 [CONTRIBUTING.md](.github/CONTRIBUTING.md)：

1. 先在 [Issues](https://github.com/TuPig/TuPigVNC/issues) 里搜一下，别重复提；
2. Fork，从 `main` 拉分支：`git checkout -b feat/your-feature`；
3. 按规范写（2 空格缩进、C++20、中文注释），改完跑 `build.cmd` 确认能编；
4. 提 Pull Request。

提交信息用中文，格式 `type: 简短说明`，`type` 取 `feat` / `fix` / `docs` / `style` / `refactor` / `perf` / `test` / `build` / `ci` / `chore`。

安全漏洞**不要**公开提 issue，按 [SECURITY.md](.github/SECURITY.md) 私下报告。

---

<div align="center">

**TuPigVNC** · 连上就行，别的少折腾。

[项目主页](https://github.com/TuPig/TuPigVNC) · [问题反馈](https://github.com/TuPig/TuPigVNC/issues) · [版本发布](https://github.com/TuPig/TuPigVNC/releases) · [更新日志](doc/CHANGELOG.md)

</div>
