# DevWorkbench

DevWorkbench 是用于管理多个 Git 和 SVN 仓库的桌面工作台。当前开发入口使用 Tauri 2、React/TypeScript 和 Rust/SQLite，面向 Windows、macOS 和 Linux。可打开多个仓库、查看与提交变更、比较历史版本、采集差异证据，并在核对发送范围后使用 AI 审查和报告。

[开发版桌面指南](docs/tauri-desktop.md) · [迁移验收表](docs/tauri-migration.md) · [既有正式版](https://github.com/f-e-n-g-0531/DevWorkbench/releases/latest)

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/changes-light.png">
  <img src="docs/images/changes-dark.png" alt="DevWorkbench 示例工作区，左侧显示仓库和文件变更，右侧显示代码差异">
</picture>

## 构建开发版

安装 Node.js、根 `package.json` 指定的 pnpm、Rust，以及当前系统的 Tauri 2 构建依赖。使用 Git 或 SVN 时，将对应程序放入桌面进程的 `PATH`。Windows 使用 MSVC 和 WebView2，macOS 使用 Xcode 命令行工具，Linux 使用 WebKitGTK 4.1 等系统开发库。

```sh
pnpm install --frozen-lockfile
pnpm typecheck
pnpm test
pnpm build
cargo check --locked --manifest-path src-tauri/Cargo.toml
cargo test --locked --manifest-path src-tauri/Cargo.toml
pnpm tauri build --no-bundle --ci --no-sign -- --locked
```

`pnpm tauri dev` 启动本地开发窗口。Release 构建不启动窗口。开发用字面版本为 `0.2.11`，发布版本需另行决定。Windows 无安装包构建已验证，安装包和 macOS/Linux 实测见验收表。

## 开发版使用

- 选择「工作区 → 打开工作区」，再选择仓库目录或共用父目录。扫描深度按工作区设置。
- 在「版本变更」选文件查看差异。Git 写入需要确认待暂存、取消暂存或待提交文件，SVN 写入沿用所选路径。
- 在「全部提交」选两个版本比较，在「本地任务与证据」读取已校验的差异证据。
- 在「工程台 → AI 审查与报告」配置服务，逐次核对接收方、模型和正文后确认发送。服务 Token 存于系统凭据库。
- 用 `--data-root <绝对路径>` 隔离测试数据。设置支持显式导入旧版工作区记录及同一 Windows 用户的活动 AI 配置。

## 文档

- Tauri 的工作区、IPC、宿主兼容性和平台边界。[应用架构](docs/tauri-architecture.md)
- 最新迁移状态、Windows 实测和功能缺口。[迁移验收表](docs/tauri-migration.md)
- 已发布 WPF 版的界面和外部命名管道 API。[旧桌面指南](docs/desktop.md) · [旧宿主协议](docs/task-host.md)

## 许可证

Copyright (c) 2026 f-e-n-g-0531

本项目采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`）。第三方组件的许可条款见[第三方声明](THIRD-PARTY-NOTICES.md)。已发布程序的授权以对应版本随附的许可证为准。
