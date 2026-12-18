# TuPigVNC 文档索引

本文档目录收录 TuPigVNC 的各类技术文档。**开工前至少读「铁律」和「构建」两份。**

## 一、现行文档

### 每次开工必读

| 文档 | 说明 |
|------|------|
| [ARCHITECTURE.md](ARCHITECTURE.md) | **架构说明（当前有效）**：组件划分、发布三层布局、third_party、数据目录、Apple 剪贴板守卫、更新链路——每条对到代码 |
| [IRON_RULES.md](IRON_RULES.md) | **开发铁律**：事实与证据、不可逆操作、数据保护、分工纪律、验收要求。从 84 条坑位账与 19 条坏习惯提炼，每条都对应真实踩过的坑 |
| [build/BUILDING.txt](build/BUILDING.txt) | 构建指南：Windows x64 一键构建（`build.cmd`）+ 上游 CMake 配方 + 工具链依赖说明 |

### 项目说明

| 文档 | 说明 |
|------|------|
| [README.rst](README.rst) | 项目介绍、组件说明与法律声明 |
| [CHANGELOG.md](CHANGELOG.md) | 版本变更记录（遵循语义化版本） |
| [AI_POLICY.md](AI_POLICY.md) | 人工智能使用政策：什么内容可以提交、如何标注 |
| [LICENCE.TXT](../LICENCE.TXT) | GNU 通用公共许可证（GPL-3.0） |

### 验收

| 文档 | 说明 |
|------|------|
| [acceptance/device-regression.md](acceptance/device-regression.md) | 真实设备验收清单：记录方法，不表示已通过 |

## 二、历史与归档

历史文档**描述的是当时的状态，不是现状**。判断当前行为以代码和提交历史为准。

| 文档 | 说明 |
|------|------|
| [archive/SESSION_HANDOVER.md](archive/SESSION_HANDOVER.md) | 历史交接记录（2026-11-25 ~ 2026-12-08，v0.0.28 → v1.1.4）。里面的需求边界仍然有效，版本号和待办清单已过时；当前架构以 ARCHITECTURE.md 为准 |
| [archive/HISTORICAL_SNAPSHOTS.md](archive/HISTORICAL_SNAPSHOTS.md) | 2026-11 期间的审查、重构计划与上游 issue 分类合并存档，仅作脉络参考 |
| [archive/upstream-keyboard-protocol.txt](archive/upstream-keyboard-protocol.txt) | 上游 TigerVNC 键盘处理测试协议译文（上游协议参考，非本项目测试） |

## 三、快速开始

1. 读 [README.rst](README.rst) 了解项目
2. 读 [IRON_RULES.md](IRON_RULES.md) 了解纪律与验收要求
3. 按 [BUILDING.txt](build/BUILDING.txt) 构建（Windows x64 推荐 `build.cmd` 一键构建）
4. 从 [GitHub Releases](https://github.com/Tupig/TuPigVNC/releases) 下载安装包

## 四、问题反馈

- 缺陷报告：[Issues](https://github.com/Tupig/TuPigVNC/issues)
- 功能请求：[Issues](https://github.com/Tupig/TuPigVNC/issues)
