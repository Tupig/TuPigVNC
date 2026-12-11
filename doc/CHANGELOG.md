# 更新日志

本文件记录 TuPigVNC 的所有重要变更。

格式遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

---

## [1.1.16] - 2026-12-10

### 修复

- **凭据迁移**：旧位置凭据迁移失败时保存会遮住旧数据——迁移状态与「不存在」区分开，读不到旧文件时拒绝创建目标，避免旧密码永远搬不过来。

---

## [1.1.15] - 2026-12-10

### 修复

- **更新说明分页**：更新说明限高 220 DIP 分页，翻页后重算窗口高度，长说明不再把窗口撑满半屏。

---

## [1.1.14] - 2026-12-10

### 修复

- **记录页留白**：收窗口时 Margin 重复计算，中栏/右栏底部多出 19 DIP 空白。

---

## [1.1.13] - 2026-12-10

### 修复

- **记录页留白**：去掉分页器下方多余空白，右栏间距收紧。
- **剪贴板**：防止断开/切换会话时误清本机剪贴板内容，加严安装发布验证。
- **SSH 隧道**：隧道地址改用单冒号格式，修复端口大于 59635 时连不上的问题。
- **CI 警告**：清掉全部 13 条警告，MSB3539 根因修复。
- **快捷键配置**：修饰键存进配置后读不回来，设了等于没设。

### 变更

- **测试移出产品仓库**：产品对 `src/tests` 的全部接线（CMake/构建脚本/CI/文档）摘净；原生核心下的 python 冒烟脚本一并移出。正式环境与测试彻底切割——对外文档不再引用 `tmp/tests`。
- **文档归纳**：重写构建指南、补版本日志、给历史快照加时效声明。

---

## [1.1.11] - 2026-12-09

### 修复

- **剪贴板误清**：断开/切换会话时收紧清理条件，防止误清本机剪贴板内容；加严安装发布验证。
- **SSH 隧道地址**：隧道地址改用单冒号格式，修复端口大于 59635 时连不上的问题。
- **CI 警告**：清掉全部 13 条警告；MSB3539 根因修复。

### 变更

