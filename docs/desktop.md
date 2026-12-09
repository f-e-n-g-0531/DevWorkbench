# Windows 桌面交付

## GitHub CI 和正式发布

GitHub Actions 在主分支推送、拉取请求和版本标签上运行 Windows x64 Release 构建、任务宿主验收和桌面冒烟。发布标签使用 `vX.Y.Z`，须与 `Directory.Build.props` 的版本一致。将正式发行说明写入附注标签并推送后，标签上的测试通过才会发布受测的 Windows x64 ZIP 和 `SHA256SUMS.txt`。 [工作流](../.github/workflows/windows.yml)

## 构建、联合发布和验证

在 Windows 干净检出的仓库根目录使用 PowerShell、.NET 10 SDK 和对应架构的 .NET 10 Desktop Runtime。运行发布脚本时使用新的输出目录。`-DotNet` 可指定本地 SDK 的 `dotnet.exe`。

```powershell
dotnet restore DevWorkbench.slnx
dotnet build DevWorkbench.slnx -c Release --no-restore
./scripts/Publish-Windows.ps1 -OutputDirectory artifacts/publish/win-x64

& ./tests/DevWorkbench.Acceptance/bin/Release/net10.0-windows/DevWorkbench.Acceptance.exe `
  artifacts/publish/win-x64/host/DevWorkbench.TaskHost.exe `
  tests/DevWorkbench.TestHost/bin/Release/net10.0-windows/DevWorkbench.TestHost.exe `
  artifacts/acceptance

& ./tests/DevWorkbench.DesktopSmoke/bin/Release/net10.0-windows/DevWorkbench.DesktopSmoke.exe `
  artifacts/publish/win-x64 artifacts/desktop-smoke
```

发布目标是框架依赖式目录。根目录包含 `DevWorkbench.Desktop.exe`、客户端程序集、MIT 许可证及第三方声明。`host/` 包含 `DevWorkbench.TaskHost.exe`、SQLite 托管及原生运行文件和许可。应用从自身目录定位宿主，因此可以整体移动。启动命令如下。

```powershell
& ./artifacts/publish/win-x64/DevWorkbench.Desktop.exe
```

应用和宿主默认使用 `%LOCALAPPDATA%\DevWorkbench`。桌面支持 `--data-root <本地绝对路径>` 以使用独立数据目录。桌面在同一目录原子写入 `desktop-workspace-id.txt`，启动时从宿主按原 ID 重开。宿主保存 SQLite 和证据索引。可用、缺失、已替换和无法访问的工作区保留各自身份，并可查看对应历史任务。

## 桌面行为和下游接入

- 左上「工程台」菜单用于打开和重开工作区、刷新及重连宿主。「快速打开工作区」可按路径搜索最近使用的目录。顶部的五个业务标签共用当前工作区。
- 「版本变更」发现工作区根目录和一级子目录中的 Git/SVN 仓库。顶部仓库标签和右上角选择器同步切换仓库，应用记住每个工作区的选择。「刷新」重新发现仓库，并更新当前视图。对应的 `git.exe` 或 `svn.exe` 从 PATH 获取。
- 「工作区变更」可查看 Git 暂存区、工作树、未跟踪文件及冲突，以及 SVN 工作副本改动。文件按目录展开，差异默认显示行内对比，可切换左右对照或补丁。
- Git 提交在「待暂存」和「已暂存」之间逐文件或多选操作。修改过的文本文件也可按行或按块暂存和取消暂存。填写提交标题和正文后，点击「提交」将当前暂存区提交到本地。勾选「修订上次提交」可以更改最后一次提交及其说明。SVN 在文件列表选中要提交的路径后点击「提交到 SVN」。未跟踪的 SVN 文件可先加入版本控制。
- Git 工具栏可切换和管理本地分支、建立远端跟踪分支、管理远端、获取、拉取、推送、保存及恢复贮藏。拉取默认仅快进，也可选择变基。Git 历史中的「所选提交」提供检出、拣选、撤销、提交文件树和交互式变基。变基可重排、重新命名、压缩或移除线性区间里的提交。提交图和左侧引用列表包含最近的贮藏。
- Git 冲突视图展示共同基准和索引中的两个版本，可选择其中一侧、保留工作文件或编辑 UTF-8 工作文件作为解决结果。Git 文件树按选中提交读取文件内容、文件历史或逐行追踪。可从引用日志选择过去的提交并恢复为新分支。
- 「工程台 → Git 仓库」可初始化或克隆并打开目标目录。Git 工具栏也可初始化、更新和同步子模块，调用本机 Git LFS 管理跟踪模式或拉取内容，并使用 Git 配置的签名工具签名和验证提交。常见栅格格式支持并排与叠加预览。

