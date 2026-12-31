# DevWorkbench

DevWorkbench 是用于管理多个 Git 和 SVN 仓库的桌面工作台。当前开发入口使用 Tauri 2、React/TypeScript 和 Rust/SQLite，面向 Windows、macOS 和 Linux。可打开多个仓库、查看与提交变更、比较历史版本、采集差异证据，并在核对发送范围后使用 AI 审查和报告。

迁移对齐以 WPF `v0.2.11` 标签的实际代码为准。当前 Tauri 已实现主要的仓库日常操作、差异比较和 AI 流程，部分 Git、SVN、预览与旧宿主功能仍有缺口。逐项状态见[源码对齐表](docs/tauri-migration.md)。

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/changes-light.png">
  <img src="docs/images/changes-dark.png" alt="旧版 WPF 示例工作区，左侧显示仓库和文件变更，右侧显示代码差异">
</picture>

上图为旧版 Windows WPF 界面。

## 在本地启动 Tauri

安装 Node.js、根 `package.json` 指定的 pnpm、Rust，以及当前系统的 Tauri 2 构建依赖。使用 Git 或 SVN 时，将对应程序放入桌面进程的 `PATH`。Windows 使用 MSVC 和 WebView2，macOS 使用 Xcode 命令行工具，Linux 使用 WebKitGTK 4.1 等系统开发库。

```sh
pnpm install --frozen-lockfile
pnpm tauri dev
```

打开「工作区 → 打开工作区」选择仓库目录或共用父目录。安装包构建、平台依赖及发行验证见[构建与发行](docs/build-and-release.md)。

## 文档

- Tauri 日常操作、数据目录、旧数据导入与更新。[Tauri 使用指南](docs/tauri-desktop.md)
- Tauri 应用结构、进程内任务队列与 IPC。[Tauri 架构](docs/tauri-architecture.md)
- WPF `v0.2.11` 功能覆盖、行为差异及验证范围。[源码对齐表](docs/tauri-migration.md)
- Tauri 构建、包格式、更新渠道与 WPF 维护。[构建与发行](docs/build-and-release.md)
- WPF `v0.2.11` 界面、工程结构与命名管道 API。[WPF 使用指南](docs/desktop.md) · [WPF 架构](docs/architecture.md) · [WPF 宿主 API](docs/task-host.md)
- 既有发行版本见 [GitHub Releases](https://github.com/f-e-n-g-0531/DevWorkbench/releases)。

## 许可证

Copyright (c) 2026 f-e-n-g-0531

本项目采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`）。第三方组件的许可条款见[第三方声明](THIRD-PARTY-NOTICES.md)。已发布程序的授权以对应版本随附的许可证为准。
