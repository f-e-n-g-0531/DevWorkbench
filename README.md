# DevWorkbench

DevWorkbench 是面向 Windows 的工程工作台，用于在同一个工作区中管理多个 Git 和 SVN 仓库。你可以查看和处理变更、比较历史版本、整理发布报告，也可以按需使用 AI 代码审查。

[下载正式版](https://github.com/f-e-n-g-0531/DevWorkbench/releases/latest) · [预览版与历史版本](https://github.com/f-e-n-g-0531/DevWorkbench/releases) · [桌面使用指南](docs/desktop.md)

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/changes-light.png">
  <img src="docs/images/changes-dark.png" alt="DevWorkbench 示例工作区，左侧显示仓库和文件变更，右侧显示代码差异">
</picture>

## 主要功能

- 在一个工作区中扫描和切换多个 Git、SVN 仓库
- 查看工作区变更、提交历史、分支、标签和修订记录
- 逐行或按差异块暂存 Git 变更，并导出补丁
- 比较文本、图片、DDS、文档和压缩包等文件
- 选择两个版本采集差异证据，生成 Markdown 发布报告和 QA 测试建议
- 对文件、文件夹或提交记录发起 AI 代码审查
- 保存工作区、窗口布局、认证和报告设置

## 系统要求

- Windows x64 或 x86
- 与程序架构匹配的 [.NET Desktop Runtime 8.0 或更高版本](https://dotnet.microsoft.com/download/dotnet)
- 使用 Git 功能时安装 [Git for Windows](https://git-scm.com/downloads/win)
- 使用 SVN 功能时安装 [Subversion 命令行工具](https://subversion.apache.org/packages.html#windows)

程序使用框架依赖部署。未安装 8.0 时，程序会自动使用已安装的更高主版本。新安装时建议选择仍在安全支持期内的版本。Git 和 SVN 是可选依赖，只在使用对应仓库时需要安装。

## 安装和首次使用

1. 从发行页下载与系统架构匹配的 ZIP。64 位系统通常选择文件名以 `win-x64.zip` 结尾的包，32 位系统选择 `win-x86.zip`。
2. 将 ZIP 完整解压到可写目录，并保留 `host/` 子目录。
3. 启动 `DevWorkbench.exe`，选择「工作区 → 打开工作区…」。
4. 选择仓库目录或包含多个仓库的父目录。默认扫描根目录和一级子目录，深层仓库可在「设置 → 仓库扫描深度…」中调整。

## 常用操作

| 目标 | 操作入口 |
| --- | --- |
| 提交改动 | 在「版本变更」选择仓库。Git 先暂存需要提交的内容，SVN 选择提交路径。 |
| 追溯修改 | 在「全部提交」按说明、作者、Git 哈希或 SVN 修订号搜索并比较版本。 |
| 整理发布报告 | 在「代码报告」选择项目、A 基线和 B 目标，采集差异后导出 Markdown 或生成报告。 |
| 审查代码 | 在「版本变更」中右击文件、文件夹或提交记录，选择「AI 代码审查」。 |
| 检查更新 | 在「工程台 → 检查更新…」选择 Release 或 Preview。 |

完整操作说明见[桌面使用指南](docs/desktop.md)。

## AI 与数据安全

查看差异、提交代码和采集差异证据都不需要配置 AI。使用 AI 功能前，在「设置 → AI 配置…」选择服务、协议和模型。确认发送后，所选范围内的源码差异、注释和文件信息可能会传给该服务。

工作区的 `.devworkbench/` 目录可能包含源码、差异证据和报告。提交或分享工作区前，请检查其中的内容。认证信息和 AI 配置使用当前 Windows 用户的 DPAPI 加密保存。

## 文档导航

### 普通用户

- [Windows 桌面使用指南](docs/desktop.md) 介绍工作区、版本控制、差异、报告、AI 审查、数据位置和更新。

### 扩展开发者

- [本地宿主 API](docs/task-host.md) 介绍宿主连接、工作区身份、任务、证据和差异快照。

### 项目贡献者和维护者

- [项目代码规范](docs/coding-standards.md) 统一功能开发、重构和代码审查中的模块划分、文件拆分与依赖管理标准。
- [代码结构](docs/architecture.md) 说明工程边界、模块职责和数据流。
- [Windows 构建、验证与发布](docs/build-and-release.md) 说明本地构建、验收、CI 和发布流程。

## 许可证

Copyright (c) 2026 f-e-n-g-0531

本项目采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`）。第三方组件的许可条款见[第三方声明](THIRD-PARTY-NOTICES.md)。已发布程序的授权以对应版本随附的许可证为准。
