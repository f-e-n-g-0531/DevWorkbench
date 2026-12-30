# Tauri 迁移验收表

基线 `daca3d81ebfc327e40d46406b25f1f9f5e4e3468`（v0.2.11）。字面版本 `0.2.11` 用于构建兼容，正式发布版本另行决定。

旧入口取自 [README](../README.md)、[桌面指南](desktop.md)、[宿主协议](task-host.md)、[架构](architecture.md)、[构建发布](build-and-release.md)、[深色](images/changes-dark.png)和[浅色](images/changes-light.png)截图，以及 `Shell/MainWindow.xaml`、`VersionControl/View/*Menu*.cs`、旧宿主和 `tests/DevWorkbench.*`。下表的调用列记录迁移目标，随里程碑更新。

[远程 CI #17](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52707488294)（`9222980`）：Windows x64、Linux x64/ARM64、macOS Intel/Apple Silicon 五个平台均通过前端检查与构建、Rust 格式与编译、含 Git/SVN 夹具的测试、Clippy、无签名安装包构建、包清单及受跟踪文件检查。仅 Linux x64 运行并通过双语模拟 IPC 冒烟。本次包含 Git 对象、标签和版本号直达，不涵盖后续的旧版 Git 引用偏好导入，也不替代签名、安装升级和真机验收。

[远程 CI #16](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52700639149)（`32e35e2`）：Windows x64、Linux x64/ARM64、macOS Intel/Apple Silicon 五个平台均通过前端检查与构建、Rust 格式与编译、含 Git/SVN 夹具的测试、Clippy、无签名安装包构建、包清单及受跟踪文件检查。Linux x64 另通过双语模拟 IPC 冒烟。此结果不适用于后续提交，也不替代签名、安装升级和真机验收。

[远程 CI 52577920721](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52577920721)（`1de861f`）：Windows x64、Intel macOS、Linux x64 和 Linux ARM64 的前端检查与构建、Rust 格式、编译、Git/SVN 夹具在内的测试、Clippy、无签名构建、包检查及受跟踪文件检查通过。Intel macOS 检查包含 `.app` 和 `.dmg`；Linux x64 另通过双语模拟 IPC 冒烟测试。Apple Silicon 因托管容量不足未取得运行器，工作流整体未通过。此记录不涵盖后续改动，也不替代签名、安装升级和真机验收。

[远程 CI 52597337408](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52597337408)（`43f7f27`）：Windows x64、Linux x64 和 Linux ARM64 的前端、Rust、无签名构建及包检查通过。Linux x64 双语冒烟已覆盖 Git 引用分组、筛选隔离及精确远端分支历史。Intel macOS 和 Apple Silicon 均未取得托管运行器，工作流整体未通过；该次运行不覆盖后续多成员压缩预览或跨会话偏好。

[远程 CI 52601976607](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52601976607)（`5741685`）：Windows x64、Intel macOS、Linux x64 和 Linux ARM64 的前端检查与构建、Rust 编译、测试及 Clippy 通过；Linux x64 双语模拟 IPC 冒烟通过。四个平台均因引用树偏好校验中的一处 Rust 格式差异失败，跳过安装包构建与检查。Apple Silicon 未取得运行器。本次结果不涵盖上游差异计数。

Windows 第一轮应用验证使用真实临时 Git/SVN 夹具和专属数据根。`pnpm install --frozen-lockfile`、`pnpm typecheck`、`pnpm test`（3 项）、`pnpm build`、`cargo test --locked --manifest-path src-tauri/Cargo.toml`（5 项）退出 0。`pnpm tauri build --no-bundle --ci --no-sign --config <本地覆盖文件> -- --locked` 退出 0，产物位于忽略的 `src-tauri/target/production/release/devworkbench.exe`。

AI 和更新里程碑在 Windows 复跑前端验证、Rust 测试（8 项）、Clippy `-D warnings` 和相同的 Tauri Release 命令，均退出 0。AI 网络测试仅用本机 loopback，更新使用离线夹具。

兼容里程碑加入 Windows 旧数据库及同用户 DPAPI 回归。SQLite 夹具使用 WAL 模式，关闭后导入验证目录身份、工作区 GUID、扫描深度和重复导入，并对照源数据库原始字节。凭据夹具用 DPAPI 加密合成的两份 AI 服务档案，验证仅选择活动档案和拒绝损坏内容。

双端预览里程碑在 Windows 通过冻结锁安装、前端类型检查、3 项前端测试和构建、Rust 检查、14 项 Rust 测试、Clippy `-D warnings` 及同一无安装包 Release 构建，均退出 0。预览用临时 Git/SVN 仓库读取基线与工作文件，并检验 UTF-32、4 KiB 十六进制上限、DXT1 和真实 ZIP/XML 夹具。

补丁和 Markdown 导出里程碑通过前端类型检查、3 项前端测试和 17 项 Windows Rust 测试。导出回归验证单目录内新建、拒绝路径跨越与 Windows 保留名，以及拒绝覆盖。补丁重新读取后核对预览时的 SHA-256，Markdown 从当前工作区历史读取。

历史、SVN 变更列表和采集快照里程碑通过临时 Git/SVN 回归。比较队列使用提交时的工作区和仓库身份，切换当前工作区后仍能完成原任务。测试覆盖快照长度篡改、相同 UUID 重提、不同参数冲突、工作区间证据隔离以及 SVN 文件变更列表的过期批准和分配/移出。

Windows x64 已离线核验无签名 NSIS 和 MSI。先运行 `pnpm tauri build --no-bundle --ci --no-sign --config <本地覆盖文件> -- --locked`，再将生成的 exe 复制到独立目标目录，以 `pnpm tauri bundle --ci --no-sign --bundles 'nsis,msi' --config <本地覆盖文件>` 打包。覆盖文件关闭 `createUpdaterArtifacts` 并设置 `useLocalToolsDir`，两个命令退出 0。使用 7-Zip 及只读 Windows Installer 数据库接口核验包内容，两个包中 `LICENSE`、`THIRD-PARTY-NOTICES.md` 和 `licenses/` 下 13 个文件的 SHA-256 均与工作树一致，MSI 的 `ProductVersion` 为 `0.2.11`。未运行安装器。

2026-12-28 `01657d96` 数据隔离及窗口状态里程碑：`pnpm install --frozen-lockfile`、`pnpm typecheck`、`pnpm test`（4 项）、`pnpm build`、`cargo test --locked --manifest-path src-tauri/Cargo.toml`（45 项）、`cargo check --locked` 和 `pnpm tauri build --no-bundle --ci --no-sign --config <任务临时覆盖文件> -- --locked` 均退出 0。Rust 临时夹具覆盖 `--data-root` 参数校验、双数据根的 SQLite/WebView 路径隔离、正常/最大化几何状态持久化及重开读取，以及 Windows 链接拒绝用例；两实例数据库文件和 WebView 目录均在自动清理的 `tempfile` 夹具中创建。Tauri Release 产物为 `%TEMP%\DevWorkbench-01657d96-verify\cargo-target\release\devworkbench.exe`（21,248,512 字节）。`cargo fmt --check` 与 `cargo clippy --all-targets -- -D warnings` 因 stable 工具链未安装对应组件分别退出 1，未安装或更改全局工具链。未启动 GUI，未验证真实 Tauri WebView 初始化、系统权限异常、窗口关闭事件与屏幕几何跨进程恢复；需要在隔离桌面补验。验证日志位于任务专属 `%TEMP%\DevWorkbench-01657d96-verify`。

认证和数据目录里程碑复跑 Windows Release 及独立 Win32 桌面 WebView2 冒烟，均退出 0。通过实际设置对话框切换深色中文及浅色英文，在两种主题截取窗口，测得正文/次要文字对比度分别为 14.15:1 / 7.09:1 和 16.04:1 / 5.82:1。刷新 WebView 后从专属 SQLite 恢复浅色英文。冻结锁安装、前端类型检查、4 项前端测试及构建通过。Rust `fmt --check`、`check`、`clippy --all-targets -- -D warnings` 与 41 项全量测试通过，新增旧 SVN 的合成同用户 DPAPI 用例单独回归通过。

2026-12-28 `ad2816e7` Git 同步里程碑从 `185d7090fa0b2da59cd81fb6845db989a19ac0ce` 的等价提交树继续。Windows 专属临时项目、Cargo 目标目录和日志位于 `%TEMP%\DevWorkbench-ad2816e7-verify`。`pnpm install --frozen-lockfile`、`pnpm typecheck`、`pnpm test`（4 项）、`pnpm build`、`cargo fmt --check`、`cargo check --locked`、`cargo clippy --locked --all-targets -- -D warnings`、`cargo test --locked`（49 项）及 `pnpm tauri build --no-bundle --ci --no-sign --config <任务临时覆盖文件> -- --locked` 最终均退出 0。使用本机已有 Scoop Rust 1.100.1 的 rustfmt、Clippy，未更改全局工具链。Release 产物为专属目标目录的 `release/devworkbench.exe`（21,451,776 字节，SHA-256 `feee43d0b8c89767c214876c36aec535a80af34799c2c5ac4eff1d360c94e81d`）。四项新增 Rust 夹具覆盖所选分支同步、文件和引用写入边界、未批准及过期操作、远端变更、硬链接元数据和不安全远端拒绝；全部远端推送均为临时本地 bare 夹具。拉取要求先获取实时远端提交、工作树与索引干净，每次批准最多 256 个普通文件路径，变基最多 256 个线性本地提交。获取失败可能留下下载对象，跟踪引用使用预期旧值更新；推送以精确旧远端提交 lease 拒绝竞态。应用内写操作互斥，外部 Git 进程或文件系统替换仍可能在最后一次校验之后改变工作树，跨进程原子性待进一步验证。本轮未启动 GUI，未访问真实 Git 远端或凭据，未验证 macOS/Linux。

2026-12-28 `antumi/eb64ffd8` 从干净的 `daca3d81` 以 `git cherry-pick --ff daca3d81..8341838` 保留原提交链。DW-03.10/03.11 的确认绑定仓库身份、当前 HEAD、Git 配置快照以及所选引用与完整对象 ID，批准单次使用且有效 120 秒。远端配置先在临时配置文件中使用 Git CLI 修改，再持有同仓库的 `config.lock` 核对原配置并替换。配置编辑无需连接远端。分支切换和快进会重新检查列出的路径与内容，外部 Git 进程或文件系统变动与切换操作之间仍存在竞态。

本轮新增五项 Rust 临时 Git/bare 夹具。覆盖远端配置增删、改名、配置锁、重名、无凭据地址校验和已有跟踪范围保护，附注标签的内容、创建与按对象删除，固定状态的重启恢复、仓库隔离和按分支历史，检出跟踪、创建并切换、快进、重复 fetch 映射、过期 HEAD/配置/引用，以及保留未选文件、标签、分支和 bare 远端引用。Git for Windows 对带 `\\?\` 前缀的配置临时路径返回 255，改用项目现有的 Git CLI 路径转换后重跑。未启动交互桌面 GUI，未验证 macOS/Linux、真实远端、凭据或带签名安装包。

Windows 最终验证中，`pnpm install --frozen-lockfile`、`pnpm typecheck`、`pnpm test`（4 项）、`pnpm build`、`cargo fmt --check`、`cargo check --locked`、`cargo test --locked`（54 项）、`cargo clippy --locked --all-targets -- -D warnings` 和 `pnpm tauri build --no-bundle --ci --no-sign --config <任务临时覆盖文件> -- --locked` 均退出 0。验证项目、依赖、目标目录和日志位于 `%TEMP%\DevWorkbench-eb64ffd8-verify`。Release 产物 `release-target\release\devworkbench.exe` 已核验为 Windows x64 PE32+，大小 21,637,120 字节，SHA-256 为 `7aaaf5412a10f0b4545c86ab6b8e71546261f2541dc7b0dad576c4b69a5917c6`。

## DW-01 工作区、设置及认证

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-01.1 | 工作区 / 打开、最近、刷新（F5） | select_directory, open_workspace, reopen_workspace, workspace_state | 已实现所列入口。Rust 目录分页和重开、F5、最近记录。缺失目录从菜单隐藏。临时 Git 回归覆盖重启、目录移走后变为缺失及重新选择后保持同一工作区 ID。 |
| DW-01.2 | 快速切换 / 仓库标签、重名、变更点 | workspace_state + 状态摘要 | 部分。仓库标签、多目录层次消歧，快速切换按名称和路径过滤，当前仓库显示未提交变更。未选仓库及远端变更提示待迁移。 |
| DW-01.3 | 设置 / 按工作区扫描深度 0/1/2 | set_scan_depth | 已实现。临时 Git 验证深度 0/1/2、对多个工作区分别保存和重启恢复、重名仓库按父路径消歧，以及不会扫描超深仓库。 |
| DW-01.4 | 设置 / 外观、语言、窗口还原 | preferences, save_preferences + Rust 窗口事件 | 部分。中英、深浅/系统主题及窗口尺寸/位置保存。Windows 独立桌面实测深色中文、浅色英文和重新加载偏好。新增无头 Rust 用例验证正常几何、最大化状态保留正常几何及 SQLite 重开读取。Tauri 窗口关闭事件和实际屏幕跨进程还原未验。 |
| DW-01.5 | 工程台 / 版本控制日志及打开方式 / 文件管理器、终端、外部 Diff | `operation_log`、`launch_repository_tool` | 部分。仓库根可交给系统文件管理器或终端，Rust 复验当前仓库身份、固定工具并记录结果。Windows 测试确认含空格和符号的路径只作为工作目录传入。桌面启动、外部 Diff 和自定义工具待验或迁移。 |
| DW-01.6 | 设置 / 默认 Git SSH、SVN 认证、当前项目覆盖 | `svn_account`、`save_svn_account` + 受限 SVN CLI | 部分。支持按 HTTPS 源绑定的默认及仓库级 SVN 账号，密码只由系统密钥库和 CLI 标准输入传递。模拟密钥库及受限 loopback CONNECT 测试通过，真实密钥库和 HTTPS 登录未验。Git SSH 待迁移。 |
| DW-01.7 | 旧 Windows JSON/SQLite、工作区 .devworkbench、Windows DPAPI | 设置 → 旧版 v0.2.11 → `import_legacy`，报告副本使用 `workspaceDocuments`，审查/报告 → `legacy_exclusions` | 部分。已接通工作区、常规偏好、窗口几何和同用户 AI/SVN 认证的导入。已归档可验证的报告正文及带工作区归属的历史任务、快照和证据。可在当前工作区浏览归档及只读预览文档。Git SSH、命名管道及报告选项映射见下方边界。 |

### 旧数据导入边界

关闭旧桌面和 TaskHost 后复制完整数据根，再从文件夹选择器选择副本。Windows 配置导入拒绝 SQLite WAL、SHM 和回滚日志，只打开新数据根内的私有 SQLite 副本。历史只能附加到原本地卷上重新通过目录身份验证的工作区。已有同一身份的 Tauri 工作区沿用现有 ID 和设置。移动、缺失、远程或身份不符的工作区计入跳过。macOS/Linux 若检测到旧 SQLite，返回在原 Windows 卷验证或分开导入报告副本的指引。

| 数据 | 当前行为 |
| --- | --- |
| 窗口布局 | 验证旧 WPF 的位置、尺寸和最大化状态。按主屏缩放转换成 Tauri 像素，沿用 Tauri 的屏幕可见性检查。旧显示器标识和相对偏移不迁移。首次写入后尝试应用到当前窗口，已有 Tauri 窗口设置优先。 |
| 报告 | `workspaceDocuments` 接收当前工作区 ID 及包含 `.devworkbench/code-reports/` 的副本。按 `current.json` 校验当前证据和报告，归档符合旧命名规则的历史 Markdown。Windows 配置导入也处理配置根内按工作区 GUID 保存的历史报告。旧项目选择、报告范围摘要以及当前 AI 报告状态无对应映射。 |
| 任务、快照和证据 | 归档任务 ID、类别、原状态、进度、时间、顺序及快照关系。可能含凭据的任务输入、错误和消息字段不导入。对所属旧任务的快照和证据核对正文长度及 SHA-256。无任务归属的快照单独计数，共用到多个工作区的快照拒绝导入。旧任务不进入当前队列，旧正文不参加新报告生成。 |
| Git 引用偏好 | 在当前 Git 工作树的设置中单独选择旧数据根副本（`gitReferences`）。按原 Windows 盘符或 UNC 路径匹配 `desktop-branch-history-*` 和 `desktop-reference-expansion-*`，仅支持 ASCII、基本汉字及扩展 A。路径摘要不能区分同路径重建的仓库，不猜测移动后的路径。每个源文件限 256 KiB，拒绝链接和共享 Git 元数据。固定和隐藏各限 4096 条；只映射仍存在且偏离默认状态的引用树展开项，不导入运行期筛选、贮藏和子模块节点。三个设置组在同一 SQLite 事务中新增，已有键（含空列表）整组保留，提交前复核源目录和仓库身份。按组报告新增和跳过数。回归待 CI。 |
| Git SSH | `gitSsh` 检查所选 Git 工作树的旧覆盖值，缺省时检查旧默认值。DPAPI 需要原 Windows 用户。当前没有可安全启用旧 SSH 配置的消费入口，因此返回在 OpenSSH 配置或重新签发的操作指引。密钥引用不回传、不落库、不访问所指文件，也不执行 Git/SSH。 |
| 连接 | `hostConnection` 返回使用 Tauri 自有 `--data-root` 并本地打开工作区的指引。旧 Windows 命名管道由原用户及配置目录身份派生。 |

归档位于新数据根的 `tauri.sqlite3` 的 `legacy_artifact` 表。可在应用关闭后用 SQLite 只读检查 `workspace`、`kind`、`item`、`metadata`、`sha256`、`body` 列。归档正文可能含源码，迁移命令只返回计数。重复导入相同内容时计入 `skippedArtifacts`。同一归档键已保存不同内容时回滚本次导入。路径读取拒绝链接目录、符号链接和硬链接文件，每个 SQLite 或正文文件最多 32 MiB，每次最多归档 1000 项、总大小 128 MiB。

打开工作区后，从「设置 → 旧版 v0.2.11 → 导入旧报告副本」核对目标工作区，再确认导入。通过「查看旧版归档」按工作区分页（`legacy_archive`，每页 50 条）查看类型、名称或 ID、字节数和 SHA-256。点击文档才调用 `legacy_report`，按工作区、文档名和摘要查找，重新校验完整正文后只显示前 512 KiB 以内的 UTF-8 纯文本。任务、快照和独立证据不展示正文或元数据，不会自动重放或发送给 AI。

Windows 的无头迁移测试使用临时目录、SQLite 和合成的同用户 DPAPI 数据，验证目录身份、源字节不变、重复导入、正文篡改与硬链接拒绝、事务回滚、布局持久化、归档分页、跨工作区隔离、UTF-8 截断及 Git SSH 错误边界。多屏几何应用和 macOS/Linux 真机尚未验收。

## DW-02 任务宿主

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-02.1 | 连接、最近 20 项、重开及目录身份 | 进程内 workspace_state + 平台目录标识 | 部分。平台目录标识、最近和本地 SQLite；旧 Windows 连接标识由用户和数据目录派生，迁移入口返回改用独立数据根的指引；独立宿主待实现。 |
| DW-02.2 | 任务提交、取消、查询及幂等、FIFO | `submit_capture`、`cancel_capture`、`list_tasks` | 部分。比较任务 FIFO、取消、同 ID 幂等及工作区内倒序分页。SQLite 回归验证超过 50 条、插入新任务后旧页保持范围和跨工作区游标被拒绝。旧宿主任务历史可在设置中按工作区只读浏览标识和摘要，不加入新队列。通用注册及外部 API 待迁移。 |
| DW-02.3 | 不可变快照、长度/SHA-256、证据读写 | 比较快照与证据入库、`read_capture_snapshot`、`read_evidence` | 部分。快照固定工作区与仓库身份、比较版本和路径。执行和读取校验快照及证据的长度和 SHA-256。临时 Git 采集回归覆盖可见范围、损坏拒绝、切换工作区时隔离及重开后复查。有任务归属的旧快照和证据可校验后归档。原有外部快照流和独立证据 API 待迁移。 |
| DW-02.4 | 崩溃恢复、进程锁、--data-root、旧 Windows 命名管道 | Rust 初始化、兼容文档 | 部分。显式数据根路径异常会启动失败，无回退；根目录逐级拒绝链接/非目录路径，WebView 子目录共用同一根并拒绝链接；SQLite 根目录独占锁与启动恢复已实现。新增无头用例检查两个实例根路径隔离和几何数据重启读取。未启动多份 GUI，真实 WebView profile 分离及权限拒绝尚未验。旧命名管道待迁移。 |

## DW-03 Git

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-03.1 | 克隆、初始化 Git | 受控目录选择器、`select_git_clone_source`、`prepare_git_creation`、`execute_git_creation` | 部分。支持初始化选定空目录、通过无凭据 HTTPS 或单独选定的标准本地 bare 来源克隆到新建直接子目录。工作区为空时也可操作。确认有效 120 秒且只可使用一次。成功后打开仓库并读取状态，执行失败及超时记入版本控制日志。范围与验证见下文。 |
| DW-03.2 | 工作区状态、忽略项、工作树、跟踪关系 | `repository_status`、`repository_ignored_paths`、`git_remote_status` | 部分。状态、分支名、当前版本、只读忽略项列表及当前分支的上游与实时远端关系。临时 Git 验证真实忽略规则、原样路径、隐藏旧私有数据及普通状态不变。工作树管理待迁移。 |
| DW-03.3 | 待暂存、已暂存、分组树、双击、选中路径批量 | repository_status, prepare_write, execute_write | 部分。路径分组、Git 暂存/取消暂存，写入前绑定路径、工作树内容和索引。临时 Git 验证过期选择、单次使用和未选路径。 |
| DW-03.4 | 暂存全部、仅受控、取消全部、停止跟踪、撤销和删除 | 工作区批量菜单 + `prepare_write`、`execute_write` | 部分。暂存全部、仅受控、取消全部、选中工作文件还原和停止跟踪。临时 Git 验证用暂存区还原、停止跟踪后原文件保留、重新暂存恢复跟踪，以及过期批准和已暂存路径保护。永久删除待迁移。 |
| DW-03.5 | 提交暂存区、修订上次提交 | 提交准备及版本确认 | 已实现。临时 Git 验证全暂存区提交、修订确实替换提交 ID 并更新消息。 |
| DW-03.6 | 按行、按块暂存/取消/撤销、另存各类补丁 | 差异行/块选择 + `prepare_write`、`execute_write`、`save_export` | 部分。按行/块暂存、取消暂存及还原工作区，确认显示补丁。两块 Git 夹具验证跨块选行、索引与工作区互不误写及旧差异拒绝。可另存当前索引/工作区/版本比较补丁。无末尾换行的改动可选择整块；逐行仅支持 UTF-8 的现有普通文件。 |
| DW-03.7 | 历史搜索、分页、版本 A/B、父提交、提交详情 | `repository_history`、`revision_details` + 版本比较 | 部分。Git 支持按提交消息（含正文）或作者（含邮箱）搜索，按回车或搜索按钮提交，最多 256 个字符。Git CLI 在所选分支和路径范围内按字面量忽略大小写匹配，再按每页 100 条、最多 1000 条返回。翻页沿用已提交条件，清除搜索保留分支和路径。另可按 ID、作者、消息即时筛选已加载记录。支持 A/B、详情与父提交选择；分页前搜索已在 [CI #15](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52694193177)（`41e198a`）的 Windows x64、Linux x64/ARM64、macOS Intel 及 Linux x64 双语冒烟中通过。macOS ARM64 未取得运行器，工作流整体未通过。无路径时，消息模式先查唯一的 4–64 位十六进制对象前缀或完整 ID，再按大小写精确匹配标签（可带 `refs/tags/`）；未带前缀的数字开头且含点号的版本可补 `v`。命中提交时标明整个仓库范围，只返回该提交，仍拒绝失效的分支快照。歧义或不能剥离到提交的对象不直接定位，未命中则回退消息搜索。作者和路径查询不直达。直达回归已通过 CI #17 的五平台 Rust 测试及 Linux x64 双语冒烟；图形历史待迁移。 |
| DW-03.8 | 文件/目录历史、逐行追踪、另存、恢复历史文件 | `repository_history` 带路径范围、`git_file_blame`、`save_export`、`prepare_write` 和 `execute_write` | 部分。支持当前文件及变更树目录的历史及版本详情，并从 A/B 预览另存两侧、追踪 UTF-8 文件的逐行来源，或恢复从固定提交选定的历史普通文件。恢复严格区分 `RewriteExisting`（已有干净、受跟踪普通文件）、`RecreateTracked`（HEAD 仍跟踪但工作树未暂存删除）和 `CreateUntracked`（HEAD 中不存在）；有效 HEAD、单条普通 blob、精确索引/树元数据和一次性限时审批均为前提。审批绑定仓库身份、HEAD/分支、当前内容、索引、历史内容和已核验父目录身份；缺失目标使用已打开目录句柄、原始 blob 字节和排他创建，不覆盖突现文件，不改变索引和 HEAD，不转换换行或恢复历史可执行权限。逐级核对名称，每级最多检查 65,536 条目录项。拒绝冲突、链接/重解析点、大小写别名、保留或私有目录、越界、错误对象/阶段及目录替换。写入或同步失败可能留下不完整的新文件，不自动按路径删除。五平台 Rust 测试结果见文首 CI #17，不代表真机交互验收。 |
| DW-03.9 | 获取、拉取（快进/变基）、推送 | Git → 检查远端与同步 → `git_remote_status`、`prepare_write`、`execute_write` | 部分。已配置上游的当前分支支持实时检查、指定远端提交的获取、快进拉取、明确批准的线性变基拉取、仅快进推送。确认绑定仓库身份与路径、配置、HEAD、远端 URL/分支/提交、跟踪引用和共同祖先；拉取显示受影响文件并重新验证其内容。一次性批准有效 120 秒。Windows 临时 bare/clone 夹具覆盖快进、分叉变基、冲突自动中止、未批准/重放/过期/HEAD 变化/配置变化/远端变化/非快进拒绝，以及 Git 推送精确 lease 的竞态拒绝。获取不更新其他跟踪引用、标签或 FETCH_HEAD；推送允许更新所列远端分支及对应的本地跟踪引用。支持无凭据 HTTPS 和绝对路径普通本地 bare 仓库，真实 HTTPS、SSH/认证、任意远端和非当前分支推送、新建远端分支及共享工作树待迁移或验证。 |
| DW-03.10 | 分支切换/新建/跟踪/重命名/删除、筛选/固定 | `git_references`、`repository_history`、`prepare_write`、`execute_write` | 部分。支持按名称筛选，选择 1 至 64 个本地或远端跟踪分支查看组合历史。每页重新核对所有完整引用名和提交 ID，以去重后的 ID 执行拓扑顺序查询。搜索、折叠和仅固定模式保留选择；引用失效不退回全部历史。固定状态按仓库和完整引用名存入 SQLite，支持置顶、仅看固定分支及取消固定。支持干净工作区切换、新建并切换、从选定本地远端跟踪引用检出并设置上游、将当前分支快进到所选跟踪引用，以及新建、重命名、修改上游和删除无上游的已合并本地分支。切换和快进列出最多 256 个普通文件，拒绝未跟踪文件冲突及 sparse 或 assume-unchanged 路径。固定跟随同名引用。组合历史回归已在 `bfe6cf8` 的 Windows x64、Linux x64/ARM64、macOS Intel Rust 测试及 Linux x64 双语冒烟中通过；此轮 macOS ARM64 未获 runner。`set_git_branch_hidden` 校验当前分支名和提交 ID 后，独立保存每仓库最多 4096 个区分大小写的隐藏分支名。隐藏不移除树节点或固定状态；加入筛选先取消隐藏，隐藏时移出筛选。普通历史从可见分支、指向提交的轻量或附注标签、分离 HEAD 遍历，不跟随符号别名；保留共同祖先，无可见起点时返回空列表。可直接查看隐藏分支。隐藏偏好和筛选互斥已在 [CI #16](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52700639149)（`32e35e2`）的五平台 Rust 测试及 Linux x64 双语冒烟中通过。旧版固定、隐藏和展开偏好导入见 DW-01.7 下方的导入边界。导入新增隐藏项时保留已提交的搜索和仍有效的筛选分支，所有已选分支被隐藏或无法核实时暂停查询，不自动扩大范围；显式单分支查看不受影响。导入回归待 CI。普通仓库历史按贮藏日志顺序在提交前合并最多 100 条贮藏，应用消息和作者筛选后按完整提交 ID 去重分页。单分支、组合分支和路径历史维持原范围；对象 ID 和标签直达优先。可从历史行或贮藏面板打开所选贮藏，只从第一父提交追溯，换页前重新核对日志快照。新回归待 CI，附加工作树待迁移。 |
| DW-03.11 | 远端、标签、分支树、树浏览 | `git_remote_configuration`、`git_references`、`prepare_write`、`execute_write`、`git_tree`、`git_tree_preview` | 部分。独立远端配置面板可列出、新增、重命名或删除所选本地配置节。新增接收无凭据 HTTPS 地址和字面本地绝对路径。重命名要求标准 fetch 映射，存在跟踪引用或分支上游时拒绝配置修改。列表可识别附注标签，通过审核创建轻量或附注标签并按原对象 ID 删除。引用树可打开所选标签指向的提交及祖先历史。每页核对标签全名、标签对象 ID 与提交目标，标签移动、变为符号引用或指向非提交对象时暂停查询。标签范围支持搜索和分页，版本直达沿用整个仓库范围。Rust 与双语冒烟回归待 CI。可在提交详情浏览固定文件树、筛选、预览并另存普通文件。分支树按已固定、本地、远端和标签分组，固定分支不重复列出，其他引用按 `/` 分层、文件夹优先。展开与折叠偏好由 `git_reference_folders` / `save_git_reference_folders` 按仓库存入 SQLite，只保存相对默认状态的变化（最多 1024 项、单项 1024 字节、合计 64 KiB）。搜索和仅固定模式临时展开，不改偏好；读取偏好失败时仍能浏览且不覆盖旧值。每次多显示 150 行，文件夹最多展开 16 级，更深引用仍以全名显示。跨会话保存、快速操作顺序及读取失败保护已有 CI 回归（见 `5741685`）。本地分支通过一次 `for-each-ref` 读取本地跟踪差异，不拉取远端；区分领先、落后、分叉、同步、无上游、上游失效和未知，展示计数不参与写审批。差异计数及中英文辅助提示已有 `bfe6cf8` 的 Rust 测试与 Linux x64 双语冒烟覆盖。带依赖的远端迁移、远端标签操作待迁移。 |
| DW-03.12 | 拣选、撤销提交、重置、交互式变基 | 提交历史 → 审阅式变基，`prepare_write`、`execute_write` | 部分。支持完整提交 ID 的 cherry-pick、revert、soft/mixed/hard reset。硬重置需要额外确认。审阅式变基从当前本地分支选取基线后的线性范围，按原顺序重放到指定完整提交 ID，确认列出提交、目标和受影响路径，最多 256 项提交及 256 个普通文件路径。冲突时保留暂停状态，继续或中止需要重新审批。逐条重排、删除、合并、改写、跳过和含合并的重放范围仍待迁移。 |
| DW-03.13 | 冲突视图、侧选/手工编辑、继续/中止、引用日志恢复 | `repository_status`、`git_head_log`、`git_conflict_preview`、`git_conflict_editor`、`prepare_write`、`execute_write` | 部分。支持三侧预览、侧选、普通 UTF-8/UTF-16 BOM 手工编辑和明确选择删除侧，保留原编码与换行，写入后单独暂存。可继续或中止受支持的线性 pick 变基、单一合并基线的双亲合并，以及目标只有一个父提交的单提交 cherry-pick/revert。120 秒内的一次性审批绑定仓库身份、HEAD、分支、索引、操作元数据、目标和受影响文件摘要。继续展示暂存补丁并拒绝未解决或未暂存的冲突，中止列出会被恢复的路径。无活动 Git 操作的冲突仍可逐文件处理。应用内写入互斥，最后一次校验与 Git 写入之间仍存在外部进程竞态。多提交拣选/反转、apply 后端、带 autostash 的操作及引用日志恢复待迁移。含脚本指令的计划会被拒绝。 |
| DW-03.14 | 贮藏指定或者全部、应用/弹出/重命名/删除/补丁 | `git_stashes`、`prepare_write`、`execute_write`、版本比较 | 已实现普通文件流程。查看最近 100 项及其工作树差异，可另存比较补丁。支持空暂存区下贮藏所选修改、贮藏全部已跟踪改动并可包含未跟踪文件、应用/弹出时可恢复暂存区、在原列表位置重命名、删除指定条目。确认绑定仓库、Git 状态和贮藏日志快照，一次有效。临时 Git 覆盖弹出冲突保留原日志、条目替换、批准超时/换仓、锁争用、工作文件变化与保护非目标数据。默认弹出会拒绝有独立暂存内容的条目，用户可改为应用并保留条目，或显式恢复暂存区。451acf 回归夹具覆盖 HEAD=A、index=B、工作树为 A/C 的完整贮藏，确认默认弹出拒绝且 B 不丢，并覆盖显式恢复 index、普通弹出、冲突、未跟踪文件及 pack-refs 删除拒绝。范围与剩余限制见下文。 |
| DW-03.15 | 子模块、LFS、Git Flow、签名验证、GitHub 通知 | 明确的扩展及工具约束 | 待迁移 |
| DW-03.16 | 本地/共享忽略、路径复制、外部 Diff | 变更树、修订详情 → 复制路径 | 部分。工作区、暂存区、分组目录和修订文件可复制相对路径或完整路径。勾选行按列表顺序复制该区仍在列表中的全部勾选项（包括筛选隐藏项），未勾选行只复制自身。复制仅生成文本，不检查历史文件是否仍存在。不含多目录或多修订文件选择，忽略编辑及外部 Diff 待迁移。 |

### DW-03.1 Git 创建与克隆范围

- 工作区菜单和空状态提供中英文入口，审阅弹窗沿用应用主题。初始化目标必须为空。克隆仅接受所选父目录下尚不存在的单一名称。准备阶段核实目录身份和输入，不访问 HTTPS 来源。HTTPS 确认固定 URL，服务器当时提供的引用在执行时读取，未固定到预先审阅的提交。
- 本地 bare 来源必须单独通过目录选择器授权。准备时记录目录身份及 Git 配置、HEAD、对象和引用的摘要，执行时核对后从私有副本克隆，Git 仅使用应用生成的 bare 配置。支持标准 SHA-1、普通引用和对象文件。单文件上限 128 MiB，合计上限 512 MiB，最多检查 16,384 个对象和引用目录条目。来源链接、共享文件、alternate、shallow 和带扩展配置的 bare 仓库不支持。
- Git 子命令使用清理后的环境，禁用凭据助手、交互、hooks、重定向、递归子模块及未授权协议。HOME、USERPROFILE、XDG_CONFIG_HOME 等指向每次操作的空目录，NETRC 指向其中不存在的文件，临时文件也留在应用暂存区。Unix 暂存区以 0700 为权限上限创建。只支持 Git 自带的 smart HTTPS 传输，通过无限深度请求拒绝可读取 HTTP alternates 的 dumb HTTP，并拒绝发布浅克隆。文件传输仅指向隔离的本地 bare 副本。
- 创建命令的执行与输出共用 30 秒上限。Unix 在回收 Git 主进程前向其专用进程组终止命令和助手，Windows 在恢复挂起的 Git 进程之前将其加入禁止脱离、句柄关闭即终止的 Job。进程控制建立失败或执行、输出超时均阻止发布。Windows 外层 Job 限制可能导致无法运行创建命令。Unix 进程组覆盖正常继承组的 Git 助手，依赖受控 Git 程序在组内运行，应用被强制终止时无法保证清理。
- 检出完成后及调用原生排他重命名前复核确认期限。发布使用核对过的目录句柄，已有文件或目录均受保护。暂存区与目标需位于同一支持排他重命名的文件系统。最终期限检查与进入系统调用之间仍有调度间隔。最终路径检查后外部进程仍可移动所选目录，句柄可防止写入替换目录，工作区打开前会再次核对身份。
- 旧版的非空目录初始化、向已存在空目录克隆、独立连接测试、SSH 和密钥／凭据处理未迁移。默认检出拒绝链接、子模块、保留或冲突路径。HTTPS 实际连接和桌面浅色／深色冒烟待验证。
- 新增 Rust 隔离夹具及前端和 IPC 契约用例源码，覆盖初始化、标准 bare 克隆、状态与日志、无授权执行、重放／过期、目录替换、名称冲突、链接和来源变化。创建返修补充 Git 环境与 Unix 暂存权限、命令及输出超时后的助手退出、暂存完成后过期拒绝发布的回归源码。本工作树仅进行静态审阅和 Git 检查，各平台的构建和回归测试由远程 CI 验证。

贮藏文件操作每次最多确认 256 个普通文件。链接、特殊文件、存在冲突的工作树以及占用恢复路径的文件会被拒绝。当已有暂存内容但工作树与 HEAD 完全一致时，Git 的限定路径全量贮藏可能在保存条目后报告空补丁错误。此场景用 Git 原生全量贮藏建立弹出回归夹具。比较补丁沿用基线与贮藏提交工作树之间的差异，未跟踪文件与仅暂存变更的独立补丁仍缺失。弹出与删除最顶部条目要求普通松散引用，打包引用作为顶部或最后一项的删除路径仍缺失。应用和弹出关闭重命名检测来限制更新路径。编辑日志持有 Git 的引用和日志锁，首条删除的两文件更新在可处理的引用写入失败时尝试回滚；进程中断恢复与外部进程并发改动工作文件仍待验证。

## DW-04 SVN

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-04.1 | 检出、状态树、忽略项、仓库分支显示 | `repository_status`、`repository_ignored_paths` | 部分。临时 SVN 验证状态、工作副本相对 URL，以及按真实属性查询忽略项并隐藏旧私有目录。检出 UI 待迁移。 |
| DW-04.2 | 批量加入、选中提交、撤销、标记已解决、删除未跟踪 | `prepare_write`、`execute_write` | 部分。临时 SVN 真实加入、提交、还原及双工作副本冲突后保留手工内容并标记已解决通过，未选文件保留。删除未跟踪待迁移。 |
| DW-04.3 | 查看/分配/移出变更列表、svn:ignore | `svn_changelists`、`svn_path_info`、`prepare_write`、`execute_write` | SVN 菜单独立浏览本地列表，按名称切换、筛选路径及复制，包含无改动成员；不连接远端，详细状态 XML 上限 6 MiB，超限不返回部分列表。普通状态树只显示变更，可分配及移出所选受控变更文件。设置与删除根目录忽略属性，可单独预览和提交根属性。临时 SVN 验证列表变更、拒绝过期确认及文件修改不随根属性提交；现有 Windows、Linux x64、Linux ARM64 和 Intel macOS Rust 夹具已在远程 CI 通过，Linux x64 UI smoke 也已通过。这四个平台的无签名包检查也已通过，Apple Silicon 因托管容量不足未运行。 |
| DW-04.4 | 历史搜索、修订详情、选中路径历史、版本 A/B | `repository_history`、`revision_details` + 版本比较 | 部分。SVN 历史、文件及变更树目录历史、修订详情及具体修订 Diff。临时 SVN 验证字面目录、拒绝越界、文件路径日志与修订变更文件。 |
| DW-04.5 | 检查远端、更新整个工作副本或所选路径 | `svn_remote_status`、`prepare_write`、`execute_write` | 远端检查列出待更新路径、修订和本地修改标记。保留 1–16 个干净受控文件的更新入口。整工作副本更新有独立动作，可输入较新的数字修订或审阅远端检查返回的修订。审批列出当前与目标 URL、固定修订、添加、删除、修改及属性变更，有效 120 秒且仅可使用一次。Rust 执行前重算计划，核对工作区、工作副本与管理元数据身份、账号版本、完整本地状态和内容、仓库根和 UUID、目标版本、待更新内容及路径。CLI 非交互、忽略 externals、冲突延后处理。新增双工作副本夹具待 CI 执行。 |
| DW-04.6 | 浏览仓库目录、筛选、URL、文件另存、切换分支 | `svn_list`、`svn_file_preview`、`save_export`、`prepare_write`、`execute_write` | 固定修订浏览、筛选、查看 URL、预览及另存。可从浏览到的目录发起切换，Rust 重建同源同根同 UUID 的目标，验证固定 peg 与共同祖先，并保留 SVN 自身的祖先检查。两种整工作副本操作仅支持干净、完整、单一修订的工作副本和可移植 ASCII 路径。允许安全范围内的普通未跟踪或忽略项，拒绝遮挡、目录替换、混合修订、稀疏或已局部切换的工作副本、锁、链接、特殊节点、挂载及未经支持的 SVN 属性（包括 externals、特殊节点属性和内容转换）。上限为每棵树 512 项、每个文件 16 MiB、每次内容扫描 128 MiB、路径深度 48、每段路径 255 字节，并限制历史和命令输出。超限拒绝。执行后校验本地结果并刷新状态。应用内写操作互斥，最后一次校验到 SVN 写入间仍有外部进程竞态。新增切换、固定版本与拒绝路径风险的临时仓库夹具待 CI 执行。 |
| DW-04.7 | 信息与属性、锁定/解锁、清理 | `svn_path_info`、`prepare_write`、`execute_write` | 已实现旧菜单所列的普通锁操作与清理。普通锁批准固定文件修订、仓库身份、本地内容与锁状态。双工作副本验证拒绝他人持锁、锁更换导致批准过期、特殊文件名和未选文件保留。确认清理后临时夹具的本地修改和未跟踪文件保持原样。 |
| DW-04.8 | 所选修订反向合并、试运行及确认 | 修订详情 → `prepare_write`、`execute_write` | 部分。受控文本文件的最后修改修订可执行单文件反向合并，确认显示真实试运行结果和补丁。临时双工作副本验证含 `@`、`%` 的文件、拒绝新增修订及过期批准、未选文件和仓库修订保持原样。整修订、属性变更和后续修订上反向合并早期修订待迁移。 |
| DW-04.9 | 文件导出、工作副本及修订补丁、打开与复制路径 | SVN 读取 + `save_export` | 部分。支持当前文本补丁另存及仓库浏览中的选中文件另存。工作副本变更、分组目录和修订文件可复制相对路径或完整路径，工作副本根 `.` 对应本地仓库根目录。桌面打开待迁移。 |

## DW-05 差异和预览

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-05.1 | 单栏、左右、原始、复制、F7、专注、编码切换 | `repository_diff` + 虚拟化差异视图 | 支持整份复制，单栏按行号和 Shift 选择范围，左右布局可分别复制所选侧。复制范围可跨虚拟窗口。差异显示可切换自动、UTF-8、UTF-16/32 及 GB18030，重新读取时核对原差异摘要。暂存、还原及补丁导出继续使用原始差异。 |
| DW-05.2 | UTF-8/BOM、UTF-16/32、GBK/GB18030 文本回退 | `repository_preview` 有界双端文件读取 | 部分。双端文件查看支持自动或显式编码及整份文本复制。无 BOM 自动识别仍有限。Git/SVN 输出二进制提示时，可改用双端文件预览读取原文件。 |
| DW-05.3 | 并排、叠加、擦拭、高亮、DDS/LFS | 有界解码为 PNG 缩略图 + React 比较 | 部分。PNG/JPEG/GIF/BMP/WebP/DDS 的静态预览，双图提供四种模式。Git LFS 指针保留文本，实际 LFS 对象取用待迁移。桌面视觉待验。 |
| DW-05.4 | DOCX/ODT/ODS/ODP、XLSX、PPTX/PDF | 有界 ZIP/XML 提取、PDF 外部预览 | 部分。DOCX、PPTX、ODT、ODP 提取段落，PPTX 按幻灯片 XML 分组。XLSX 显示稀疏单元格、共享字符串、内联值与已有公式缓存，ODS 显示带表名的单元格和有限重复项。双端文件预览可交给系统关联应用打开校验过的 PDF 副本。PDF 内嵌渲染、逐页文本比较、Office 样式、图表与公式计算待迁移。 |
| DW-05.5 | ZIP、7z、RAR、TAR、GZ、BZ2、XZ 及容器别名 | 流式目录与受限解压 | 部分。ZIP/容器逐项显示，最多 1024 条。GZ、BZ2、XZ 按连续成员拼接，计算完整逻辑数据的长度和 SHA-256，支持同一 TAR 的文件正文跨成员。TAR 最多展示 1024 条，对展示的普通文件计算 SHA-256，截断后仍有界读完压缩流。所有成员合计最多解压 32 MiB，XZ 解码器内存上限 16 MiB；损坏后段或超限回退二进制。多成员回归已随 `5741685` 的四平台 Rust 测试通过，Apple Silicon 未运行。RAR4/5 单卷普通归档校验目录头 CRC 并使用偏移跳过载荷，不解压或打开条目路径，条目 CRC 来自归档头，不代表已核验内容。RAR4 支持 UTF-8 和带差分编码的 Unicode 名称，最多展示 1024 条；不支持的头部或名称回退到二进制预览。7z、旧代码页名称、加密目录、RAR 分卷、GNU sparse 及多个独立 TAR 拼接后的完整目录待迁移。 |
| DW-05.6 | 二进制前 4 KiB、每侧 2/16 MiB、摘要、取消/过期 | 有界双端读取及请求状态隔离 | 部分。单侧读取最多 16 MiB，文本 2 MiB，二进制前 4 KiB，计算全量摘要。双端预览在前端串行读取，跳过过期排队请求并丢弃过期结果。已经启动的后台读取和解码仍会运行到完成，真机内存待验。 |

Office 单个 XML 最多读取 512 KiB，每侧累计 2 MiB。结构化展示每侧最多 32 节、128 KiB 文本和 4096 项，每表最多 256 行、32 列，超限提示截断。外部 PDF 预览沿用仓库路径校验和单侧 16 MiB 限制，仅接受带 PDF 文件名及识别标记且摘要仍匹配的一侧。每会话最多保留 8 份应用临时副本，正常退出时尝试清理。系统关联应用负责渲染，异常退出或阅读器占用文件时可能留下临时文件。

## DW-06 AI 审查

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-06.1 | 服务、协议、模型、密钥、模型列表、Token 设置 | AI 配置档案、系统密钥库、显式查询模型 | 支持最多 16 个档案，含 OpenAI-compatible Chat Completions、OpenAI Responses、Anthropic Messages 与 Gemini GenerateContent。设置上下文、每批最大输出和估算输入、任务估算总量、批次数、每批 JSON 字节上限和协议适用的推理强度。旧 Tauri 单档案及历史可读。Gemini 请求路由和认证用 loopback 验证。模型列表只读取首个响应页。实时服务、系统密钥库写入验收及旧 WPF Gemini 凭据导入待验或迁移。 |
| DW-06.2 | 文件/文件夹/提交/暂存区送审及排除 | `prepare_ai`、`legacy_exclusions` | 部分。支持已有的工作区、暂存区和固定 A/B 范围，以及在 AI 面板组合最多 12 个 Git 提交和 64 个文件差异。逐个按实际父提交比较，合并提交可选父提交，根提交以空树为基线。临时 Git 夹具覆盖根提交、跳过中间提交、排除工作区草稿及拒绝错误父提交。SVN 修订组合和独立菜单待迁移。 |
| DW-06.3 | 接收方、模型、原始范围、批次/Token、二次确认 | 绑定档案、凭据版本、工作区、范围、预算和发往服务的正文 | 已实现所支持范围。审批显示完整请求地址、协议、模型、正文、批次、估算输入和预留输出。loopback 覆盖准备、过期、配置变更、工作区切换及重放拒绝，确认仅发送核对过的正文。HTTP 仅接受数字回环地址，HTTPS 服务直接连接且不跟随重定向。 |
| DW-06.4 | 审查结果、严重程度、重试/取消、导出 | 结构化发现、`pause_ai`、`cancel_ai`、`save_export` | 支持五级严重程度、位置和修复建议。历史和导出保留纯文本读取，结构化 Markdown 对模型提供的标记作转义。可等当前批次完成后暂停，也可中止本地进行中的请求。已完成批次持久化，可按相同范围和设置重新批准后继续。模型列表查询使用单次请求超时。 |

## DW-07 代码报告

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-07.1 | 多项目 A/B、排除规则、采集并查看证据 | 跨仓库固定版本、明确路径范围及已采集证据，`legacy_exclusions` | 部分。多个仓库固定 A/B、按文件排除、读取旧报告排除规则、选取已采集证据及确认页审阅原文。Git 夹具证实排除未选正文，SVN 夹具验证修订文件枚举。 |
| DW-07.2 | 复用验证、批次令牌预算及续跑 | 经确认报告、证据长度及 SHA-256、批次持久化、暂停和中止 | 已实现所支持范围。临时仓库覆盖证据采集、复用和长度或摘要损坏拒绝。loopback 覆盖暂停、进程重启后续跑、第二批 HTTP 失败及中止部分响应。Token 以 UTF-8 字节和固定开销估算，另按 JSON 字节数分批。精确供应商 tokenizer 和实际账单配额待迁移。 |
| DW-07.3 | 比较范围/改动内容/QA、历史、Markdown 另存 | 验证 JSON 字段、本地合并、`save_export` | 将已完成批次按比较范围、模块归纳和 QA 场景合并，去重后可从历史查看并另存 Markdown。无效或截断的响应显式失败。旧文本结果仍可读和导出，旧文本格式的未完成任务需按新结构重新准备。另从设置导入的 WPF 报告副本在旧版归档中查看，不参与续跑。 |

中止会关闭本地进行中的请求并阻止后续批次。已到达服务端的正文与计费由服务方处理。旧版 WPF 多模型目录元数据、Gemini 的旧凭据导入、当前桌面深浅主题的交互验收均未覆盖。

服务基础地址包含 API 版本。OpenAI-compatible 在基础地址上追加 `chat/completions` 或 `responses`，使用 Bearer 认证。Anthropic 追加 `messages`，使用 `x-api-key` 和 `anthropic-version`。Gemini 原生 API 通常使用 `/v1beta`，追加 `models/{id}:generateContent` 并使用 `x-goog-api-key`。模型枚举统一追加 `models`，Gemini 从 `models` 数组提取支持 `generateContent` 的模型 ID。

## DW-08 更新及打包

集成基于客户端 `701e3ed7c2584f96259d68ee102bffa958d1d57d` 与分发 `929ca8e1e7ff25037de923b1a4240bffd9ce58a9`。根包版本、前端构建入口、Tauri 版本覆盖及 `--locked` 参数转发与 Windows Release 命令一致。离线分发脚本 10 项测试通过，使用分发脚本生成的 v0.2.11 覆盖配置完成 Windows x64 无签名 `--no-bundle` 构建。

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-08.1 | 检查更新 / 正式与预览渠道、回退保护 | latest.json / preview.json + 平台架构校验 | 部分。Release/Preview 持久化，离线测试覆盖包型、渠道、拒降级和来源。真实渠道检查待验。 |
| DW-08.2 | 签名下载/安装、旧 Windows ZIP/校验清单边界 | Tauri v2 更新验证、缺信任材料关闭安装 | 阻塞。使用 Tauri updater 签名、可信签名版本校验及固定资产来源。缺受信公钥，检查、下载、安装禁用；签名安装未验。 |
| DW-08.3 | Windows NSIS/MSI，macOS DMG，Linux AppImage/DEB | 应用配置、依赖锁、分发脚本及真机验收 | 部分。集成工作树的 Windows x64 Release exe 已生成。既有分支已核验无签名 NSIS/MSI 和许可证资源。本轮未重建安装包或运行 CI，合并基线的包内容、安装/卸载及 macOS/Linux 真机与产物待验。 |

## DW-09 界面、性能与验证

| 编号 | 旧入口或验收粒度 | 新调用或边界 | 状态及证据 |
| --- | --- | --- | --- |
| DW-09.1 | 旧截图密度、深浅主题和语言 | 统一 React 布局与控件 | 部分。深浅/系统主题和中英界面，先前在 Windows 隔离桌面验证两种主题及偏好恢复。本轮用静态生产页面和 Mock IPC 验证深色中文弹出确认（取消）和浅色英文应用确认（提交），对话正文对比度为 12.63:1 和 14.82:1。贮藏对话框的真实 WebView2 和旧 WPF 仓库布局截图对照待验。 |
| DW-09.2 | 应用内设置、选择、另存、确认、错误与上下文菜单 | 有界 Rust 授权 + 主题化控件 | 部分。应用内选择目录、设置、写入确认、补丁/Markdown 另存和错误。Git 菜单可进入贮藏、冲突和历史操作对话框，历史确认展示仓库、分支、当前 HEAD、完整目标提交、受控路径范围及硬重置丢失提示。路径行支持右键或「…」打开主题化复制对话框，剪贴板写入失败时在框内提示。完整上下文菜单待迁移。 |
| DW-09.3 | F5/F7/Ctrl+F、平台快捷键及焦点 | React 和窗口事件 | 部分。F5、F7、Ctrl/Cmd+F。路径行聚焦时 Ctrl/Cmd+C 复制相对路径，加 Shift 复制完整路径；有文本选区时保留正常复制。Esc 关闭路径对话框并恢复触发按钮焦点。其余平台键盘流程待验。 |
| DW-09.4 | 长列表、预览内存限制、取消与过期隔离 | 有界读入、虚拟化、无头用例 | 部分。差异 DOM 窗口化、部分列表分批及 CLI 限制；内存实测和取消待做。 |
| DW-09.5 | CSP、最小 capabilities、无通用 shell/fs/network 桥 | Tauri 配置及命令边界用例 | 部分。仅注册的应用命令、每窗 capabilities 与 CSP。冲突编辑和 Git 历史操作只接受仓库绑定的相对路径及完整对象 ID，拒绝链接、特殊文件、任意参数、shell 拼接，并以一次性确认快照隔离并发、过期或重放状态。外部 CLI 并发目录替换等仍需加固。 |
| DW-09.6 | 前端、Rust、Windows Release、三平台打包、真实临时 Git/SVN | 锁定还原、自动测试、构建及隔离验收 | 部分。早期核心迁移版本通过 `pnpm typecheck`、`pnpm test`（4 项）、`pnpm build`、`cargo test --locked`（68 项，含 Git 历史成功、冲突与保护夹具）、绝对路径 `D:\Scoop\apps\rust\1.100.1\bin\cargo-fmt.exe --all -- --check`、`D:\Scoop\apps\rust\1.100.1\bin\cargo-clippy.exe --locked --all-targets -- -D warnings` 及 Windows x64 `pnpm tauri build -- --ci --no-sign --no-bundle`。Rust 使用临时 Git/SVN 与 Mock 数据。隔离 Edge Mock UI 在禁用扩展的测试副本中通过中英文深浅主题确认流程。真实 WebView2 冒烟、CI 矩阵和安装器验证待完成。 |

归档集成版通过 `pnpm build`、`pnpm test`（8 项，含协议、Rust 注册、构建清单和本地主窗口权限一致性检查）、离线 `cargo check` 和严格 Clippy。无头 Edge 的深色中文、浅色英文场景均验证了贮藏确认和旧报告导入目标、显式确认、翻页、摘要传递和纯文本预览。此处用的是 Mock IPC，不是实际桌面权限验证。

路径复制集成版（`6cd46fb`）通过 `pnpm build`、`pnpm test`（14 项）、Rust 格式检查、严格 Clippy、`cargo test --locked --offline`（90 项，含 9 项迁移测试，无忽略项）及 `scripts/tests/test_tauri_release.py`（10 项）。使用 Rust 1.100.1 离线构建 Windows x64 Release 可执行文件成功（`--no-bundle --no-sign`），未运行安装器或验证正式签名。

无头 Edge 的上述两组主题和语言使用页面内模拟剪贴板验证 Git/SVN 路径、选中与未选中行、目录、暂存区、快捷键、文本选区、拒绝写入、修订详情内 Esc 与焦点恢复，并回归点击预览、双击暂存与取消暂存的确认和取消。未读写系统剪贴板，真实 WebView 对剪贴板 API 的支持待验。

在仓库根目录运行 `pnpm build` 后，使用 `node scripts/tests/stash_ui_smoke.mjs "<Chromium 可执行文件>"` 复验。脚本只在回环地址提供页面和 Mock IPC，每次使用独立临时浏览器配置，禁用扩展并选取空白页面，结束后清理该配置。
