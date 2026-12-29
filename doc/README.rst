================
TuPigVNC
================

.. image:: https://github.com/TuPig/TuPigVNC/actions/workflows/msvc.yml/badge.svg
   :target: https://github.com/TuPig/TuPigVNC/actions/workflows/msvc.yml
   :alt: 构建状态

.. image:: https://img.shields.io/github/v/release/TuPig/TuPigVNC
   :target: https://github.com/TuPig/TuPigVNC/releases
   :alt: 最新版本

.. image:: https://img.shields.io/github/license/TuPig/TuPigVNC
   :target: https://github.com/TuPig/TuPigVNC/blob/main/LICENCE.TXT
   :alt: 许可证


简介
====

TuPigVNC 是 TigerVNC 的中文品牌化版本，基于 TigerVNC 1.16 代码库进行现代化改造，
采用 C++ 原生核心和 C# WPF 界面。Windows x64 版本以安装程序分发，安装后的
应用包含原生核心、托管程序集及自包含 .NET 运行时。项目主页：
https://github.com/TuPig/TuPigVNC 。


特性
====

- **原生核心与 WPF 界面**：C++ 实现协议核心，C# 实现 Windows 桌面界面。
- **完整中文本地化**：931 条界面字符串、全部文档与 man 手册页翻译为简体中文。
- **自更新功能**：检查 GitHub Releases、自动下载、SHA-256 校验、静默安装并自动重启。
- **自包含发布**：安装包携带应用所需的 .NET 运行时和 DLL，无需目标机预装 .NET。
- **品牌图标**：基于品牌原图生成全套应用图标（PNG 16~512、ICO、ICNS、SVG）。
- **界面图标**：采用 Lucide 图标集（ISC 许可），菜单项带图标。
- **Apple 简约风主题**：现代圆角与柔和配色方案。
- **编译优化**：启用 LTO 链接时代码生成，可选 AVX2 指令集。
- **现代构建**：CMake 3.21 与 C++20，目录结构遵循 Modern CMake 布局。
- **工程化保障**：GitHub Actions 自动构建与发版、CodeQL 安全扫描、Dependabot 依赖更新。


快速开始
========

Windows 用户可以直接从 `GitHub Releases <https://github.com/TuPig/TuPigVNC/releases>`_
下载最新的 ``TuPigVNC_x64.exe`` 安装包，双击后按向导完成安装。

安装完成后，通过开始菜单启动 TuPigVNC 查看器，填写服务器地址即可连接远程桌面。
如需更新，使用「检查更新」菜单：程序会访问 GitHub Releases 获取最新版本，下载后
进行 SHA-256 校验，校验通过则静默安装并自动重启。


从源码构建
==========

Windows x64 构建：先安装 Visual Studio C++ 工具链和 Windows SDK，
再在仓库根目录执行 ``build.cmd``；其余部分工具与依赖随仓库分发，
加 ``-Installer`` 同时产出安装包。完整说明（前置条件、上游 CMake 配方、
Unix 构建参考）见 `BUILDING.txt <BUILDING.txt>`_ 。


组件
====

本仓库聚焦 **Windows x64 客户端**：原生核心（C++20，RFB 协议与输入注入）
+ WPF 前端（.NET 11）。

本项目发布 Windows 安装包，包含客户端及 Windows 被控端组件；组件清单如下
（上游 TigerVNC 的 Unix 服务端已于 2026-12-24 整块移除，见下方说明）：

.. list-table::
   :header-rows: 1
   :widths: 20 80

   * - 组件
     - 用途
   * - ``vncviewer``
     - 上游 TigerVNC 的 FLTK 查看器，2026-12-11 已移除。
       本项目的查看器就是上面的 ``TuPigVNC``（WPF 重写）。
   * - ``TuPigVNC``
     - 本项目的 Windows 客户端（WPF 前端），随安装包发布。
   * - ``winvnc`` / ``TuPigVNCServer.exe``
     - Windows 被控端（VNC 服务器），**强制安装**在主安装包里。
   * - ``vncconfig``
     - 被控端配置程序（端口/安全类型/密码/钩子），同样装在主安装包里，
       开始菜单入口叫「被控端设置」。
   * - ``Xvnc`` / ``x0vncserver`` / ``w0vncserver`` / ``vncpasswd``
     - 上游 TigerVNC 的 Unix 服务端组件，**已于 2026-12-24 整块移除**：
       上游早已停更，本项目与它也早已天差地别，留着只会让人误以为
       这里支持 Unix 服务端发布。


文档
====

- `BUILDING.txt <BUILDING.txt>`_ ：各平台构建指南。
- `README.md <README.md>`_ ：文档索引与技术报告清单。
- `CONTRIBUTING.md <../.github/CONTRIBUTING.md>`_ ：贡献流程与代码规范。
- `SECURITY.md <../.github/SECURITY.md>`_ ：安全策略与漏洞报告方式。
- `CHANGELOG.md <CHANGELOG.md>`_ ：版本变更记录。


贡献
====

参与开发前，先搜索已有 issue 以避免重复。提交代码的流程如下：

1. Fork 本仓库。
2. 从 ``main`` 创建特性分支，例如 ``git checkout -b feat/your-feature``。
3. 按 ``.github/CONTRIBUTING.md`` 的代码规范编写代码。
4. 提交 Pull Request。

提交信息使用中文，格式为 ``type: 简短说明``，类型包括 ``feat``、``fix``、``docs``、
``refactor``、``perf``、``test``、``build``、``ci``、``chore`` 等。

如果发现安全漏洞，**不要**通过公开 issue 报告，请按 `SECURITY.md <../.github/SECURITY.md>`_
的说明私下提交。


许可证
======

TuPigVNC 依据 GNU 通用公共许可证第 3 版（GPL-3.0）发布，完整条款见
`LICENCE.TXT <../LICENCE.TXT>`_ 。提交代码即表示同意以同一许可证发布你的贡献。


致谢
====

TuPigVNC 基于 TigerVNC 项目，并继承其上游代码与贡献者成果。以下版权清单并不完整，
且通常未及时更新::

        Copyright (C) 1999 AT&T Laboratories Cambridge
        Copyright (C) 2002-2005 RealVNC Ltd.
        Copyright (C) 2000-2006 TightVNC Group
        Copyright (C) 2005-2006 Martin Koegler
        Copyright (C) 2005-2006 Sun Microsystems, Inc.
        Copyright (C) 2006 OCCAM Financial Technology
        Copyright (C) 2000-2008 Constantin Kaplinsky
        Copyright (C) 2004-2017 Peter Astrand for Cendio AB
        Copyright (C) 2010 Antoine Martin
        Copyright (C) 2010 m-privacy GmbH
        Copyright (C) 2009-2011 D. R. Commander
        Copyright (C) 2009-2011 Pierre Ossman for Cendio AB
        Copyright (C) 2004, 2009-2011 Red Hat, Inc.
        Copyright (C) 2009-2026 TuPigVNC team
        All Rights Reserved.

本软件依据自由软件基金会发布的 GNU 通用公共许可证分发。有关本软件的许可条件，
请参阅 `LICENCE.TXT <../LICENCE.TXT>`_ 文件。TuPigVNC 还包含来自其他来源的代码，
其许可条件详见各源文件中的说明。
