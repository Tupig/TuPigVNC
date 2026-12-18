# 架构说明（当前有效）

> 截至 2026-12-18 的**代码现状**。每条都对到代码文件与位置；行号以当日工作区为准。
> 历史脉络与决策过程见
> [archive/SESSION_HANDOVER.md](archive/SESSION_HANDOVER.md)（历史交接记录，不保证现状）。

---

## 1. 组件划分

| 目录 | 职责 | 规模（顶层文件数，2026-12-18） |
|---|---|---|
| `src/common/rfb/` | RFB 协议编解码、CConnection、各类消息读写器、Apple 私有剪贴板编解码 | 162 |
| `src/common/core/` | 基础设施：Logger、Rect、Platform 抽象、更新检查器 | 37 |
| `src/ui/TuPigVNC.Core/` | 原生核心封装：`VncSession.{h,cxx}`（会话生命周期、事件循环、帧同步）、`VncAbi.{h,cxx}`（纯 C ABI + 异常边界） | 6 |
| `src/ui/TuPigVNC.Wpf/` | WPF 前端：主窗口、会话窗口、Services（剪贴板、凭据、重连、更新、隧道） | 10（顶层） |
| `src/build/` | 构建脚本 `build.cs` 与发布打包配置 `release/` | 2（顶层） |

**为什么核心用 C ABI**：`VncAbi.h` 定义纯 C 接口（`vnc_create` / `vnc_connect` /
`vnc_copy_frame` 等），所有 `extern "C"` 入口做异常边界——C++ ABI 跨编译器不兼容、
异常穿越 C ABI 边界在 MSVC 上是 `std::terminate`、托管侧 P/Invoke 只能稳定封送 C 签名。

**错误串必须保持英文（架构硬约束）**：核心 `reportError(...)` 的英文消息同时承担
① 展示层翻译的原文、② `ReconnectPolicy.IsRetryable` 的机器可读匹配标识
（匹配 `"timeout"` / `"end of stream"` 等）。改核心错误串前必须先确认重连判定不受影响。

**为什么是 WPF 不是 WinUI 3**：开发机上 WinUI 3 渲染管线坏死（只能软件渲染），
WPF 同环境正常。

## 2. 发布布局（bin / runtime / lib 三层）

`src/build/build.cs` 发布阶段把 dotnet publish 产物重排为三层
（`build.cs:434-485`，日志原话「已是 bin\ + lib\ + runtime\ 结构，跳过重排」）：

```
publish/
├── bin/        主程序 TuPigVNC.exe + 原生核心 TuPigVNCCore.dll + 托管依赖
│               + deps.json/runtimeconfig.json + 被控端 + zh-Hans\
├── runtime/    原生运行库（coreclr、hostfxr、hostpolicy、WPF 渲染库…，
│               即 deps.json 的 native 段）
└── lib/        托管程序集（deps.json 的 runtime 段，路径改写为 ../lib/xxx.dll）
```

安装包对应关系（`src/build/release/tigervnc.iss.in:66-69`）：
`bin\*` → `{app}\bin`，`runtime\*` → `{app}\bin\runtime`，`lib\*.dll` → `{app}\lib`。

