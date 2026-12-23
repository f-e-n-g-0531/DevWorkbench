# DevWorkbench 代码结构

[返回首页](../README.md) · [项目代码规范](coding-standards.md) · [桌面使用指南](desktop.md) · [构建与发布](build-and-release.md) · [宿主 API](task-host.md)

本文面向项目贡献者和需要扩展本地任务宿主的开发者。普通用户请从[桌面使用指南](desktop.md)开始。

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
| [Shell](../src/DevWorkbench.Desktop/Shell/) | 主窗口管理窗口生命周期和宿主连接。`MainWindow.Workspaces` 处理目录选择、切换、最近记录和激活刷新，`MainWindow.Repositories` 处理仓库菜单、创建仓库与写入反馈。 |
| [VersionControl](../src/DevWorkbench.Desktop/VersionControl/) | `RepositoryCommand` 统一执行 Git / SVN 命令。View 处理交互，Dialogs 放置弹窗，Diff 负责差异解码、过滤、比较与展示。 |
| [Reports](../src/DevWorkbench.Desktop/Reports/) | `ReportWorkspace` 加载工作区配置，`WorkspaceCodeReports` 管理存储与恢复。选版、采集、AI 分批和 Markdown 渲染各有独立入口。 |
| [AI](../src/DevWorkbench.Desktop/AI/) | `AiSettingsDialog` 编辑服务和模型，`AiReviewBatch` 收集审查差异。`AiProtocolRequest` 构造请求、模型列表地址和认证头，`AiServiceClient` 管理 HTTP 通信，`AiProtocolResponse` 提取响应正文，校验并解析模型列表。 |
| [Storage](../src/DevWorkbench.Desktop/Storage/) | 桌面偏好、仓库偏好、认证、AI 设置和操作日志。敏感信息用当前 Windows 用户的 DPAPI 加密，文件使用同目录临时文件替换。 |
| [Themes](../src/DevWorkbench.Desktop/Themes/) 和 [Controls](../src/DevWorkbench.Desktop/Controls/) | 深浅主题的画刷通过动态资源切换。公共样式由 `DarkWorkbench.xaml` 合并，控件及通用对话框在 Controls。 |
| [Updates](../src/DevWorkbench.Desktop/Updates/) | 更新渠道、版本检测、安装和重启。 |

## 版本控制操作

主窗口与版本控制面板负责取用户选择、确认操作、更新状态。仓库操作接收仓库、文件或版本等数据和取消令牌。

| 功能 | 维护入口 |
| --- | --- |
| 初始化、克隆、检出和连接测试 | [RepositorySetup](../src/DevWorkbench.Desktop/VersionControl/RepositorySetup.cs) |
| 发现仓库和读取工作区状态 | [VcsReader](../src/DevWorkbench.Desktop/VersionControl/VcsReader.cs) 读取 Git 和 SVN 状态，供界面及写入前校验使用。 |
| 版本比较和文件历史 | `VcsCompare` 解析比较范围并列出变更。`VcsFileHistory` 查询日志，`VcsHistoryFiles` 读取和恢复修订文件，`GitTree` 提供提交文件树和文件内容。 |
| 预览和导出补丁 | [PatchPreview](../src/DevWorkbench.Desktop/VersionControl/PatchPreview.cs) 构造预览并应用显示选项。[PatchExport](../src/DevWorkbench.Desktop/VersionControl/PatchExport.cs) 将 Git、SVN 补丁流式写入目标流。桌面端通过 `AtomicExport` 替换目标文件。 |
| 文件和目录操作 | `VcsGitFiles`、`VcsSvnFiles` 分别处理两种工具的路径和文件操作。`WorkingFileAccess` 校验本地访问范围和链接，未跟踪文件清理由 `VcsUntrackedFiles` 负责。 |
| 贮藏和切换保护 | [GitStashes](../src/DevWorkbench.Desktop/VersionControl/GitStashes.cs) 管理贮藏、恢复引用和切换时的临时贮藏。应用内的贮藏写操作通过 Git 公共目录的锁协调。外部 Git 客户端不受该锁约束。 |
| 历史、引用、提交详情 | [RepositoryHistory](../src/DevWorkbench.Desktop/VersionControl/RepositoryHistory.cs) 统一解析以 NUL 分隔的 Git 日志。变基计划和报告选版复用解析逻辑。 |
| 暂存、取消暂存和提交 | [RepositoryCommit](../src/DevWorkbench.Desktop/VersionControl/RepositoryCommit.cs) 与放弃改动共用 Git 文件列表处理。 |
| Git 状态与写操作 | `GitRepositoryState` 读取分支、抓取映射和操作状态，`GitBranches` 处理分支删除、重置和标签创建，`GitRemotes` 处理远端操作，`GitRebase` 负责交互式变基。其余菜单动作在 `VcsGitActions.cs`。 |

## 变更列表和异步读取

`VcsView.RepositoryTabs` 维护仓库的发现顺序、排序、选择和后台状态刷新。切换仓库后，版本控制视图按当前工作区或历史视图加载内容。

工作区状态变化时，后台构建 `ChangeTree`。折叠和筛选只重新生成可见行。目录操作从原始快照取得完整范围，区分暂存区和工作区，写入前仍由具体操作校验仓库状态。

每个可独立切换的视图持有自己的 `RepositoryRead`。后一次读取取消前一次，过期结果不会替换当前内容。写入、AI 请求和长时间报告生成各自管理生命周期。

## 从差异到报告

1. [ReportWorkspace](../src/DevWorkbench.Desktop/Reports/ReportWorkspace.cs) 根据当前工作区的扫描深度查找仓库，加载项目选择、A/B 版本和排除规则。
2. [CodeReportVersions](../src/DevWorkbench.Desktop/Reports/CodeReportVersions.cs) 提供分支、标签和分页版本。[CodeReportCollector](../src/DevWorkbench.Desktop/Reports/CodeReportCollector.cs) 采集差异证据。报告与 AI 审查分别保存配置，共用 `DiffFilters`。重命名或复制任一端命中规则时，报告仍列出路径，跳过差异正文。
3. 打开工作区时，[WorkspaceCodeReports](../src/DevWorkbench.Desktop/Reports/WorkspaceCodeReports.cs) 校验输入范围和已保存内容，恢复匹配的差异证据。手动采集始终从仓库读取所选版本的差异，成功后替换当前证据。
4. `ReportBatchPlanner` 按模型容量拆分证据，`CodeReportRun` 跟踪已完成批次，并根据剩余批次生成确认信息。用户确认发送后，[AiServiceClient](../src/DevWorkbench.Desktop/AI/AiServiceClient.cs) 调用所选服务，[CodeReportAi](../src/DevWorkbench.Desktop/Reports/CodeReportAi.cs) 校验响应并按模块合并结果。`ReportMarkdown` 渲染证据与发布报告，`CodeReportEvidenceReader` 读取已保存的证据。报告保存在工作区，具体路径见[桌面使用指南](desktop.md#数据位置与更新)。

## 桌面冒烟测试

[Program](../tests/DevWorkbench.DesktopSmoke/Program.cs) 管理进程、工作区切换和测试顺序。`RepositoryFixture` 建立临时 Git 和 SVN 仓库，`RepositoryScenarios` 验证版本控制和报告流程，`DesktopAutomation` 封装定位窗口、菜单、控件与等待条件。隔离桌面的创建和退出仍由 `IsolatedDesktop` 负责。

默认隔离测试和扩展测试覆盖不同入口。扩展测试依赖菜单和弹窗的可访问性，验收时须分别记录两条路径的运行结果。
