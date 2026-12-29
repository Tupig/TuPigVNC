# TuPigVNC 文档索引

本目录集中放置构建、架构、验收与项目说明。验收记录仅表示记录时的情况，使用前请核对当前版本。

## 一、现行文档

### 开发与构建

| 文档 | 说明 |
|------|------|
| [ARCHITECTURE.md](ARCHITECTURE.md) | **架构说明（当前有效）**：组件划分、发布三层布局、third_party、数据目录、Apple 剪贴板守卫、更新链路——每条对到代码 |
| [贡献指南](../.github/CONTRIBUTING.md) | 开发、验证纪律与人工智能使用政策 |
| [BUILDING.txt](BUILDING.txt) | 构建指南：Windows x64 一键构建（`build.cmd`）+ 上游 CMake 配方 + 工具链依赖说明 |

### 项目说明

| 文档 | 说明 |
|------|------|
| [README.rst](README.rst) | 项目介绍、组件说明与法律声明 |
| [CHANGELOG.md](CHANGELOG.md) | 版本变更记录（遵循语义化版本） |
| [LICENCE.TXT](../LICENCE.TXT) | GNU 通用公共许可证（GPL-3.0） |

### 验收

| 文档 | 说明 |
|------|------|
| [DEVICE_REGRESSION.md](DEVICE_REGRESSION.md) | 真实设备验收方法及历史记录；历史清单含过时内容，不表示当前已通过 |

## 二、快速开始

1. 读 [README.rst](README.rst) 了解项目
2. 读 [贡献指南](../.github/CONTRIBUTING.md) 了解纪律与验收要求
3. 按 [BUILDING.txt](BUILDING.txt) 构建（Windows x64 推荐 `build.cmd` 一键构建）
4. 从 [GitHub Releases](https://github.com/Tupig/TuPigVNC/releases) 下载安装包

## 三、问题反馈

- 缺陷报告：[Issues](https://github.com/Tupig/TuPigVNC/issues)
- 功能请求：[Issues](https://github.com/Tupig/TuPigVNC/issues)