- **凭据目录**：凭据文件改放安装目录 `User\`，与连接历史同目录。

---

## [1.1.5 ~ 1.1.10] - 2026-12-08 ~ 2026-12-09

### 新增

- **SSH 文件传输**：会话窗口工具栏支持单文件上传/下载/取消（SFTP）。
- **前台原始键盘输入**：默认关闭的 Raw Input 试验模式，按键映射与去重已测。

### 修复

- **会话生命周期**：修三处销毁竞争（UAF/双重释放/reaper 线程），补齐剩余四处同类；析构等待建连线程时留日志，不再静默卡死。
- **剪贴板**：远端内容粘不过来（失焦期间回焦被丢弃）；本机复制后远端无法粘贴；跨进程锁加严。
- **回放/录制**：录制器整数溢出与刷盘缺失；录制漏松键/滚轮；`_handle` 并发释放 UAF。
- **输入**：鼠标卡键；分辨率缩小时黑边区域鼠标无响应；取消连接卡 20 秒。
- **部署**：部署脚本 TOCTOU 提权 + 超时任务泄漏 + SMB 凭据冲突提示；远程部署校验主机名，拒绝路径改写和参数注入；远程执行凭据通道 + 控制台输出编码。
- **设置/历史**：编码设置静默失效；快捷键修饰键存进配置后读不回来；删除记录后仍用旧密码；历史删除后面板收起防误删。
- **显示**：全屏拉伸填满；跨屏全屏失效；认证框/延迟显示；性能浮层展开横跨整屏。
- **更新**：版本号出现「vv0.0.41」双 v 前缀；关于页短说明被切成 2/2 页撑空白；进「更新与关于」页才自动检查远端版本。

### 变更

- 记录列表每页最多收纳（分页不用滚动条）；点文件默认隐藏。
- 核心日志转发到运行日志——「想看详细信息看不到」的根因修复。
- 依赖校验从逐段 Get-Item 改成单次读取，3 分钟降到 28 秒。
- 搭建端到端测试架构（29 项真实连接用例），修重连死循环和重命名无反应。

---

## [0.0.25 ~ 0.0.48] - 2026-12-01 ~ 2026-12-07

### 修复（摘录）

- **兼容性**：Apple 远程桌面「连上就断」死循环（服务器未通告 fence 时绝不主动发）；握手未出画就失败一律不重连，不依赖错误文案；渲染失败明确不可重连。
- **凭据/历史写盘可靠性**：File.Replace 被占用时异常被静默吞掉导致偶发「删除后仍读到」。
- **协议**：空密码服务端拒绝一切连接；本机共享对局域网不可用；wmic 在新版 Win11 缺失。
- **崩溃**：resizeFramebuffer 超限时回滚 server 尺寸避免 assert 崩溃；录制分辨率变化崩溃。
- **日志**：日志无限增长；键盘钩子句柄泄漏；安装包启动即崩（补 DirectWriteForwarder）。
- **构建**：`.cmd` 注释用纯 ASCII 避开 cmd 代码页死循环；CI 依赖清单剔除未入库的 .pdb。

---

## [0.0.2 ~ 0.0.24] - 2026-11-25 ~ 2026-12-01

品牌化改造的首次密集迭代期：目录重构、C++20 迁移、完整中文化、自更新
功能、三层测试体系（原生 284 / WPF / e2e）与自动化发布流水线在此期间建立。
明细见 [SESSION_HANDOVER.md](history/SESSION_HANDOVER.md)。

---

## [未发布]

### 修复

- **CI 脚本注入**：`msvc.yml` 把提交信息直接内插进 PowerShell 脚本，提交信息中的引号会破坏脚本语法，且可被用于执行任意命令。改为通过环境变量传递。
- **MSVC 构建失败**：阶段 1 目录重构把 `contrib/` 移到 `src/contrib/` 后，`CMakeLists.txt` 的 include 路径未同步更新，导致 `msvc_compat.h` 找不到。
- **静态 CRT 冲突**：`cmake_minimum_required(VERSION 3.10)` 使 CMP0091 保持 OLD，`CMAKE_MSVC_RUNTIME_LIBRARY` 被静默忽略，代码按 `/MD` 编译而静态 gtest 是 `/MT`，链接报 `LNK2038`。升级到 3.21。
- **目录重构遗留**：`shift_lock.xpm` 的 `static char *`（C++20 报 C2440）、`gesturehandler.cxx` 与 `AuthDialog.cxx` 的相对 include 路径、`vncconfig`/`winvnc`/`wm_hooks` 的 `${CMAKE_BINARY_DIR}/win` 全部指向重构前的位置。
- **Windows 日志丢失**：`mkdir_p` 只识别 `/` 分隔符，而 winvnc 传入纯反斜杠路径，多级目录创建失败且错误被静默丢弃。Windows 分支改用 `std::filesystem`。
- **中文乱码**：MSVC 缺少 `/utf-8` 编译选项，Inno Setup 脚本缺少 UTF-8 BOM。
- **翻译格式符**：3 处 POSIX 位置参数（`%1$d`）、1 处多余格式符，会触发未定义行为。
- **CodeQL**：Action 从 v3 升级到 v4（v3 将于 2026 年 12 月停止服务）。

### 变更

- **消除重复代码**：`PlatformWin32.cxx` 与 `UpdateCheckerWin32.cxx` 各自的 UTF-8 与 UTF-16 转换函数、可执行路径获取合并为 `core::widen` / `core::narrow` 与 `getPlatform().executablePath()`。
- **注册表路径常量**：`parameters.cxx` 中 4 处硬编码的 `Software\TuPigVNC\vncviewer` 提取为具名常量。
- **vcpkg 缓存键**：改用显式 `VCPKG_CACHE_VERSION`，避免每次调整工作流都重装依赖。
- **代码风格**：新增 `.clang-format`，新增文件统一为 2 空格缩进、指针靠类型。
- **社区配置**：新增 PR 模板。

---

## [0.0.1] - 2026-11-25

首个正式版本。基于 TigerVNC 1.16 代码库进行品牌化与现代化改造。

### 新增

- **品牌化**：项目更名为 TuPigVNC，官网地址指向 https://github.com/TuPig/TuPigVNC
- **完整中文本地化**：931 条界面字符串、全部文档与 man 手册页翻译为简体中文
- **自更新功能**：检查 GitHub Releases → 自动下载 → SHA-256 校验 → 静默安装 → 自动重启
- **品牌图标**：基于品牌原图生成全套应用图标（PNG 16~512、ICO、ICNS、SVG）
- **界面图标**：采用 Lucide 图标集（ISC 许可），菜单项带图标
- **Apple 简约风主题**：现代圆角、柔和的配色方案
- **静态构建**：Windows x64 单文件安装包，无 DLL 依赖
- **编译优化**：启用 LTO 链接时代码生成，可选 AVX2 指令集

### 变更

- 项目目录结构重构为标准 Modern CMake 布局（`src/`、`assets/`、`i18n/`）
- 版本号采用语义化版本（SemVer），从 0.0.1 起步
- 平台代码归拢至 `src/platform/`（unix、windows）
- Windows 构建改为仅 x64 静态链接

### 修复

- FLTK 在磁盘根目录（`C:\FLTK`）创建配置文件的问题（上游 #822）
- `zh_CN.po` 中 msgid 与 msgstr 换行不一致导致 `msgfmt` 编译失败

### 移除

- **Java 客户端**：删除 59,903 行 Java 代码，项目纯 C/C++
- **Linux 容器构建脚本**：仅保留 Windows 构建
- **Python/Shell 辅助脚本**：重写为 C++ 工具

### 工程化

- GitHub Actions：Windows x64 自动构建、打 tag 自动发布安装包
- CodeQL 安全扫描、Dependabot 依赖更新
- Secret Scanning、推送保护、分支保护
- 文档体系：上游 issue 分类、项目审查、安全审计、性能优化报告

---

[unreleased]: https://github.com/TuPig/TuPigVNC/compare/v1.1.11...HEAD
[1.1.11]: https://github.com/TuPig/TuPigVNC/releases/tag/v1.1.11
[1.1.10]: https://github.com/TuPig/TuPigVNC/releases/tag/v1.1.10
[1.1.5]: https://github.com/TuPig/TuPigVNC/releases/tag/v1.1.5
[0.0.48]: https://github.com/TuPig/TuPigVNC/releases/tag/v0.0.48
[0.0.25]: https://github.com/TuPig/TuPigVNC/releases/tag/v0.0.25
[0.0.2]: https://github.com/TuPig/TuPigVNC/releases/tag/v0.0.2
[0.0.1]: https://github.com/TuPig/TuPigVNC/releases/tag/v0.0.1
