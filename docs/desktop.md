# Windows 桌面交付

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
  artifacts/publish/win-x64 artifacts/desktop-smoke `
  tests/DevWorkbench.TestHost/bin/Release/net10.0-windows/DevWorkbench.TestHost.exe
```

发布目标是框架依赖式目录。根目录包含 `DevWorkbench.Desktop.exe`、客户端程序集、MIT 许可证及第三方声明。`host/` 包含 `DevWorkbench.TaskHost.exe`、SQLite 托管及原生运行文件和许可。应用从自身目录定位宿主，因此可以整体移动。启动命令如下。

```powershell
& ./artifacts/publish/win-x64/DevWorkbench.Desktop.exe
```

应用和宿主默认使用 `%LOCALAPPDATA%\DevWorkbench`。桌面支持 `--data-root <本地绝对路径>` 以使用独立数据目录。桌面在同一目录原子写入 `desktop-workspace-id.txt`，启动时从宿主按原 ID 重开。宿主保存 SQLite 和证据索引。可用、缺失、已替换和无法访问的工作区保留各自身份，并可查看对应历史任务。

## 桌面行为和下游接入

- 五个入口切换时共用当前工作区和任务中心。各入口显示业务功能尚未实现。生产宿主的 `TaskKinds` 为空，任务中心显示实际空状态。
- 界面可见时周期读取当前工作区任务页，并更新打开的活动任务详情。切换工作区立即使旧查询结果失效。详情按原任务 ID 查询，取消向宿主发请求。断连后显式重连并查原 ID，宿主中断状态显示结果未知。
- 证据列表按任务 ID 获取。保存时由宿主校验内容，桌面把通过校验的字节写到所选位置，并可在资源管理器定位保存文件。普通关窗停止窗口轮询，独立宿主继续运行。
- 后续入口通过 `DevWorkbench.Client` 及 `DevWorkbench.Core` 共用工作区、任务与证据契约。版本变更采集器可登记固定 Git/SVN 端点及正文哈希。代码审查和发布报告通过同一快照 ID 引用正文。接入和处理器注册见[任务宿主接入文档](task-host.md)。

## 冒烟范围

桌面冒烟需要可访问的 Windows 交互会话，在同一用户和权限级别运行。它用 UI Automation 驱动实际发布的 WPF 窗口和系统目录选择器，并通过命名管道核对持久化身份和任务记录。前两个参数运行生产宿主用例。第三个参数显式启用独立测试宿主用例，测试宿主从构建目录启动并使用单独的数据目录。每轮保留独立目录供复核。工具失败时返回非零退出码。

人工 UI 检查可用 `--data-root` 启动隔离桌面。选择两个真实目录，在最近列表选回第一个目录，记录窗口显示的 ID。关闭并重新打开同一桌面，检查路径和 ID。依次选择五项导航，检查占位状态和共用任务中心。可移动一个已登记目录，再从最近列表重开以检查缺失。随后在旧位置创建新目录，可复现已替换状态。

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
