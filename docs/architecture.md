# WPF v0.2.11 代码结构

[返回首页](../README.md) · [桌面使用指南](desktop.md) · [构建与发布](build-and-release.md) · [宿主 API](task-host.md)

本文记录 WPF `v0.2.11`（`daca3d8`）的项目与依赖。当前 Tauri 入口及进程内任务结构见 [Tauri 架构](tauri-architecture.md)。

桌面端由 WPF 负责交互，Git 和 SVN 命令在桌面进程内发起。工作区身份、任务队列和快照存储由独立 Host 管理。

## 分层和依赖方向

工程依赖从底层契约逐步流向桌面界面。`Core` 不依赖其他项目，`Client` 只依赖 `Core`，`TaskHost` 只依赖 `Core`，桌面端组合客户端、存储和版本控制模块。跨层通信通过契约和客户端 API 完成，界面不直接访问宿主的 SQLite 或文件目录。

## 工程依赖

| 工程 | 职责 |
| --- | --- |
| [DevWorkbench.Core](../src/DevWorkbench.Core/) | 工作区与快照契约、Windows 路径处理、命名管道协议。操作名集中在 `Wire.Operation`。 |
| [DevWorkbench.Client](../src/DevWorkbench.Client/) | `TaskHostClient` 提供工作区、任务和快照 API，`TaskHostTransport` 集中处理命名管道、协议编解码、文件流和宿主进程校验。 |
| [DevWorkbench.TaskHost](../src/DevWorkbench.TaskHost/) | `HostApplication` 只负责参数和进程级错误边界，`HostRuntime` 组合工作区服务、SQLite 存储、文件存储、队列和管道服务器，并统一管理它们的生命周期。 |
| [DevWorkbench.Desktop](../src/DevWorkbench.Desktop/) | 在 `DesktopSession` 建立桌面服务，主窗口把各模块所需的依赖传给它们。 |

## 桌面端

| 目录 | 维护入口 |
| --- | --- |
| [Shell](../src/DevWorkbench.Desktop/Shell/) | 主窗口、工作区切换、窗口位置、设置及打开方式。 |
| [VersionControl](../src/DevWorkbench.Desktop/VersionControl/) | Git / SVN 命令执行在 `RepositoryCommand`，读取与写入操作在 `VcsReader` 各功能文件。View 处理交互，Diff 处理差异展示，Dialogs 放置弹窗。 |
| [Reports](../src/DevWorkbench.Desktop/Reports/) | `ReportWorkspace` 读取工作区配置并恢复报告，`WorkspaceCodeReports` 管理报告存储，`CodeReportAi` 负责报告生成与合并。 |
| [AI](../src/DevWorkbench.Desktop/AI/) | `AiServiceClient` 处理服务请求和认证，`AiProtocolResponse` 提取响应正文。审查和报告分别解释正文。 |
| [Storage](../src/DevWorkbench.Desktop/Storage/) | 桌面偏好、仓库偏好、认证、AI 设置和操作日志。敏感信息用当前 Windows 用户的 DPAPI 加密，文件使用同目录临时文件替换。 |
| [Themes](../src/DevWorkbench.Desktop/Themes/) 和 [Controls](../src/DevWorkbench.Desktop/Controls/) | 深浅主题的画刷通过动态资源切换。公共样式由 `DarkWorkbench.xaml` 合并，控件及通用对话框在 Controls。 |
| [Updates](../src/DevWorkbench.Desktop/Updates/) | 更新渠道、版本检测、安装和重启。 |

## 变更列表和异步读取

工作区状态变化时，后台构建 `ChangeTree`。折叠和筛选只重新生成可见行。目录操作从原始快照取得完整范围，区分暂存区和工作区，写入前仍由具体操作校验仓库状态。

每个可独立切换的视图持有自己的 `RepositoryRead`。后一次读取取消前一次，过期结果不会替换当前内容。写入、AI 请求和长时间报告生成各自管理生命周期。

## 从差异到报告

1. [ReportWorkspace](../src/DevWorkbench.Desktop/Reports/ReportWorkspace.cs) 根据当前工作区的扫描深度查找仓库，加载项目选择、A/B 版本和排除规则。
2. [WorkspaceCodeReports](../src/DevWorkbench.Desktop/Reports/WorkspaceCodeReports.cs) 校验输入范围和已保存内容。可复用时恢复上次的差异证据，避免重复采集。
3. 用户确认发送后，[AiServiceClient](../src/DevWorkbench.Desktop/AI/AiServiceClient.cs) 调用所选服务，[CodeReportAi](../src/DevWorkbench.Desktop/Reports/CodeReportAi.cs) 校验响应并按模块合并结果。报告保存在工作区，具体路径见[桌面使用指南](desktop.md#数据位置与更新)。
