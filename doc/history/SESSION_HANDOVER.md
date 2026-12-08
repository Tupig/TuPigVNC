# TuPigVNC 会话交接文档

> 本文档整合自 2026-11-25 至 2026-12-08 期间的单条长会话（539 条用户消息、
> 250 次提交、v0.0.28 → v1.1.4）。目的是让后续接手者不必读完 383MB 的原始
> 日志也能完整了解项目由来、已确认的需求边界和仍待处理的事项。
>
> **重要**：本文是历史整理，不是对当前代码状态的保证。文中「已完成」的判定
> 一律指当时有测试证据；「待确认」项需重新核对代码和运行结果。

---

## 一、项目由来与硬约束

### 1.1 起点

从 [TigerVNC](https://github.com/TigerVNC/tigervnc) 拉取源码，改造成自己的
TuPigVNC 项目并推送到个人 GitHub 仓库。品牌、网址全部替换为 TuPigVNC。

### 1.2 不可动摇的硬约束

| 约束 | 说明 | 当前状态 |
|---|---|---|
| 语言 | 最初要求「所有代码只能是 C/C++」；后续接受 .NET，前提是**自包含打包** | 已调整：原生核心 C++20 + 前端 WPF/.NET |
| 平台 | 只支持 64 位，最低 Windows 10 x64 | 已确认 |
| 语言（界面） | 所有用户可见内容必须中文，不允许英文残留 | 持续维护中 |
| 构建 | 必须自包含：不依赖系统装 .NET 运行时 | 已实现（项目内 SDK + 自包含发布） |
| 版本 | 自动递增版本号并自动发布 Release | 已实现（GitHub Actions） |

### 1.3 长期质量要求（猪哥反复强调）

- **「不要有任何跳过呀」** —— 已确认的缺陷一个都不许略过。
- **「测试的内容不要提交入库」** —— 测试断言必须在提交前
  `git checkout -- src/tests/` 还原，只提交产品代码。
- **防回归测试必须做变异验证** —— 把修复打回原样，确认测试真会红。
  这是判断「测试有没有用」的唯一标准。
- **不要用编译成功冒充功能完成** —— 每个功能要有真实运行证据。
- **等待期间不要停住** —— 跑 CI / 等子代理时，同时推进其他未完成工作。

---

## 二、技术架构（当前形态）

### 2.1 三层结构

```
TuPigVNC.sln
├── src/common/              上游 TigerVNC 协议层（233 个文件，C++）
│   ├── rfb/                 RFB 协议编解码、CConnection、各类 Decoder
│   ├── network/             TcpSocket、SocketListener
│   └── core/                Logger、Rect、Region 等基础设施
├── src/ui/TuPigVNC.Core/    原生核心封装（4 个文件，C++20）
│   ├── VncSession.{h,cxx}   会话生命周期、事件循环、帧缓冲、输入队列
│   └── VncAbi.{h,cxx}       C ABI：所有 extern "C" 入口 + 异常边界
├── src/ui/TuPigVNC.Wpf/     WPF 前端（32 个文件，C#）
│   ├── MainWindow.*         主工作台、连接、历史、设置六页
│   ├── SessionWindow.*      远程桌面窗口、键鼠、全屏、渲染
│   └── Services/            剪贴板、凭证、重连、更新、隧道等
└── src/tests/               三层测试
    ├── unit/                原生 GTest（284 项）
    ├── wpf/                 WPF 功能测试（710 项）
    └── e2e/                 端到端真实连接测试（29 项）
```

**代码规模**：原生约 18700 行，托管约 13200 行。

### 2.2 关键设计决策

**为什么核心用 C ABI 而不直接暴露 C++ 类**

`VncAbi.h` 定义了一套纯 C 接口（`vnc_create` / `vnc_connect` /
`vnc_copy_frame` 等），所有 `extern "C"` 入口都做异常边界。这样做的原因：

- 不同编译器/不同 STL 版本之间 C++ ABI 不兼容；
- 异常一旦穿越 C ABI 边界在 MSVC 上就是 `std::terminate`；
- 托管侧 P/Invoke 只能对 C 签名做稳定封送。

**为什么错误串必须保持英文**

核心的 `reportError("end of stream", 1)` 这类消息**同时承担两个职责**：

1. 显示给用户（由 `RfbErrorText.Localize` 在展示层翻译）；
2. 作为 `ReconnectPolicy.IsRetryable` 判断「该不该自动重连」的
   机器可读标识（匹配 `"timeout"` / `"end of stream"` 等关键词）。

如果直接在核心翻成中文，第 2 条会失效——本来该断的连接会无限重连。
这是架构上的硬约束，改核心错误串前必须先确认 `ReconnectPolicy` 不受影响。

**为什么用 WPF 而不是 WinUI 3**

本机（猪哥的开发机）的 WinUI 3 渲染管线坏死，只能退回软件渲染。
WPF 在同样环境下正常。

**帧同步用「快照 + 脏矩形」**

核心侧 `copyToExternal()` 在 `fbMutex_` 下发布一份独立快照，
UI 通过 `vnc_copy_frame` / `vnc_copy_frame_rect` 读取。4K 下整帧
33MB，每帧全拷是纯浪费，所以只搬变化的矩形。

---

## 三、已确认的需求清单（按主题）

### 3.1 界面与交互

- 要做**真正不同的设计**，不是同一布局换三种颜色；选定「工作台」方案。
- 整体紧凑，左右和中间区域收窄，减少「AI 味」。
- **项目提示不弹窗**，用内联状态条。
- 设置页不要大量空白，控件要能看清是选择还是下拉。
- 原版已有的设置不能无故减少（尤其显示器布局）。
- 连接远程桌面后隐藏主界面，关闭远程窗口后恢复主界面。
- 更新界面要有更新说明和下载速度，说明要正规。
- 关于页去掉项目链接那一行，底部贴近按钮。

### 3.2 功能实现

- 自适应缩放（窗口大小变化时远程画面比例正确）。
- 文件传输，尤其询问 Mac 适配可行性。
- 安装目录下 DLL / DAT 等文件分类摆放。
- 远程构建安装包。
- 国内加速更新（默认走镜像，失败才直连），要有百分比和速度。
- 凭据管理的账号密码修改入口。

### 3.3 质量与流程

- 新需求和 bug 要建 issue 跟踪。
- 逐文件审查、测试、修复、检查死代码。
- 真实场景验证：断线重连、显示缩放、账号密码、更新加速、安装目录主程序。

---

## 四、已知问题与修复脉络

### 4.1 已完成的主要修复（按提交倒序摘录）

| 版本 | 内容 |
|---|---|
| v1.1.4 | 6 项审查确认缺陷：鼠标卡键 / 分辨率缩小 / 剪贴板误清 / 全屏快捷键 / 异常边界 / 英文提示 |
| v1.1.3 | E2E 浮层右键用例 CI 偶发失败 |
| v1.1.2 | 8 项审查确认缺陷（回放/输入/隧道/命令行） |
| v1.1.1 | 会话生命周期竞争（UAF / 双重释放） |
| — | 13 项审查确认缺陷（远程部署/设置/回放/历史） |

### 4.2 反复出现的坑（已写入记忆）

这些是踩过多次、已经沉淀成规则的经验：

| 主题 | 教训 |
|---|---|
| `.cmd`/`.bat` 编码 | 必须纯 ASCII，中文注释会让 cmd 死循环 |
| 剪贴板换行 | `writeClientCutText` 拒绝 `\r`，发送前必须转 LF |
| 网络写线程 | `VncSession` 网络写必须经 `enqueue` 走事件循环线程 |
| fence 标志 | `CConnection::fence` 会剥掉 request 位；`1<<31` 不是 `1u` |
| P/Invoke 字符集 | 含 `ByValTStr` 的结构体必须显式 `CharSet=Unicode` |
| RC 依赖 | `OBJECT_DEPENDS` 在 VS 生成器无效，用 `configure_file` + 哈希 |
| E2E 假服务器 | PixelFormat 是 16 字节不是 13，`redMax` 各占 2 字节 |
| 假通过陷阱 | ① catch 里拿异常消息当事件内容，`Contains` 永远为真；② E2E 引用 publish 产物不是源码 |
| 字符串池化 | 数二进制里字符串出现次数不可移植（MinGW 2 份 / MSVC 1 份） |
| 认证回调死锁 | 认证回调同步阻塞事件循环线程，UI 线程 stop 理论上可死锁（**未修**） |

---

## 五、测试体系

### 5.1 三层测试

| 层级 | 位置 | 数量 | 用途 |
|---|---|---|---|
| 原生单元 | `src/tests/unit/` | 284 | 协议编解码、核心逻辑、服务端资源 |
| WPF 功能 | `src/tests/wpf/` | 710 | 界面状态、配置持久化、输入映射 |
| 端到端 | `src/tests/e2e/` | 29 | 真连接、真渲染、真布局 |

### 5.2 运行方式

```powershell
# 原生（在构建目录下）
cd tmp/build/native/tests/unit && ctest

# WPF（需先发布产物）
./tool/sdk/dotnet/11.0.100/dotnet.exe publish src/ui/TuPigVNC.Wpf/TuPigVNC.Wpf.csproj `
    -c Release -p:Platform=x64 --output tmp/build/publish
./tool/sdk/dotnet/11.0.100/dotnet.exe run -c Release --project src/tests/wpf/WpfFunctionalTests.csproj

# E2E
./tool/sdk/dotnet/11.0.100/dotnet.exe run -c Release --project src/tests/e2e/E2ETests.csproj
```

**注意**：E2E 和 WPF 测试引用的是 `tmp/build/publish/bin/` 下的**发布产物**，
改了 XAML 或源码必须重新 build + 手动 `cp` 同步，否则跑的还是旧 DLL。

### 5.3 变异验证流程

1. 写完防回归测试，先跑通（绿）；
2. 把产品代码的修复**改回原样**；
3. 重跑测试，**必须变红**；
4. 恢复修复，重跑（绿）；
5. `git checkout -- src/tests/` 还原测试，只提交产品代码。

---

## 六、当前状态与待办

### 6.1 已确认完成

- 原生 284 / WPF 710 / E2E 29 全部通过。
- 自动发布流水线可用（v1.1.4）。
- 目录重构完成（`src/` `build-support/` `doc/` `tool/` `tmp/`）。

### 6.2 明确未完成

| 事项 | 说明 |
|---|---|
| **Mac 适配** | 只有询问，未验证协议可行性；作为独立验收门槛 |
| **SFTP 文件传输** | 同上，未实现 |
| **Raw Input 支持** | 独占全屏/部分 HID 游戏绕过低级钩子，未覆盖 |
| **UIPI 提权场景** | 管理员窗口的按键抓不住，需 manifest 提权 |
| **真实设备回归** | 断线重连、显示缩放、更新加速需要真实场景验证 |

> **认证回调死锁**：2026-12-08 复核后从待办中移除。取消令牌会在 UI 线程
> `Cancel()` 时立刻唤醒事件循环线程，`requestStop()` 也有自线程判断不会 join
> 自己；`Dispose()` 另有 5 秒超时兜底。死锁路径不可达，不需要异步化重构。

### 6.3 需要重新核实的线索

以下来自子代理的静态审查报告。**2026-12-08 已逐条回到代码核实**：

| 线索 | 结论 | 代码位置 |
|---|---|---|
| 富格式剪贴板位标志与下标语义错位 | **已修**。`clipboardProvide` 入口 `flags &= clipboardFormatMask` 清掉 action 位；`clipboardIndexFromFlag` 拒绝非单个 2 的幂 | `VncSession.cxx:1663`、`:1696` |
| 会话延迟销毁与普通销毁之间的双重释放 | **已修**。`claimDestroy()` 用 `acq_rel` 交换仲裁所有权，循环线程与 reaper 线程抢输的一方直接返回 | `VncSession.cxx:636`、`VncAbi.cxx:237` |
| 失焦后旧鼠标限速事件重新按下远端鼠标 | **已修**。`PointerThrottle.CancelPending()` 在 `ReleaseAllKeys` 里作废待发队列 | `SessionWindow.xaml.cs` |

前两条属于 v1.1.1（`fd0535ead`）和更早的审查修复批次，不是新增问题。

---

## 七、给接手者的建议

1. **先跑一遍全部测试**，确认当前基线绿。
2. **读 `doc/history/REFACTORING_PLAN.md`** 了解目录重构的完整方案。
3. **读 `.claude/plans/IMPLEMENTATION_PLAN.md`** 了解阶段性计划。
4. **改核心错误串前先看 `ReconnectPolicy`**，那是架构硬约束。
5. **任何「已修复」的结论都要有变异验证**，否则视为未验证。
6. **提交前检查 `git status`**，确保 `src/tests/` 已还原。

---

*文档生成时间：2026-12-08*
*数据来源：会话日志 `9dfe6505-...jsonl`（539 条用户消息）+ 250 次提交历史*
