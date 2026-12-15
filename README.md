# DevWorkbench · 工程台

DevWorkbench 是一款 Windows 桌面应用。打开一个工作区，即可在多个 Git 和 SVN 仓库之间切换，查看差异、提交代码、整理版本报告或发起 AI 代码审查。

[下载正式版](https://github.com/f-e-n-g-0531/DevWorkbench/releases/latest) · [全部版本和预览版](https://github.com/f-e-n-g-0531/DevWorkbench/releases) · [使用指南](docs/desktop.md) · [从源码构建](docs/build-and-release.md)

## 开始使用

1. 下载与 Windows 架构匹配的 ZIP。64 位通常选 `win-x64`，32 位选 `win-x86`。安装与压缩包架构相同的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
2. 按仓库类型安装 Git 或 Subversion 命令行工具，确保能在终端运行 `git --version` 或 `svn --version --quiet`。
3. 将 ZIP 完整解压到可写目录，保留 `host/` 子目录，运行 `DevWorkbench.exe`。
4. 在左上角选择「工作区 → 打开工作区…」。可以直接打开仓库，也可以打开包含多个仓库的父目录。默认扫描根目录和一级子目录。

## 三个工作页

| 要做的事 | 操作入口 |
| --- | --- |
| 查看改动、比较版本或提交 | 在「版本变更」选择仓库，切换「工作区变更」和「全部提交」。Git 提交暂存区内容，SVN 提交选中的路径。 |
| 汇总一次发布的变化 | 在「代码报告」勾选项目，选择基线和目标版本，点击「采集差异」。可直接导出 Markdown，也可生成 AI 报告，查看比较范围和按模块汇总的改动及 QA 测试内容。 |
| 审查代码 | 在「版本变更」右击文件或提交，选择「AI 代码审查」。审查结果和排除规则位于同名工作页。 |

**数据发送**　浏览本地差异和采集报告无需 AI 服务。使用 AI 功能前，在「设置 → AI 配置…」选择服务和默认模型。确认发送后，所选范围内的差异正文和相关文件信息会传给配置的服务。两个工作页的排除规则分别保存在当前工作区。

**更新**　在「工程台 → 检查更新…」选择 Release 或 Preview。下载并校验完成后，点击「重启并更新」。

## 文档

- [桌面使用指南](docs/desktop.md)涵盖工作区、认证、差异、代码报告、AI 审查和本地数据。
- [构建、验证与发布](docs/build-and-release.md)说明 Windows 构建环境、版本标签及 GitHub Actions 流程。
- [任务宿主接入](docs/task-host.md)介绍本地通信、工作区身份、任务生命周期和差异快照。

## 许可证

Copyright (c) 2026 f-e-n-g-0531

本项目采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`）。第三方组件保留各自的许可证，详见[第三方声明](THIRD-PARTY-NOTICES.md)。已发布版本的授权以该版本随附的许可证为准。
