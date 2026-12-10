# DevWorkbench

DevWorkbench（工程台）是一个面向 Windows 的开源工程工作台，让版本变更和后续工程模块共用工作区。

## 下载

从 GitHub Releases 下载 Windows x64 ZIP，完整解压后运行 `DevWorkbench.exe`。旧版本的入口为 `DevWorkbench.Desktop.exe`。需要 .NET 10 Desktop Runtime x64。版本变更页通过 PATH 使用 Git 或 Subversion。 [GitHub Releases](https://github.com/f-e-n-g-0531/DevWorkbench/releases) · [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)

## 功能范围

| 功能 | 用途 |
| --- | --- |
| 版本变更 | 浏览 Git 与 SVN 仓库的历史和差异，暂存并提交文件。 |
| 代码审查 | 从选定变更发起审查，查看发现、证据和覆盖情况。 |
| 发布报告 | 汇总一个或多个仓库的版本差异，输出接口影响和 QA 测试范围。 |
| 调试与性能 | 连接 Visual Studio 调试目标，按现场证据逐步排查，使用 ETW 采集和分析性能数据。 |
| 图形诊断 | 打开 RenderDoc 抓帧，检查绘制、像素、资源和着色器证据。 |

## 技术方案

- 使用 WPF、C# 和 .NET 10 LTS 构建独立的 Windows 桌面应用。
- 使用独立的本地任务宿主处理进度、取消和恢复。SQLite 保存任务状态和证据索引，大型差异、回放产物和日志按文件存放。
- 审查和报告共用版本变更生成的同一份证据快照。调试、ETW 采集和 RenderDoc 回放通过隔离的工具进程执行。

左上「工程台」菜单管理工作区和宿主连接，顶部标签切换五个业务模块。代码审查、发布报告、调试与性能及图形诊断的业务处理待接入。桌面会连接或启动随附的独立任务宿主。 [桌面交付](docs/desktop.md) · [任务宿主接入](docs/task-host.md)

## 许可证

[MIT](LICENSE) · [第三方许可声明](THIRD-PARTY-NOTICES.md)