三层重排落地于提交 `5d6283b2c`。验证：用 `git archive` 导出的干净树重编并跑完
重排（21 个原生库进 `runtime\`、267 项清单生成成功），三层结构实际启动正常，
连真实 macOS 屏幕共享收到 79~88 帧画面。

## 3. 工具目录 third_party/

仓库自带离线工具链，整目录入库、零配置构建（`git ls-files third_party` = 25,017 个文件）：

```
third_party/
├── cmake/       CMake 4.4（含 bin/cmake.exe）
├── dotnet/      .NET 11 SDK
├── innosetup/   Inno Setup 7.1.1（ISCC.exe + 解压运行时）
├── nuget/       离线 NuGet 包（NuGet.Config 首选源）
└── vcpkg/       vcpkg 端口定义 + 已安装静态库（x64-windows-static）
```

- 历史名 `tool/`，2026-12-18 迁移为 `third_party/`（纯改名，25,017 文件 100% 相似度）。
- 例外规则在 `.gitignore`：`bin/` 总规则下用 `!third_party/**/bin/` 放行，
  `!/third_party/cmake/**/*` 等强制入库。
- **不在仓库内**：MSVC 编译器与 Windows SDK（必须预装 Visual Studio 2022/2026
  含「C++ 桌面开发」工作负载），见 `build/BUILDING.txt` 第一章前置条件。

## 4. 数据目录 User/ 与 logs/

安装目录下两个用户可写目录（`tigervnc.iss.in:61-62`）：

| 目录 | 内容 | 安装器行为 |
|---|---|---|
| `{app}\User\` | 连接历史、配置、凭据 | `Permissions: users-modify`，卸载保留（`uninsneveruninstall`） |
| `{app}\logs\` | 运行日志、安装日志（`logs\install.log`） | 同上；首次运行时由程序创建 |

- 凭据与连接历史同目录（1.1.11 起从旧位置迁入 `User\`）。
- 旧版 `bin\User` 数据由客户端首启时迁移，安装器不删（`tigervnc.iss.in:100` 注释）。

## 5. 剪贴板：Apple 私有通道与守卫规则

macOS 屏幕共享**无视标准 ClientCutText/ServerCutText**、对 TigerVNC 扩展剪贴板
**直接断连**（实测），因此 Apple 对端走私有 pasteboard(0x1f) 消息。
编解码在 `src/common/rfb/ApplePasteboard.{h,cxx}`，发送分发在 `CConnection.cxx`。

五条不变量（`ApplePasteboard.h:12-32`，当前有效）：

| # | 规则 | 守卫位置 |
|---|---|---|
| I1 | 未识别为 Apple 对端（`isApplePeer()==false`）时，四种 Apple 消息一条都不构造、不发送 | `CConnection.cxx:676`（发送点判定，安全类型 31~36 启发式） |
| I2 | AutoPasteboard 发出后 2 秒内无任何响应 → 通道降级回标准 RFB 路径，**绝不断连** | `ApplePasteboard.h:80`（`kDegradeTimeoutMs = 2000`） |
| I3 | Apple 对端**绝不允许**收到 TigerVNC 扩展剪贴板消息（ClipboardCaps/Notify/Provide/Request/Peek，实测断连） | `CConnection.cxx:1008,1015,1019`（`isExtensionClipboardSuppressed()` 三处守卫） |
| I4 | 远端 paste板内容落到本机后不得原样发回（回环防护，两端同口径指纹） | `CConnection.cxx` 发送点记 `lastAppleSentFingerprint_` |
| I5 | 通道状态机单向：Disabled → Active → Degraded，无回边 | `ApplePasteboard.h:68-70` |

通道状态机：`AppleChannelState` + `maySendAppleMessage()`（仅 Active 可发）。

## 6. 更新链路

`UpdateChecker::downloadAndInstall`（`src/common/core/UpdateCheckerWin32.cxx`）：

```
校验下载地址（GitHub 官方域名白名单 + HTTPS）
  → 流式下载安装包（镜像加速，失败回退直连）
  → 下载 SHA-256 校验文件并比对（不符即删包拒装）
  → 生成 TuPigVNC-update.cmd（等本进程退出 → 静默安装 → 重启原入口 → 自删）
  → ShellExecuteExW 启动脚本
```

脚本内关键判定（fail-closed，任一不成立跳清理不装）：
① PowerShell 单次可信等待判定本进程退出（0 才继续，超时/异常不装）；
② 安装器退出码精确 0（动态 `if errorlevel 1` + `if not errorlevel 0` 双行）；
③ 原入口 exePath 存在于磁盘。

静默安装参数：`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS
/LOG="<安装根>\logs\install.log" /SP-`（`UpdateCheckerWin32.cxx:838-839`（提交 a40894938））。

**提权方式（2026-12-18 审计定案）**：`lpVerb="open"` 启动脚本，**不**用 `runas`
（`UpdateCheckerWin32.cxx:885-903` 注释记录了推翻理由：runas 提权的是整个脚本，
脚本末尾 `start` 启动的主程序会继承管理员权限；安装器如需管理员权限由 Inno 自行
请求——见 `third_party/innosetup/whatsnew.htm:122-124`）。用户拒绝 UAC 时
按「取消」处理（`UPDATES_CANCELLED`），不当程序错误。

本节对应提交 `a40894938`。验证：C# 写的隔离夹具
（`logs/issue56-verify/Verify.cs`）对安装器退出码 0 / 1 / 7 / -1 四组，
退出码记录与「成功才删安装包、失败保留」规则 8/8 全过。
