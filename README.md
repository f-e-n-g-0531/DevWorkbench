# DevWorkbench · 工程台

在 Windows 上管理同一工作区的多个 Git 和 SVN 仓库。你可以逐行检查并提交改动，也可以为每个仓库选定两个版本，把这次发布的改动和 QA 测试建议汇总成一份 Markdown 报告。

[下载正式版](https://github.com/f-e-n-g-0531/DevWorkbench/releases/latest) · [查看预览版和历史版本](https://github.com/f-e-n-g-0531/DevWorkbench/releases) · [桌面使用指南](docs/desktop.md) · [从源码构建](docs/build-and-release.md)

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/changes-light.png">
  <img src="docs/images/changes-dark.png" alt="DevWorkbench 示例工作区，左侧为仓库分支和变更文件，右侧并排显示修改前后的代码">
</picture>

## 第一次打开工作区

1. 从发行页的 **Assets** 下载程序 ZIP。64 位 Windows 通常选文件名以 `win-x64.zip` 结尾的包，32 位选 `win-x86.zip`。安装与程序架构相同的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
2. 按需安装 [Git for Windows](https://git-scm.com/downloads/win) 或 [Subversion 命令行工具](https://subversion.apache.org/packages.html#windows)。在终端运行 `git --version` 或 `svn --version --quiet` 确认命令可用。
3. 完整解压到可写目录，保留 `host/` 子目录。启动 `DevWorkbench.exe`，选择左上角的「工作区 → 打开工作区…」。
4. 选择仓库目录或多个仓库的父目录。默认扫描根目录和一级子目录。仓库更深时，在「设置」调整当前工作区的扫描深度。

## 日常使用

| 目标 | 操作 |
| --- | --- |
| 提交改动 | 在「版本变更」选择仓库。Git 双击文件即可暂存或取消暂存，提交时包含整个暂存区。SVN 按选中的路径提交。 |
| 追溯一次修改 | 在「全部提交」按说明、作者、Git 哈希或 SVN 修订号查找。可比较两个版本、复制多行差异，也可对照图片和 DDS 资源。 |
| 整理发布报告 | 在「代码报告」勾选项目，分别选择 A 基线、B 目标并采集差异。可直接导出差异证据，也可生成按模块合并的改动和 QA 测试建议。 |
| 审查代码 | 在「版本变更」右击文件、文件夹或提交，选择「AI 代码审查」。在同名工作页查看问题、影响和修复建议。 |

**AI 与数据**　查看差异、提交代码和采集差异证据都无需配置 AI。使用 AI 功能时，在「设置 → AI 配置…」选择服务和模型。确认发送后，所选范围内的源码差异和文件信息会传给该服务。工作区的 `.devworkbench/` 目录也可能含有源码，分享前请检查其内容。

**应用更新**　在「工程台 → 检查更新…」选择 Release 或 Preview。应用下载并校验匹配当前架构的更新包后，点击「重启并更新」。

## 更多文档

- [桌面使用指南](docs/desktop.md)涵盖认证、快捷键、目录操作范围、报告历史和数据位置。
- [代码结构](docs/architecture.md)说明模块职责、依赖与数据流。
- [Windows 构建与发布](docs/build-and-release.md)介绍本地构建、测试以及 GitHub Actions 双渠道发布。
- [宿主 API](docs/task-host.md)介绍工作区身份、命名管道、任务和快照。

## 许可证

Copyright (c) 2026 f-e-n-g-0531

本项目采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`）。第三方组件的许可条款见[第三方声明](THIRD-PARTY-NOTICES.md)。已发布版本的授权以该版本随附的许可证为准。
