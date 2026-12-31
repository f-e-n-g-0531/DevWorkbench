# Tauri 与 WPF v0.2.11 源码对齐表

[首页](../README.md) · [Tauri 使用指南](tauri-desktop.md) · [WPF v0.2.11 指南](desktop.md) · [构建与发行](build-and-release.md)

对齐基线是 WPF 标签 `v0.2.11` 对应的提交 `daca3d81ebfc327e40d46406b25f1f9f5e4e3468`。当前仓库保留的 `src/`、`tests/`、`DevWorkbench.slnx` 和 `Directory.Build.props` 与该标签一致。Tauri 状态核对到 `b5cf58c9d9fcb9c53e464149666b3bcd6628aad3`，以 React 入口、IPC 注册、Rust 实现和相关用例为证据。Tauri 构建版本字段为 `0.2.11`，WPF 后续标签及其功能超出这次对齐范围。[WPF 标签](https://github.com/f-e-n-g-0531/DevWorkbench/tree/v0.2.11) · [Tauri 前端入口](../web/src/App.tsx) · [Rust 命令注册](../src-tauri/src/lib.rs)

**对齐尚未完成。** 当前工作区已加入 SVN 检出及整修订反向合并、Git 交互式变基及拓扑、合并拉取、附加工作树创建、7z 内容预览和 PDF 逐页正文比较。附加工作树扫描、部分同步模式、扩展工具和 WPF 外部 TaskHost 协议仍有差异。表中「已实现」表示列出的范围有源码入口与实现，「部分」表示行为或输入范围存在差异，「缺失」表示对应入口尚未实现。运行覆盖见[验证记录](#验证记录)。

## DW-01 工作区、设置及认证

[Tauri 工作区](../src-tauri/src/workspace.rs) · [Tauri 导入](../src-tauri/src/migration.rs) · [Git 引用偏好导入](../src-tauri/src/migration/git_references.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-01.1 | 工作区 / 打开、最近、刷新（F5） | select_directory, open_workspace, reopen_workspace, workspace_state | 已实现所列入口。Rust 目录分页和重开、F5、最近记录。缺失目录从菜单隐藏。临时 Git 回归覆盖重启、目录移走后变为缺失及重新选择后保持同一工作区 ID。 |
| DW-01.2 | 快速切换 / 仓库标签、重名、变更点 | workspace_state + 状态摘要 | 部分。仓库标签、多目录层次消歧，快速切换按名称和路径过滤，当前仓库显示未提交变更。未选仓库及远端变更提示待迁移。 |
| DW-01.3 | 设置 / 按工作区扫描深度 0/1/2 | set_scan_depth | 已实现。临时 Git 验证深度 0/1/2、对多个工作区分别保存和重启恢复、重名仓库按父路径消歧，以及不会扫描超深仓库。 |
| DW-01.4 | 设置 / 外观、语言、窗口还原 | preferences, save_preferences + Rust 窗口事件 | 部分。中英、深浅与系统主题，以及窗口尺寸、位置和最大化状态已实现。Rust 用例覆盖正常几何、最大化时保留正常几何及 SQLite 重开读取。多显示器和真实 WebView 跨进程还原待验证。 |
| DW-01.5 | 工程台 / 版本控制日志及打开方式 / 文件管理器、终端、外部 Diff | `operation_log`、`launch_repository_tool` | 部分。仓库根可交给系统文件管理器或终端，Rust 复验当前仓库身份、固定工具并记录结果。Windows 测试确认含空格和符号的路径只作为工作目录传入。桌面启动、外部 Diff 和自定义工具待验或迁移。 |
| DW-01.6 | 设置 / 默认 Git SSH、SVN 认证、当前项目覆盖 | `svn_account`、`save_svn_account` + 受限 SVN CLI | 部分。支持按 HTTPS 源绑定的默认及仓库级 SVN 账号，密码只由系统密钥库和 CLI 标准输入传递。模拟密钥库及受限 loopback CONNECT 测试通过，真实密钥库和 HTTPS 登录未验。Git SSH 待迁移。 |
| DW-01.7 | 旧 Windows JSON/SQLite、工作区 .devworkbench、Windows DPAPI | 设置 → 旧版 v0.2.11 → `import_legacy`，报告副本使用 `workspaceDocuments`，审查/报告 → `legacy_exclusions` | 部分。支持导入工作区、常规偏好、窗口几何、Git 引用偏好及同一 Windows 用户的活动 AI 配置和 SVN 账号。可按工作区归档任务、快照和证据并预览报告正文。旧 Git SSH 与宿主连接只有迁移指引，旧报告选项无完整映射。 |

### 旧数据导入边界

关闭旧桌面和 TaskHost 后复制完整数据根，再从文件夹选择器选择副本。Windows 配置导入拒绝 SQLite WAL、SHM 和回滚日志，只打开新数据根内的私有 SQLite 副本。历史只能附加到原本地卷上重新通过目录身份验证的工作区。已有同一身份的 Tauri 工作区沿用现有 ID 和设置。移动、缺失、远程或身份不符的工作区计入跳过。macOS/Linux 若检测到旧 SQLite，返回在原 Windows 卷验证或分开导入报告副本的指引。

| 数据 | 当前行为 |
| --- | --- |
| 窗口布局 | 验证旧 WPF 的位置、尺寸和最大化状态。按主屏缩放转换成 Tauri 像素，沿用 Tauri 的屏幕可见性检查。旧显示器标识和相对偏移不迁移。首次写入后尝试应用到当前窗口，已有 Tauri 窗口设置优先。 |
| 报告 | `workspaceDocuments` 接收当前工作区 ID 及包含 `.devworkbench/code-reports/` 的副本。按 `current.json` 校验当前证据和报告，归档符合旧命名规则的历史 Markdown。Windows 配置导入也处理配置根内按工作区 GUID 保存的历史报告。旧项目选择、报告范围摘要以及当前 AI 报告状态无对应映射。 |
| 任务、快照和证据 | 归档任务 ID、类别、原状态、进度、时间、顺序及快照关系。可能含凭据的任务输入、错误和消息字段不导入。对所属旧任务的快照和证据核对正文长度及 SHA-256。无任务归属的快照单独计数，共用到多个工作区的快照拒绝导入。旧任务不进入当前队列，旧正文不参加新报告生成。 |
| Git 引用偏好 | 在当前 Git 工作树的设置中单独选择旧数据根副本（`gitReferences`）。按原 Windows 盘符或 UNC 路径匹配 `desktop-branch-history-*` 和 `desktop-reference-expansion-*`，仅支持 ASCII、基本汉字及扩展 A。路径摘要不能区分同路径重建的仓库，不猜测移动后的路径。每个源文件限 256 KiB，拒绝链接和共享 Git 元数据。固定和隐藏各限 4096 条；只映射仍存在且偏离默认状态的引用树展开项，不导入运行期筛选、贮藏和子模块节点。三个设置组在同一 SQLite 事务中新增，已有键（含空列表）整组保留，提交前复核源目录和仓库身份。按组报告新增和跳过数。Windows Rust 夹具验证路径匹配和保留既有设置，Linux x64 模拟 IPC 验证导入流程。 |
| Git SSH | `gitSsh` 检查所选 Git 工作树的旧覆盖值，缺省时检查旧默认值。DPAPI 需要原 Windows 用户。当前没有可安全启用旧 SSH 配置的消费入口，因此返回在 OpenSSH 配置或重新签发的操作指引。密钥引用不回传、不落库、不访问所指文件，也不执行 Git/SSH。 |
| 连接 | `hostConnection` 返回使用 Tauri 自有 `--data-root` 并本地打开工作区的指引。旧 Windows 命名管道由原用户及配置目录身份派生。 |

归档位于新数据根的 `tauri.sqlite3` 的 `legacy_artifact` 表。可在应用关闭后用 SQLite 只读检查 `workspace`、`kind`、`item`、`metadata`、`sha256`、`body` 列。归档正文可能含源码，迁移命令只返回计数。重复导入相同内容时计入 `skippedArtifacts`。同一归档键已保存不同内容时回滚本次导入。路径读取拒绝链接目录、符号链接和硬链接文件，每个 SQLite 或正文文件最多 32 MiB，每次最多归档 1000 项、总大小 128 MiB。

打开工作区后，从「设置 → 旧版 v0.2.11 → 导入旧报告副本」核对目标工作区，再确认导入。通过「查看旧版归档」按工作区分页（`legacy_archive`，每页 50 条）查看类型、名称或 ID、字节数和 SHA-256。点击文档才调用 `legacy_report`，按工作区、文档名和摘要查找，重新校验完整正文后只显示前 512 KiB 以内的 UTF-8 纯文本。任务、快照和独立证据不展示正文或元数据，不会自动重放或发送给 AI。

Windows 的无头迁移测试使用临时目录、SQLite 和合成的同用户 DPAPI 数据，验证目录身份、源字节不变、重复导入、正文篡改与硬链接拒绝、事务回滚、布局持久化、归档分页、跨工作区隔离、UTF-8 截断及 Git SSH 错误边界。多屏几何应用和 macOS/Linux 真机尚未验收。

## DW-02 任务宿主

[WPF 管道](../src/DevWorkbench.TaskHost/LocalPipe.cs) · [WPF 宿主](../src/DevWorkbench.TaskHost/HostServer.cs) · [Tauri 采集队列](../src-tauri/src/tasks.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-02.1 | 连接、最近 20 项、重开及目录身份 | 进程内 workspace_state + 平台目录标识 | 部分。平台目录标识、最近和本地 SQLite；旧 Windows 连接标识由用户和数据目录派生，迁移入口返回改用独立数据根的指引；独立宿主待实现。 |
| DW-02.2 | 任务提交、取消、查询及幂等、FIFO | `submit_capture`、`cancel_capture`、`list_tasks` | 部分。比较任务 FIFO、取消、同 ID 幂等及工作区内倒序分页。SQLite 回归验证超过 50 条、插入新任务后旧页保持范围和跨工作区游标被拒绝。旧宿主任务历史可在设置中按工作区只读浏览标识和摘要，不加入新队列。通用注册及外部 API 待迁移。 |
| DW-02.3 | 不可变快照、长度/SHA-256、证据读写 | 比较快照与证据入库、`read_capture_snapshot`、`read_evidence` | 部分。快照固定工作区与仓库身份、比较版本和路径。执行和读取校验快照及证据的长度和 SHA-256。临时 Git 采集回归覆盖可见范围、损坏拒绝、切换工作区时隔离及重开后复查。有任务归属的旧快照和证据可校验后归档。原有外部快照流和独立证据 API 待迁移。 |
| DW-02.4 | 崩溃恢复、进程锁、--data-root、旧 Windows 命名管道 | Rust 初始化、兼容文档 | 部分。支持绝对路径数据根、独占锁、SQLite 与窗口数据隔离、启动恢复。真实 WebView 跨实例数据隔离和权限拒绝需单机验证。旧命名管道及独立宿主接口缺失。 |

## DW-03 Git

[WPF Git 操作](../src/DevWorkbench.Desktop/VersionControl/VcsGitActions.cs) · [WPF 变基](../src/DevWorkbench.Desktop/VersionControl/VcsRebase.cs) · [WPF 提交图](../src/DevWorkbench.Desktop/VersionControl/View/CommitGraph.cs) · [Tauri 仓库面板](../web/src/RepositoryPanel.tsx) · [Tauri Git 同步](../src-tauri/src/git_sync.rs) · [Tauri 仓库写入](../src-tauri/src/repository.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-03.1 | 克隆、初始化 Git | [创建实现](../src-tauri/src/git_creation.rs)、`select_git_clone_source`、`prepare_git_creation`、`execute_git_creation` | 部分。支持初始化选定空目录、通过无凭据 HTTPS 或单独选定的标准本地 bare 来源克隆到新建直接子目录。工作区为空时也可操作。确认有效 120 秒且只可使用一次。成功后打开仓库并读取状态，执行失败及超时记入版本控制日志。范围与验证见下文。 |
| DW-03.2 | 工作区状态、忽略项、工作树、跟踪关系 | `repository_status`、`repository_ignored_paths`、`git_remote_status`、[Git 工作树读写](../src-tauri/src/git_worktrees.rs) | 部分。已提供状态、只读忽略项、上游状态及工作树登记。可从本地或远端分支创建附加工作树。WPF 扫描接受 `.git` 文件，Tauri 仍要求 `.git` 目录。 |
| DW-03.3 | 待暂存、已暂存、分组树、双击、选中路径批量 | repository_status, prepare_write, execute_write | 部分。路径分组、Git 暂存/取消暂存，写入前绑定路径、工作树内容和索引。临时 Git 验证过期选择、单次使用和未选路径。 |
| DW-03.4 | 暂存全部、仅受控、取消全部、停止跟踪、撤销和删除 | 工作区批量菜单 + `prepare_write`、`execute_write` | 部分。暂存全部、仅受控、取消全部、选中工作文件还原和停止跟踪。临时 Git 验证用暂存区还原、停止跟踪后原文件保留、重新暂存恢复跟踪，以及过期批准和已暂存路径保护。永久删除待迁移。 |
| DW-03.5 | 提交暂存区、修订上次提交 | 提交准备及版本确认 | 已实现。临时 Git 验证全暂存区提交、修订确实替换提交 ID 并更新消息。 |
| DW-03.6 | 按行、按块暂存/取消/撤销、另存各类补丁 | 差异行/块选择 + `prepare_write`、`execute_write`、`save_export` | 部分。按行/块暂存、取消暂存及还原工作区，确认显示补丁。两块 Git 夹具验证跨块选行、索引与工作区互不误写及旧差异拒绝。可另存当前索引/工作区/版本比较补丁。无末尾换行的改动可选择整块；逐行仅支持 UTF-8 的现有普通文件。 |
| DW-03.7 | 历史搜索、分页、版本 A/B、父提交、提交详情与拓扑图 | `repository_history`、`revision_details`、[提交图](../web/src/CommitGraph.tsx) | 部分。支持按提交消息或作者分页搜索，另可筛选已加载记录。每页 100 条，最多 1000 条。全仓库的消息查询也可直达唯一的提交 ID、前缀或标签。支持 A/B 比较、提交详情和父提交选择。Git 历史绘制已加载提交之间的父子关系，显示可见引用标签。搜索筛选时隐藏拓扑。 |
| DW-03.8 | 文件/目录历史、逐行追踪、另存、恢复历史文件 | `repository_history` 带路径范围、`git_file_blame`、`save_export`、`prepare_write` 和 `execute_write` | 部分。可查看文件及分组目录历史、追踪 UTF-8 文件行来源、另存 A/B 原始字节。可恢复已有干净受控文件、重建 HEAD 仍跟踪但工作树未暂存删除的文件，或新建 HEAD 中不存在的文件。批准绑定仓库、HEAD/分支、索引、目标路径和历史内容。新建以原始 blob 字节排他写入，索引和 HEAD 保持原状。链接、冲突及不安全路径会被拒绝，写入失败可能留下部分文件。 |
| DW-03.9 | 获取、拉取（变基或合并，可临时贮藏）、推送 | Git → 检查远端与同步 → `git_remote_status`、`prepare_write`、`execute_write` | 部分。支持检查当前上游、获取指定提交、干净工作树下快进拉取或线性变基拉取，以及仅快进推送。分叉且有唯一共同祖先时可合并拉取，冲突后可继续或中止。批准有效 120 秒且只用一次。拉取至多涉及 256 个普通文件，变基至多重放 256 个本地提交。WPF 的获取全部远端、任意远端与引用选择、autostash、推送标签及强制推送待迁移。真实 HTTPS 连接待验证。 |
| DW-03.10 | 分支切换/新建/跟踪/重命名/删除、筛选/固定 | `git_references`、`repository_history`、`prepare_write`、`execute_write` | 部分。支持干净工作区切换、新建并切换、从本地远端跟踪引用检出、快进、改名、设置上游和删除无上游的已合并分支。可选择 1–64 个分支查看去重后的组合历史，翻页重验引用和提交。固定及隐藏偏好按仓库保存。普通历史沿可见分支、标签及分离 HEAD 遍历，并合入最近 100 条贮藏。单分支、组合分支和路径历史沿用各自范围，另可查看选定贮藏的历史。 |
| DW-03.11 | 远端、标签、分支树、树浏览 | `git_remote_configuration`、`git_references`、`prepare_write`、`execute_write`、`git_tree`、`git_tree_preview` | 部分。支持新增本地远端配置，且可重命名或删除无跟踪依赖的配置。支持轻量/附注标签的创建、删除、固定标签历史、固定提交文件树的预览与导出。引用树按固定、本地、远端和标签分组，按仓库保存展开状态。分支行显示本地计算的上游差异。带依赖的远端配置迁移与远端标签操作缺失。 |
| DW-03.12 | 拣选、撤销提交、重置、交互式变基 | 提交历史 → 交互式变基，`git_rebase_commits`、`prepare_write`、`execute_write` | 部分。支持完整提交 ID 的 cherry-pick、revert、soft/mixed/hard reset。交互式变基可选基线或从根提交开始，支持重排、拣选、改写说明、暂停编辑、合并、仅合并内容和丢弃。审阅绑定完整提交 ID、动作、顺序及受影响路径，最多 256 个提交与 256 个普通文件。WPF 和 Tauri 的交互式范围均要求线性历史。WPF 单提交快捷入口及更多冲突恢复场景仍待核对。 |
| DW-03.13 | 冲突视图、侧选/手工编辑、继续/中止、引用日志恢复 | `repository_status`、`git_head_log`、`git_conflict_preview`、`git_conflict_editor`、`prepare_write`、`execute_write` | 部分。支持三侧预览、选择一侧、UTF-8 或带 BOM 的 UTF-16 手工编辑，以及选择删除侧。可继续或中止受支持的线性变基、单一合并基线的双亲合并，以及符合范围的单提交拣选和反转。HEAD 日志可从固定提交创建恢复分支。WPF 的一般合并入口、从恢复动作直接切换到新分支，以及带 autostash 等其他操作形态仍有缺口。 |
| DW-03.14 | 贮藏指定或者全部、应用/弹出/重命名/删除/补丁 | `git_stashes`、`prepare_write`、`execute_write`、版本比较 | 部分。支持全部或选定文件贮藏、查看最近 100 项及单项历史、比较补丁另存、应用、弹出、重命名和删除。对于有独立暂存内容的条目，弹出要求显式恢复暂存区。比较补丁和打包引用仍有范围限制，见下方说明。 |
| DW-03.15 | 子模块、LFS、Git Flow、签名验证、GitHub 通知 | 无对应 Tauri 入口 | 缺失。WPF 源码提供子模块添加、更新和同步、LFS 操作、Git Flow、签名与签名验证以及 GitHub 通知入口。部分命令还依赖本机工具或账户。 |
| DW-03.16 | 本地/共享忽略、路径复制、外部 Diff | 变更树、修订详情 → 复制路径，`prepare_write` 和 `execute_write` → `gitIgnore`，`git_external_diff` | 部分。所选未跟踪普通文件可确认后加入根 `.gitignore` 或 `.git/info/exclude`，规则按仓库根锚定并转义通配字符，写入前核对所选路径和原规则文件。工作区、暂存区、分组目录和修订文件可复制相对路径或完整路径。勾选行按列表顺序复制该区仍在列表中的全部勾选项（包括筛选隐藏项），未勾选行只复制自身。Git 工作区和暂存区的已选路径可调用仓库配置的 `diff.tool`，调用前校验仓库、路径、变更区和配置。修订详情、SVN 外部 Diff 及目录级菜单仍待迁移。 |

### DW-03.1 Git 创建与克隆范围

- 工作区菜单和空状态提供中英文入口，审阅弹窗沿用应用主题。初始化目标必须为空。克隆仅接受所选父目录下尚不存在的单一名称。准备阶段核实目录身份和输入，不访问 HTTPS 来源。HTTPS 确认固定 URL，服务器当时提供的引用在执行时读取，未固定到预先审阅的提交。
- 本地 bare 来源必须单独通过目录选择器授权。准备时记录目录身份及 Git 配置、HEAD、对象和引用的摘要，执行时核对后从私有副本克隆，Git 仅使用应用生成的 bare 配置。支持标准 SHA-1、普通引用和对象文件。单文件上限 128 MiB，合计上限 512 MiB，最多检查 16,384 个对象和引用目录条目。来源链接、共享文件、alternate、shallow 和带扩展配置的 bare 仓库不支持。
- Git 子命令使用清理后的环境，禁用凭据助手、交互、hooks、重定向、递归子模块及未授权协议。HOME、USERPROFILE、XDG_CONFIG_HOME 等指向每次操作的空目录，NETRC 指向其中不存在的文件，临时文件也留在应用暂存区。Unix 暂存区以 0700 为权限上限创建。只支持 Git 自带的 smart HTTPS 传输，通过无限深度请求拒绝可读取 HTTP alternates 的 dumb HTTP，并拒绝发布浅克隆。文件传输仅指向隔离的本地 bare 副本。
- 创建命令的执行与输出共用 30 秒上限。Unix 在回收 Git 主进程前向其专用进程组终止命令和助手，Windows 在恢复挂起的 Git 进程之前将其加入禁止脱离、句柄关闭即终止的 Job。进程控制建立失败或执行、输出超时均阻止发布。Windows 外层 Job 限制可能导致无法运行创建命令。Unix 进程组覆盖正常继承组的 Git 助手，依赖受控 Git 程序在组内运行，应用被强制终止时无法保证清理。
- 检出完成后及调用原生排他重命名前复核确认期限。发布使用核对过的目录句柄，已有文件或目录均受保护。暂存区与目标需位于同一支持排他重命名的文件系统。最终期限检查与进入系统调用之间仍有调度间隔。最终路径检查后外部进程仍可移动所选目录，句柄可防止写入替换目录，工作区打开前会再次核对身份。
- 旧版的非空目录初始化、向已存在空目录克隆、独立连接测试、SSH 和密钥／凭据处理未迁移。默认检出拒绝链接、子模块、保留或冲突路径。HTTPS 实际连接和桌面浅色／深色冒烟待验证。
- 自动化夹具覆盖本地初始化和克隆、来源与目录身份变化、超时、拒绝重复审批及防止覆盖目标路径。

贮藏文件操作每次最多确认 256 个普通文件。链接、特殊文件、存在冲突的工作树以及占用恢复路径的文件会被拒绝。当已有暂存内容但工作树与 HEAD 完全一致时，Git 的限定路径全量贮藏可能在保存条目后报告空补丁错误。此场景用 Git 原生全量贮藏建立弹出回归夹具。比较补丁沿用基线与贮藏提交工作树之间的差异，未跟踪文件与仅暂存变更的独立补丁仍缺失。弹出与删除最顶部条目要求普通松散引用，打包引用作为顶部或最后一项的删除路径仍缺失。应用和弹出关闭重命名检测来限制更新路径。编辑日志持有 Git 的引用和日志锁，首条删除的两文件更新在可处理的引用写入失败时尝试回滚；进程中断恢复与外部进程并发改动工作文件仍待验证。

### Git 工作树

「Git → 查看工作树」先列出所选主工作树，再按登记路径列出附加工作树。各行展示分支或分离 HEAD 的提交 ID，附加工作树可显示锁定及原因。应用通过目录句柄读取所选仓库的 `.git/HEAD` 与 `.git/worktrees` 登记文件，最多检查 1024 个条目，每个字段上限 4 KiB。登记的路径可能位于当前工作区外或指向已不存在的目录。分支行的提交 ID 和可清理状态尚未显示。

引用面板可将分支检出到选定的空目录。未占用的本地分支使用附加分支模式，已占用的本地分支和远端分支使用分离 HEAD。审批绑定源仓库、引用、提交、模式和目录身份，并在写入前复核。拒绝嵌套仓库和含链接或子模块的检出树。Git 登记成功后的写入失败可能留下部分工作树。共享 Git 元数据的工作树仍无法作为当前操作仓库，主仓库已有附加工作树时，Tauri 的同步和部分引用操作也受限。[WPF 扫描](../src/DevWorkbench.Desktop/VersionControl/VcsReader.cs) · [WPF 工作树入口](../src/DevWorkbench.Desktop/VersionControl/View/VcsView.Git.cs)

## DW-04 SVN

[WPF SVN 写入](../src/DevWorkbench.Desktop/VersionControl/VcsWrite.cs) · [WPF SVN 操作](../src/DevWorkbench.Desktop/VersionControl/SvnOperations.cs) · [Tauri SVN 浏览与反向合并](../src-tauri/src/svn_browser.rs) · [Tauri 整副本更新与切换](../src-tauri/src/svn_working_copy.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-04.1 | 检出、状态树、忽略项、仓库分支显示 | 工作区 → SVN 检出、`repository_status`、`repository_ignored_paths` | 部分。可打开现有目录、查看状态树和仓库相对 URL。检出支持连接测试、锁定数字修订及忽略 externals。目标必须是选定父目录下的新子目录，暂存与目标须支持同卷排他移动。账号认证和保存限 HTTPS，真实服务与系统凭据库待验。 |
| DW-04.2 | 批量加入、选中提交、撤销、标记已解决、删除未跟踪 | `prepare_write`、`execute_write` | 部分。临时 SVN 真实加入、提交、还原及双工作副本冲突后保留手工内容并标记已解决通过，未选文件保留。删除未跟踪待迁移。 |
| DW-04.3 | 查看/分配/移出变更列表、svn:ignore | `svn_changelists`、`svn_path_info`、`prepare_write`、`execute_write` | 已实现所列普通流程。可本地查看与筛选变更列表、分配及移出选中的受控变更文件。支持根目录忽略属性设置、删除与单独提交。详细状态 XML 上限 6 MiB。 |
| DW-04.4 | 历史搜索、修订详情、选中路径历史、版本 A/B | `repository_history`、`revision_details` + 版本比较 | 部分。SVN 历史、文件及变更树目录历史、修订详情及具体修订 Diff。临时 SVN 验证字面目录、拒绝越界、文件路径日志与修订变更文件。 |
| DW-04.5 | 检查远端、更新整个工作副本或所选路径 | `svn_remote_status`、`prepare_write`、`execute_write` | 部分。可查看待更新路径与本地修改标记，更新 1–16 个干净受控文件，或将整个工作副本更新至较新的固定数字修订。整副本批准列出修订、URL 和受影响路径，具有与切换相同的前置条件。 |
| DW-04.6 | 浏览仓库目录、筛选、URL、文件另存、切换分支 | `svn_list`、`svn_file_preview`、`save_export`、`prepare_write`、`execute_write` | 部分。可在固定修订浏览目录、查看 URL、筛选、预览及另存文件，或将整个工作副本切换至同源、同根、同 UUID 且有共同祖先的版本目录。整副本更新和切换需干净、完整、单一修订；仅支持可移植 ASCII 路径和受支持的属性。每棵树至多 512 项，单文件至多 16 MiB，一次内容扫描至多 128 MiB，路径深度至多 48。拒绝遮挡、链接、稀疏、局部切换和 externals 等情形。 |
| DW-04.7 | 信息与属性、锁定/解锁、清理 | `svn_path_info`、`prepare_write`、`execute_write` | 已实现旧菜单所列的普通锁操作与清理。普通锁批准固定文件修订、仓库身份、本地内容与锁状态。双工作副本验证拒绝他人持锁、锁更换导致批准过期、特殊文件名和未选文件保留。确认清理后临时夹具的本地修改和未跟踪文件保持原样。 |
| DW-04.8 | 所选修订反向合并、试运行及确认 | 修订详情 → 单文件或整修订反向合并，`prepare_write`、`execute_write` | 部分。单文件反向合并保留原入口。整修订反向合并审阅试运行、补丁和路径，支持文件、目录和属性变更，要求干净、完整且处于单一修订的工作副本。Tauri 整修订合并使用 `--ignore-ancestry`，与 WPF 的 mergeinfo 处理有差异。叠加更晚修改和冲突场景还需验证。 |
| DW-04.9 | 文件导出、工作副本及修订补丁、打开与复制路径 | SVN 读取 + `save_export` | 部分。支持当前文本补丁另存及仓库浏览中的选中文件另存。工作副本变更、分组目录和修订文件可复制相对路径或完整路径，工作副本根 `.` 对应本地仓库根目录。桌面打开待迁移。 |

## DW-05 差异和预览

[WPF 结构化比较](../src/DevWorkbench.Desktop/VersionControl/Diff/StructuredFileComparison.cs) · [Tauri 预览入口](../web/src/FilePreviewView.tsx) · [Tauri 预览](../src-tauri/src/preview.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-05.1 | 单栏、左右、原始、复制、F7、专注、编码切换 | `repository_diff` + 虚拟化差异视图 | 部分。支持单栏、左右、原始、整份复制、选行或按侧复制、相邻差异导航和编码切换。重新解码时校验原差异摘要，暂存、还原及补丁导出仍使用原始差异。完整专注视图和桌面交互需单独对照。 |
| DW-05.2 | UTF-8/BOM、UTF-16/32、GBK/GB18030 文本回退 | `repository_preview` 有界双端文件读取 | 部分。双端文件查看支持自动或显式编码及整份文本复制。无 BOM 自动识别仍有限。Git/SVN 输出二进制提示时，可改用双端文件预览读取原文件。 |
| DW-05.3 | 并排、叠加、擦拭、高亮、DDS/LFS | 有界解码为 PNG 缩略图 + React 比较 | 部分。PNG/JPEG/GIF/BMP/WebP/DDS 的静态预览，双图提供四种模式。Git LFS 指针保留文本，实际 LFS 对象取用待迁移。桌面视觉待验。 |
| DW-05.4 | DOCX/ODT/ODS/ODP、XLSX、PPTX/PDF | 有界 ZIP/XML 提取、[PDF 逐页正文](../web/src/PdfComparison.tsx) | 部分。DOCX、PPTX、ODT、ODP 提取段落，PPTX 按幻灯片 XML 分组。XLSX 显示稀疏单元格、共享字符串、内联值与公式缓存，ODS 显示带表名的单元格和有限重复项。WPF 用 PdfPig 提取 PDF 逐页正文，Tauri 用本地 PDF.js Worker 并提供变化页筛选。可在系统阅读器中打开校验过的 PDF 副本。 |
| DW-05.5 | ZIP、7z、RAR、TAR、GZ、BZ2、XZ 及容器别名 | 流式目录与受限解压 | 部分。支持 ZIP 及 WPF 列出的 ZIP 容器别名、非加密 7z、TAR、GZ/BZ2/XZ、UnityPackage 和普通单卷 RAR4/5（含 CBR）。流式解压总计至多 32 MiB，多成员压缩流按连续逻辑字节处理。7z 在内存中按项计算 SHA-256，最多检查 4096 项，展示 1024 项，解码器字典和解析元数据分别限 64 MiB。RAR 仅查看受支持的目录头和其中的校验信息。未支持的 7z 编解码器、加密目录、RAR 分卷、GNU sparse 及多个独立 TAR 拼接后的完整目录仍有差异。 |
| DW-05.6 | 二进制前 4 KiB、每侧 2/16 MiB、摘要、取消/过期 | 有界双端读取及请求状态隔离 | 部分。单侧读取最多 16 MiB，文本 2 MiB，二进制前 4 KiB，计算全量摘要。双端预览在前端串行读取，跳过过期排队请求并丢弃过期结果。已经启动的后台读取和解码仍会运行到完成，真机内存待验。 |

Office 单个 XML 最多读取 512 KiB，每侧累计 2 MiB。结构化展示每侧最多 32 节、128 KiB 文本和 4096 项，每表最多 256 行、32 列，超限提示截断。两个 PDF 入口均复核预览摘要，单侧文件限制 16 MiB。PDF 文本提取每侧最多 1024 页、每页 128 Ki 字符、总计 2 Mi 字符，超出 20 秒会停止。系统阅读器每会话最多保留 8 份应用临时副本，正常退出时尝试清理。异常退出或阅读器占用文件时可能留下临时文件。

## DW-06 AI 审查

[Tauri AI 范围、档案与请求](../src-tauri/src/ai.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-06.1 | 服务、协议、模型、密钥、模型列表、Token 设置 | AI 配置档案、系统密钥库、显式查询模型 | 部分。最多 16 个档案，支持 OpenAI-compatible Chat Completions、OpenAI Responses、Anthropic Messages 与 Gemini GenerateContent，以及按协议设置模型、Token 预算和推理强度。模型列表只读首个响应页。实时服务和系统凭据库写入待验，旧 WPF Gemini 凭据尚无导入映射。 |
| DW-06.2 | 文件/文件夹/提交/暂存区送审及排除 | `prepare_ai`、`legacy_exclusions` | 部分。支持已有的工作区、暂存区和固定 A/B 范围，以及在 AI 面板组合最多 12 个 Git 提交和 64 个文件差异。逐个按实际父提交比较，合并提交可选父提交，根提交以空树为基线。临时 Git 夹具覆盖根提交、跳过中间提交、排除工作区草稿及拒绝错误父提交。SVN 修订组合和独立菜单待迁移。 |
| DW-06.3 | 接收方、模型、原始范围、批次/Token、二次确认 | 绑定档案、凭据版本、工作区、范围、预算和发往服务的正文 | 已实现所支持范围。审批显示完整请求地址、协议、模型、正文、批次、估算输入和预留输出。loopback 覆盖准备、过期、配置变更、工作区切换及重放拒绝，确认仅发送核对过的正文。HTTP 仅接受数字回环地址，HTTPS 服务直接连接且不跟随重定向。 |
| DW-06.4 | 审查结果、严重程度、重试/取消、导出 | 结构化发现、`pause_ai`、`cancel_ai`、`save_export` | 已实现所列核心流程。结构化显示严重程度、位置和修复建议，可另存 Markdown。可待当前批次完成后暂停，也可中止本地进行中的请求。已完成批次持久化，可按相同范围和设置重新批准后继续。 |

## DW-07 代码报告

[WPF 报告与分词预算](../src/DevWorkbench.Desktop/Reports/CodeReportAi.cs) · [Tauri AI](../src-tauri/src/ai.rs) · [Tauri 采集证据](../src-tauri/src/tasks.rs)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-07.1 | 多项目 A/B、排除规则、采集并查看证据 | 跨仓库固定版本、明确路径范围及已采集证据，`legacy_exclusions` | 部分。多个仓库固定 A/B、按文件排除、读取旧报告排除规则、选取已采集证据及确认页审阅原文。Git 夹具证实排除未选正文，SVN 夹具验证修订文件枚举。 |
| DW-07.2 | 复用验证、批次令牌预算及续跑 | 经确认报告、证据长度及 SHA-256、批次持久化、暂停和中止 | 部分。支持前置证据复验、按预算分批、暂停及按原请求续跑。Tauri 以 UTF-8 字节和固定开销估算 Token，另按 JSON 字节数分批。WPF 在支持的模型上调用 tokenizer，两个实现的预算边界不同。 |
| DW-07.3 | 比较范围/改动内容/QA、历史、Markdown 另存 | 验证 JSON 字段、本地合并、`save_export` | 已实现所列核心流程。按比较范围、模块归纳和 QA 场景合并分批结果，可从历史查看并另存 Markdown。无效或截断的响应显式失败。旧 WPF 报告副本可在归档中查看。 |

中止会关闭本地进行中的请求并阻止后续批次。已到达服务端的正文与计费由服务方处理。旧版 WPF 多模型目录元数据、Gemini 的旧凭据导入、当前桌面深浅主题的交互验收均未覆盖。

服务基础地址包含 API 版本。OpenAI-compatible 在基础地址上追加 `chat/completions` 或 `responses`，使用 Bearer 认证。Anthropic 追加 `messages`，使用 `x-api-key` 和 `anthropic-version`。Gemini 原生 API 通常使用 `/v1beta`，追加 `models/{id}:generateContent` 并使用 `x-goog-api-key`。模型枚举统一追加 `models`，Gemini 从 `models` 数组提取支持 `generateContent` 的模型 ID。

## DW-08 更新及打包

[Tauri 客户端更新](../src-tauri/src/updates.rs) · [打包配置](../src-tauri/tauri.conf.json) · [分发脚本](../scripts/tauri_release.py) · [旧 ZIP 发行说明](build-and-release.md#旧-windows-wpf-维护与回退)


| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-08.1 | 检查更新 / 正式与预览渠道、回退保护 | latest.json / preview.json + 平台架构校验 | 部分。Tauri 可保存 Release/Preview 选择，按版本、渠道、安装格式和架构选择清单资产并拒绝降级，真实发布源待验证。 |
| DW-08.2 | 签名下载/安装、旧 Windows ZIP/校验清单边界 | Tauri v2 更新验证、缺信任材料关闭安装 | 部分。WPF 使用旧 ZIP 及 SHA256SUMS。Tauri 已接入 updater 的包签名及可信版本校验，需编译时提供受信公钥才能访问更新源。签名包安装和使用独立 Tauri 安装包进行跨代迁移待实际验证。 |
| DW-08.3 | Windows NSIS/MSI，macOS DMG，Linux AppImage/DEB | CI 构建矩阵、分发候选检查 | 已通过五目标无签名构建和候选包检查。安装器运行、卸载、跨版本升级、平台签名及公证待验证。 |

## DW-09 界面、性能与验证

[Tauri 差异视图](../web/src/DiffView.tsx) · [主窗口权限](../src-tauri/capabilities/main.json) · [CI 工作流](../.github/workflows/tauri.yml)

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-09.1 | 旧截图密度、深浅主题和语言 | 统一 React 布局与控件 | 部分。支持中英和深浅/系统主题，双语浏览器冒烟使用模拟 IPC。WPF 布局密度、实际 WebView 渲染及跨平台主题验收待验证。 |
| DW-09.2 | 应用内设置、选择、另存、确认、错误与上下文菜单 | 有界 Rust 授权 + 主题化控件 | 部分。应用内选择目录、设置、写入确认、补丁/Markdown 另存和错误。Git 菜单可进入贮藏、冲突和历史操作对话框，历史确认展示仓库、分支、当前 HEAD、完整目标提交、受控路径范围及硬重置丢失提示。路径行支持右键或「…」打开主题化复制对话框，剪贴板写入失败时在框内提示。完整上下文菜单待迁移。 |
| DW-09.3 | F5/F7/Ctrl+F、平台快捷键及焦点 | React 和窗口事件 | 部分。F5、F7、Ctrl/Cmd+F。路径行聚焦时 Ctrl/Cmd+C 复制相对路径，加 Shift 复制完整路径；有文本选区时保留正常复制。Esc 关闭路径对话框并恢复触发按钮焦点。其余平台键盘流程待验。 |
| DW-09.4 | 长列表、预览内存限制、取消与过期隔离 | 有界读入、虚拟化、无头用例 | 部分。差异 DOM 窗口化、部分列表分批及 CLI 限制；内存实测和取消待做。 |
| DW-09.5 | CSP、最小 capabilities、无通用 shell/fs/network 桥 | Tauri 配置及命令边界用例 | 部分。仅注册的应用命令、每窗 capabilities 与 CSP。冲突编辑和 Git 历史操作只接受仓库绑定的相对路径及完整对象 ID，拒绝链接、特殊文件、任意参数、shell 拼接，并以一次性确认快照隔离并发、过期或重放状态。外部 CLI 并发目录替换等仍需加固。 |
| DW-09.6 | 前端、Rust、Windows Release、三平台打包、真实临时 Git/SVN | 锁定还原、自动测试、构建及隔离验收 | 部分。已覆盖五目标自动化与无签名候选包，真机交互、生产更新和性能仍需单独验证。 |

## 验证记录

| 验证范围 | 结果与边界 |
| --- | --- |
| Tauri CI，`b5cf58c` | [CI #25](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52848720419) 通过 Windows x64、macOS Intel/Apple Silicon、Linux x64/ARM64 的自动化检查和无签名候选包核对。候选文件随 runner 清理。 |
| Windows 本地，`b5cf58c` | Rust 格式检查通过，锁定离线 Rust 测试 149 项通过。前端类型检查和构建通过，前端测试 34 项、Python 分发测试 10 项通过。Git/SVN 测试使用临时仓库，网络相关用例使用本地或离线夹具。 |
| 浏览器界面 | CI 在 Linux x64 跑中英双语浏览器冒烟，Windows 本地也做过 Edge 冒烟，两者均使用模拟 IPC。 |
| 当前工作区 Rust | 锁定离线测试 `cargo test --locked --offline --manifest-path src-tauri/Cargo.toml` 通过 157 项。SVN 检出回归和严格 Clippy 通过。全量测试包括 Git 忽略规则夹具，覆盖字面匹配、目标变化及锁冲突。 |
| 当前工作区前端 | 生产构建及 35 项前端测试通过。Windows Edge 在生产 CSP 下配合模拟 IPC 验证了中英文 Git 忽略规则确认、工作树创建确认与结果列表、PDF Worker、变化页筛选和逐页导航。 |
| 尚需独立验收 | 实际桌面 WebView、系统剪贴板与凭据库、真实仓库或服务账号、签名安装与升级、生产更新链路、冷启动和大工作区资源占用。 |

早期里程碑的运行记录及当时的实现边界见[历史迁移记录](https://github.com/f-e-n-g-0531/DevWorkbench/blob/b5cf58c9d9fcb9c53e464149666b3bcd6628aad3/docs/tauri-migration.md)。
