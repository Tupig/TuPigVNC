# 贡献指南

感谢你对 TuPigVNC 的关注！本文档说明如何参与项目开发。

## 目录

- [行为准则](#行为准则)
- [如何贡献](#如何贡献)
- [开发环境](#开发环境)
- [代码规范](#代码规范)
- [提交规范](#提交规范)
- [文档规范](#文档规范)

---

## 行为准则

参与本项目即表示你同意遵守[贡献者公约](https://www.contributor-covenant.org/zh-cn/version/2/1/code_of_conduct/)。

## 如何贡献

### 报告缺陷

1. 先搜索[已有 issue](https://github.com/TuPig/TuPigVNC/issues)，避免重复
2. 使用[缺陷报告模板](ISSUE_TEMPLATE/bug_report.md)
3. 提供**可复现的最小示例**、操作系统与版本信息

### 提出功能请求

1. 使用[功能请求模板](ISSUE_TEMPLATE/feature_request.md)
2. 说明**使用场景**与**期望行为**

### 提交代码

1. Fork 本仓库
2. 从 `main` 创建特性分支：`git checkout -b feat/your-feature`
3. 按[代码规范](#代码规范)编写代码
4. 提交 Pull Request

## 开发环境

### 依赖

| 依赖 | 版本 | 用途 |
|------|------|------|
| CMake | ≥ 3.21 | 构建系统 |
| C++ 编译器 | 支持 C++20 | MSVC 2022 / GCC 11+ / Clang 14+ |
| vcpkg | 最新 | 依赖管理 |

### 构建（Windows x64）

以下命令在仓库根目录执行。原生构建产物建议放在 `logs/cache/build/native`，CI 使用
`logs/cache/build/ci-native`；构建目录内的 `release` 等子布局不变。
完整说明见[构建指南](../doc/BUILDING.txt)。

```bash
cmake -A x64 \
  -DCMAKE_TOOLCHAIN_FILE=%VCPKG_ROOT%/scripts/buildsystems/vcpkg.cmake \
  -DVCPKG_TARGET_TRIPLET=x64-windows-static \
  -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded \
  -S . -B logs/cache/build/native
cmake --build logs/cache/build/native --config Release
```

## 代码规范

### 语言标准

- **C++20**（`-std=c++20` / `/std:c++20`）
- **C17**（`-std=gnu17` / `/std:c17`）

### 命名约定

| 类型 | 风格 | 示例 |
|------|------|------|
| 类名 | 大驼峰 | `UpdateChecker` |
| 函数/变量 | 小驼峰 | `fetchLatestRelease` |
| 成员变量 | 小驼峰 | `downloadUrl` |
| 常量 | 全大写下划线 | `MAX_BUFFER_SIZE` |
| 头文件保护 | `__模块_文件_H__` | `__CORE_UPDATECHECKER_H__` |

### 代码风格

- **缩进**：2 个空格（不用 Tab）
- **行宽**：≤ 80 列（注释 ≤ 72 列）
- **花括号**：函数使用 Allman 风格（左括号独占一行），控制语句使用 K&R 风格
- **指针**：`int* ptr`（星号靠类型）
- **命名空间**：`core`、`rfb`、`network`、`rdr`

示例：

```cpp
bool UpdateChecker::downloadFile(const std::string& url,
                                 const std::string& destPath,
                                 std::string* error)
{
    if (url.empty()) {
        if (error != nullptr)
            *error = "空网址";
        return false;
    }

    // ...
    return true;
}
```

### 现代 C++ 用法

优先使用现代 C++ 特性：

```cpp
// ✅ 推荐
std::string_view name = getname();
auto it = std::find(vec.begin(), vec.end(), key);
std::optional<int> value = parse(input);
for (const auto& item : items) { }

// ❌ 避免
const char* name = getname();
for (int i = 0; i < vec.size(); ++i) { }
```

### 国际化

本项目**不做多语言**（2026-12-11 拍板）。面向用户的字符串直接写中文，不要用 gettext 的 `_()` 包裹（`i18n.h` 里 `_()` 仍保留为恒等宏，仅为兼容既有 include，不含翻译逻辑）：

## 提交规范

### 提交信息格式

```
<类型>: <简短说明>

<可选正文>

Co-Authored-By: <贡献者>
```

**类型**：

| 类型 | 说明 |
|------|------|
| `feat` | 新功能 |
| `fix` | 缺陷修复 |
| `docs` | 文档更新 |
| `style` | 代码格式（不影响逻辑） |
| `refactor` | 重构（不新增功能、不修缺陷） |
| `perf` | 性能优化 |
| `test` | 测试相关 |
| `build` | 构建系统或依赖 |
| `ci` | CI 配置 |
| `chore` | 杂项 |

**示例**：

```
fix: 修复 FLTK 在磁盘根目录创建配置文件

将 FLTK_PREFS_ROOT 重定向到 %APPDATA%\TuPigVNC，
避免在 C:\FLTK\fltk.org\fltk.prefs 生成配置文件。

Co-Authored-By: Claude Code <noreply@anthropic.com>
```

### 提交粒度

- 一个提交**只做一件事**
- 提交前确保**可编译**
- 提交信息用**中文**描述

## 提交前自查

```bash
# 构建
cmake --build logs/cache/build/native --config Release

# CodeQL 在 CI 定时或手动触发时运行，不是每次提交都会运行
```

## 文档规范

- 面向用户的文档使用**简体中文**
- 技术术语保留英文（如 API、CMake、VNC）
- 代码注释使用**中文**说明
- 文档格式：Markdown（`.md`）或 reStructuredText（`.rst`）

### 文档位置

| 类型 | 位置 |
|------|------|
| 项目介绍 | [`doc/README.rst`](../doc/README.rst) |
| 构建指南 | [`doc/BUILDING.txt`](../doc/BUILDING.txt) |
| 更新日志 | [`doc/CHANGELOG.md`](../doc/CHANGELOG.md) |
| 文档索引 | [`doc/README.md`](../doc/README.md) |
| 验收方法与历史记录 | [`doc/DEVICE_REGRESSION.md`](../doc/DEVICE_REGRESSION.md) |
| API 文档 | 头文件注释 |

## 开发与验证纪律

开发铁律（从 84 条坑位账与 19 条坏习惯合并提炼）
====================================================

> 来源：`.claude/handoff-keng.md`（K-01~K-84，事件账）与
> `.claude/bad-habits.md`（H1~H19，模式账）。本文件是**跨会话生效的铁律**，
> 每条都对应真实踩过的坑，新会话/新协作者开工前必读。

一、事实与证据
--------------

1. **记忆不是证据**。说「已做 / 存在 / 通过」之前，先跑命令看输出。
   （K-70 误判测试源码不可恢复、K-79 以为 dotnet build 会编原生 Core）
2. **因果需要反例检验**。说「证明 / 因为」之前先问：结论为假时，
   这个观察会不会也出现？（K-83 帧数对但内容可能错、K-84 统计量混淆）
3. **「未观察到差异」≠「没有差异」**（K-84）。
4. **管道吃退出码**：`cmd | head` 后 `$?` 是 head 的。要真实退出码就
   保存原始输出，不要接管道后判断（K-16、K-67）。
5. **引用的日志文件必须存在且自己读过**。协作方/自己汇报里的
   「证据」先核磁盘再采信（K-60、K-74）。

二、构建与产物
--------------

6. **改了源码必须重编对应产物**：`src/common/` → rfb/core/rdr；
   `src/ui/TuPigVNCCore/` → TuPigVNCCore target（dotnet build 不编它）；
   WPF → build.cmd。**每次核对产物时间戳 > 源码时间戳**（K-13、K-40、K-79）。
7. **统一构建入口**：日常只用 `build.cmd`；产物先入 stage 校验
   （SHA-256 + 导出接口 + 旧名残留）再切换，失败回滚。
8. **测试加载的 DLL 必须是刚重编的那份**。变异验证改源码不重编 =
   全绿假象（K-40、K-77）。
9. **探针/测试的引用解析会命中 logs 下的旧副本**——构建前清理，
   或产物哈希与发布目录比对（本条来自 2026-12-17 统一构建实战）。

三、验证纪律
------------

10. **修 bug 必须同步交**：可判真的不变量注释（写产品代码里）+
    属性测试（有限空间穷举 / 无界随机+缩小+种子）+ 变异验证
    （改坏真红、还原真绿、红用例逐条、写明重编产物）。
    判据不得为变绿放宽（`.claude/rules/property-test-gate.md`）。
11. **变异必须真进二进制**：变异脚本断言失败 = 没变异 = 假绿，
    必须先确认源码真的被改了再跑（2026-12-17 图片验证实战）。
12. **协议实现必须有权威对照**：照抄注释不等于真的照抄。
    逐字节对照已实测的实现（如上游 PR#88）后再下「一致」结论
    （2026-12-17 flavour 单层格式，K-21 的教训重演）。
13. **同一假设连续两轮无新信息 → 换本质不同的实验**，加对照/反转
    顺序（K-07 四轮偏移、K-84 顺序混淆）。

四、边界与安全
--------------

14. **文件操作只允许在项目目录内**；临时输出只在 `logs/`；
    过程材料只在 `.claude/`（`workspace-boundary.md`）。
15. **凭据绝不进代码、命令行、日志、记忆**。密码暴露过就要提醒更换。
    协作方不读凭据文件；授权不可跨会话转述（K-11、K-23、K-75）。
16. **删除/覆盖前先确认目标现状并留证据**；不删别人的产物、
    不删没备份的未入库源码（K-69 tmp/tests 误删、2026-12-17 二次误删）。
17. **陈旧锁要核进程再删**；权限被拒不绕行、不换工具重试同一动作。

五、协作与派活
--------------

18. **整个项目同时最多 2 个子代理**，产出范围互不重叠；产出必须独立复核，
    「已恢复/已通过」先怀疑再验证（K-71）。
19. **给协作方的活必须带全**：已定方案、验收门、边界、文件范围；
    「方案你建议」= 甩锅（K-24）。
20. **裁决与要求要落盘**（`.claude/` 文件），不靠转述——新会话
    看不到对话（K-25）。
21. **需要用户拍板 → 用询问工具提问**，不在正文列选项等用户打字
    （K-01~K-03）。
22. **跨会话消息交错时停下对齐**，不自行挑一条执行（K-66）。

六、测量与性能
--------------

23. **先说清指标量的是什么**，再谈优化；不把单帧吞吐当链路带宽。
24. **多原子读不是事务**；快照在读取时同锁现算（K-81）。
25. **两三个数据点不构成线性/固定开销证据**（K-54、K-80）。
26. **对照实验平衡/反转顺序**，固定顺序混淆模式与顺序效应（K-84）。

------
维护：新坑先记 `handoff-keng.md`（事件账），重复出现 3 次升为模式进
`bad-habits.md`，跨会话铁律进本文件。三者不重复展开，互相引用编号。


## 人工智能使用政策

TuPigVNC 人工智能使用政策
==========================

大语言模型（LLM）生成内容的法律与伦理地位目前尚不明确。大语言模型基于大量现有作品训练，其中许多作品受要求署名或施加其他条件的许可证约束，其输出可能再现或派生自这些作品，且不标明来源。TuPigVNC 是一个依赖版权与许可证得到尊重的自由软件项目，我们希望同样尊重他人的劳动成果。因此，目前 TuPigVNC 项目对此类内容采取谨慎态度。本政策反映当前情况，并将在情况明朗后重新审视。

任何对 TuPigVNC 的重要贡献均不得包含大语言模型生成的内容，也不得派生自大语言模型生成的内容。此规定适用于所有贡献，包括代码、文档与翻译。

次要的大语言模型生成贡献仍可接受，前提是满足其他全部质量要求。相关提交必须标注 "Assisted-by:" 标签以保证透明。

所有贡献必须由人工提交，且提交者须已审阅、理解该贡献，并能够回答相关问题。

“重要”贡献并无严格定义。该判定由审阅贡献的 TuPigVNC 维护者作出。可参考 GNU 项目对法律上重要变更的定义[^1]。

作为例外，大语言模型生成的重要测试用例贡献可以接受。测试在很大程度上受其所检验代码的约束，再现他人作品的空间较小，且可在不影响 TuPigVNC 本身的情况下移除。此类变更必须单独提交，并标注 "Assisted-by:" 标签，以便将来在需要时识别并移除。

人工智能的其他用途
------------------

本政策涵盖贡献中包含的内容，不涵盖使用人工智能工具进行研究、理解代码、查找缺陷、调试，或在审阅时作为辅助，前提是其输出未被包含在贡献中。本政策同样不涵盖拼写与语法检查、屏幕阅读器等辅助性用途。由人工智能辅助撰写的缺陷报告与评论，应由贡献者在发布前自行核实。

[^1]: https://www.gnu.org/prep/maintain/maintain.html#Legally-Significant


## 许可证

提交代码即表示你同意以 [GPL-3.0](../LICENCE.TXT) 许可证发布你的贡献。

---

<div align="center">

**有问题？** [提交 Issue](https://github.com/TuPig/TuPigVNC/issues)

</div>
