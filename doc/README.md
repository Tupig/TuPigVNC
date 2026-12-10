# TuPigVNC 文档索引

本文档目录收录 TuPigVNC 的各类技术文档。

## 项目文档（现行维护）

| 文档 | 说明 |
|------|------|
| [README.rst](README.rst) | 项目介绍、组件说明与法律声明 |
| [BUILDING.txt](build/BUILDING.txt) | 构建指南：一键构建 + 上游 CMake 配方（2026-12-10 重写） |
| [CHANGELOG.md](CHANGELOG.md) | 版本变更记录 |
| [AI_POLICY.md](AI_POLICY.md) | 人工智能使用政策 |
| [LICENCE.TXT](../LICENCE.TXT) | GNU 通用公共许可证（GPL-2.0） |

## 教程与规范（现行维护）

| 文档 | 说明 |
|------|------|
| [SESSION_HANDOVER.md](history/SESSION_HANDOVER.md) | **接手者首选入口**：硬约束、架构决策、已确认需求、已知坑与待办（2026-12-08） |
| [device-regression.md](testing/device-regression.md) | 真实设备回归验收清单（2026-12-09） |
| [keyboard-test.txt](testing/keyboard-test.txt) | 键盘处理测试协议（上游通用协议） |

## 历史快照（不再更新，落地状态见各文时效声明）

| 文档 | 说明 |
|------|------|
| [REFACTORING_PLAN.md](history/REFACTORING_PLAN.md) | 重构实施计划存档：阶段 1~3 已完成，阶段 2 结论「剩余 #ifdef 保留是合理的」 |
| [PROJECT_REVIEW.md](reviews/PROJECT_REVIEW.md) | 2026-11-24 项目审查快照（文首标注已落地项） |
| [SECURITY_AUDIT.md](reviews/SECURITY_AUDIT.md) | 2026-11-25 安全审计快照（文首标注已落地项） |
| [PERFORMANCE.md](reviews/PERFORMANCE.md) | 2026-11-25 性能专项快照（FLTK 架构时代，路径已变；优化思路仍有效） |
| [UPSTREAM_ISSUES.md](upstream/UPSTREAM_ISSUES.md) | 2026-11-24 上游 175 个 open issue 分类快照（统计已过期） |

---

## 快速开始

1. 阅读 [README.rst](README.rst) 了解项目，接手开发先读 [SESSION_HANDOVER.md](history/SESSION_HANDOVER.md)
2. 按 [BUILDING.txt](build/BUILDING.txt) 构建（Windows x64 推荐 `build.cmd` 一键构建）
3. 从 [GitHub Releases](https://github.com/TuPig/TuPigVNC/releases) 下载安装包

## 问题反馈

- 缺陷报告：[Issues](https://github.com/TuPig/TuPigVNC/issues)
- 功能请求：[Issues](https://github.com/TuPig/TuPigVNC/issues)