- Git「全部提交」以提交拓扑图展示本地引用可达的记录，可从左侧选择本地分支、远端跟踪分支或标签。选中记录可切换「提交」「变更」「文件树」。合并提交可选择父提交，文件列表和差异随基准更新。SVN 历史按仓库修订读取。两种历史都先显示 100 条，可继续载入至 1,000 条。
- 「比较版本」支持在历史多选两条记录后预填比较端点。Git 可输入提交、分支或标签，比较时固定为提交 ID。SVN 可输入两个修订号。对话框可交换基准和目标，确认后在原文件差异区浏览。
- 历史页的 `Ctrl+F` 可按提交说明或作者搜索。Git 搜索当前所选引用的历史，SVN 筛选已载入的修订范围。文件列表支持按路径筛选，左右差异可用 `F7` 和 `Shift+F7` 跳转差异块。
- 界面可见时周期检查本地宿主连接。普通关窗后独立宿主继续运行。下次打开桌面时恢复上次的窗口位置、大小和最大化状态。
- 后续入口通过 `DevWorkbench.Client` 及 `DevWorkbench.Core` 共用工作区、任务与证据契约。版本变更采集器可登记固定 Git/SVN 端点及正文哈希。代码审查和发布报告通过同一快照 ID 引用正文。接入和处理器注册见[任务宿主接入文档](task-host.md)。

### Fork 对齐范围

Git Flow 菜单调用 PATH 中的 Git Flow 扩展。GitHub 通知使用 GitHub CLI 当前会话，可查看最近 50 条未读通知、打开对应页面和标为已读。「快速打开工作区」支持自定义分组，可查看根目录和一级子目录的仓库统计。SVN 历史按工作副本与仓库修订浏览。

## 冒烟范围

桌面冒烟需要可访问的 Windows 交互会话，在同一用户和权限级别运行。它用 UI Automation 驱动实际发布的 WPF 窗口和系统目录选择器，并通过命名管道核对持久化的工作区身份。它使用 PATH 中的 `git.exe`、`svn.exe`、`svnadmin.exe` 与 `svnlook.exe` 创建本地测试仓库并核对提交范围。每轮保留独立目录供复核。工具失败时返回非零退出码。

人工 UI 检查可用 `--data-root` 启动隔离桌面。选择两个真实目录，从「工程台 → 最近工作区」选回第一个目录，记录窗口显示的 ID。关闭并重新打开同一桌面，检查路径和 ID。依次切换五个顶部标签，检查共享工作区。可移动一个已登记目录，再从最近工作区菜单重开以检查缺失。随后在旧位置创建新目录，可复现已替换状态。

## 阶段二实测记录

2026-12-09 在 Windows 11 Pro 23H2 x64（22631.3155）、PowerShell 7.6.7、.NET SDK 10.0.300、系统 .NET 10.0.11 Desktop Runtime 和活动控制台会话 1 上完成验证。源码通过 `git archive` 解压到工作树内新建的 `artifacts/v2-ed89ad37/source`，其中没有先前的 `bin` 或 `obj`。在该源码根目录执行以上命令，还原和构建使用 `artifacts/sdk/dotnet.exe` 的绝对路径，发布使用 `-DotNet` 指定同一 SDK。实跑输出分别为 `../publish`、`../acceptance` 和 `../smoke`。

| 检查 | 实测结果 |
| --- | --- |
| 还原、Release 构建和 win-x64 联合发布 | 全部通过。构建 0 警告、0 错误。发布布局包含两程序、`host/e_sqlite3.dll`、MIT 和第三方许可。 |
| 核心验收 | 8 组真实 IPC／SQLite 检查通过，覆盖任务生命周期、单实例、重启、共享快照、正文缺失及哈希不符。 |
| 发布版 WPF 与生产宿主 | 通过。WPF 启动独立宿主，五项入口共享任务空状态。原生对话框切换两个真实目录。最近列表和应用重开恢复原 ID。缺失、替换及拒绝访问可识别。普通关窗保留宿主，断连后用原 ID 重连。 |
| 发布版 WPF 与显式测试宿主 | 通过。按原 ID 查看 37% 进度、发出取消、导出字节一致的证据、强制终止后重连显示结果未知、连续切换后只显示当前工作区记录。 |

生产冒烟在 `artifacts/v2-ed89ad37/smoke/desktop-da87037e749c48f29904960fe0f56d0e` 创建 `first workspace` 和 `second workspace`。观察到的原始工作区 ID 分别为 `c6302385-f685-44b3-913b-150f37498370` 与 `16a78d99-3d5e-4317-a83a-a380f41df293`。

独立人工视觉检查、资源管理器定位按钮、Windows ARM64、独立 Windows 账号与远程连接拒绝实机试验均未执行。最终安装包在无需 DSH 的 Windows 上联合验收五个业务入口，属于产品阶段。
