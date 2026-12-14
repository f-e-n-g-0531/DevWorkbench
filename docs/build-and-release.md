# Windows 构建、验证与发布

[返回首页](../README.md) · [桌面使用指南](desktop.md) · [GitHub Actions 工作流](../.github/workflows/windows.yml)

## 本地构建

在 Windows 上安装 PowerShell 7、.NET 10 SDK 和目标架构的 .NET 10 Desktop Runtime。在仓库根目录执行以下命令。

```powershell
dotnet restore DevWorkbench.slnx
dotnet build DevWorkbench.slnx -c Release --no-restore
./scripts/Publish-Windows.ps1 -RuntimeIdentifier win-x64 -OutputDirectory artifacts/publish/win-x64
```

[构建脚本](../scripts/Publish-Windows.ps1)生成框架依赖式目录。输出目录必须为空或尚未创建。可用 `-DotNet` 指定 SDK 中的 `dotnet.exe`。构建 32 位程序时将运行时标识和输出路径中的 `win-x64` 换成 `win-x86`。

运行 `artifacts/publish/win-x64/DevWorkbench.exe`。主程序从相邻的 `host/` 查找任务宿主和 SQLite 原生库。移动程序时保留完整目录，包括 [AGPL 第 3 版全文](../LICENSE)、[第三方声明](../THIRD-PARTY-NOTICES.md)和 `licenses/`。本地构建不会创建 GitHub 发行版。

## 发布前验证

标签工作流在两个架构上执行宿主验收和桌面冒烟。需要本地复现时，先完成上面的构建，并确保 `git.exe`、`svn.exe`、`svnadmin.exe` 和 `svnlook.exe` 可从 PATH 运行。桌面冒烟需要 Windows 交互会话。

```powershell
& ./tests/DevWorkbench.Acceptance/bin/Release/net10.0-windows/DevWorkbench.Acceptance.exe `
  artifacts/publish/win-x64/host/DevWorkbench.TaskHost.exe `
  tests/DevWorkbench.TestHost/bin/Release/net10.0-windows/DevWorkbench.TestHost.exe `
  artifacts/acceptance

& ./tests/DevWorkbench.DesktopSmoke/bin/Release/net10.0-windows/DevWorkbench.DesktopSmoke.exe `
  --isolated artifacts/publish/win-x64 artifacts/desktop-smoke
```

两项检查均以退出码 0 表示成功。宿主验收通过真实命名管道验证工作区身份、并发启动、任务、证据、重启和快照完整性。桌面冒烟的 `--isolated` 参数将测试窗口放到独立桌面。应用的 `--data-root` 参数只隔离用户数据。

## 版本与渠道

版本号来自 [Directory.Build.props](../Directory.Build.props) 的 `Version`，不含前缀 `v`。不兼容变更提升主版本，新增功能提升次版本，修复提升修订号。同一目标版本的预览编号从 1 递增。

| 触发条件 | 工作流行为 |
| --- | --- |
| Pull Request 或推送到 `main` | 还原依赖并构建解决方案 |
| 推送 `vX.Y.Z-preview.N` | 验证版本，构建并测试 x64 和 x86，发布 GitHub Pre-release，不设为 Latest |
| 推送 `vX.Y.Z` | 同样验证两个架构，发布正式版 |

## 发布顺序

1. 更新版本号，将发布所需的源码、文档及版本变更一起提交。先将分支推送到 GitHub，确认远端分支包含目标提交。
2. 在该提交上创建附注标签。标签名必须是 `v` 加上完整版本号，标签附注用作发行说明。随后单独推送该标签。
3. GitHub Actions 校验分支可达性、版本和架构，运行验收及冒烟。两个架构都通过后，发布任务复核 SHA-256 并创建发行版。

Preview 和 Release 都由 GitHub Actions 发布。每次发行包含 `DevWorkbench-<标签>-win-x64.zip`、`DevWorkbench-<标签>-win-x86.zip` 和 `SHA256SUMS.txt`。对应版本的源码及构建脚本可从同一标签取得。
