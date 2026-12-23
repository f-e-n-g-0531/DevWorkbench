# Windows 构建、验证与发布

[返回首页](../README.md) · [桌面使用指南](desktop.md) · [代码结构](architecture.md) · [GitHub Actions 工作流](../.github/workflows/windows.yml)

本文面向项目贡献者和发布维护者。普通用户无需从源码构建，直接从[发行页](https://github.com/f-e-n-g-0531/DevWorkbench/releases)下载 ZIP 即可。

## 流程概览

1. 安装本地构建依赖并还原解决方案。
2. 构建并发布指定 Windows 架构。
3. 运行宿主验收、桌面冒烟和安全检查。
4. 通过 GitHub Actions 生成预览版或正式版，并核对发布包哈希。

## 选择构建方式

- 本地开发使用构建脚本生成可运行目录，方便调试桌面端及配套宿主。
- 对外发布通过 [Windows CI and release](../.github/workflows/windows.yml) 完成。Preview 和 Release 共用构建与验证步骤，由版本标签决定发布渠道。

## 本地构建

在 Windows 上安装 PowerShell 7 和 .NET SDK 8.0 或更高版本。运行程序还需要与目标架构匹配的 .NET Desktop Runtime 8.0 或更高版本。在仓库根目录执行以下命令。

```powershell
dotnet restore DevWorkbench.sln
dotnet build DevWorkbench.sln -c Release --no-restore
./scripts/Publish-Windows.ps1 -RuntimeIdentifier win-x64 -OutputDirectory artifacts/publish/win-x64
```

[构建脚本](../scripts/Publish-Windows.ps1)生成框架依赖式目录。输出目录必须为空或尚未创建。可用 `-DotNet` 指定 SDK 中的 `dotnet.exe`。构建 32 位程序时将运行时标识和输出路径中的 `win-x64` 换成 `win-x86`。

运行 `artifacts/publish/win-x64/DevWorkbench.exe`。主程序从相邻的 `host/` 查找任务宿主和 SQLite 原生库。移动程序时保留完整目录，包括 [AGPL 第 3 版全文](../LICENSE)、[第三方声明](../THIRD-PARTY-NOTICES.md)和 `licenses/`。本地构建不会创建 GitHub 发行版。

## 发布前验证

标签工作流在两个架构上执行宿主验收和桌面冒烟。需要本地复现时，先完成上面的构建，并确保 `git.exe`、`svn.exe`、`svnadmin.exe` 和 `svnlook.exe` 可从 PATH 运行。桌面冒烟需要 Windows 交互会话。

```powershell
& ./tests/DevWorkbench.Acceptance/bin/Release/net8.0-windows/DevWorkbench.Acceptance.exe `
  artifacts/publish/win-x64/host/DevWorkbench.TaskHost.exe `
  tests/DevWorkbench.TestHost/bin/Release/net8.0-windows/DevWorkbench.TestHost.exe `
  artifacts/acceptance

& ./tests/DevWorkbench.DesktopSmoke/bin/Release/net8.0-windows/DevWorkbench.DesktopSmoke.exe `
  --isolated artifacts/publish/win-x64 artifacts/desktop-smoke
```

两项检查均以退出码 0 表示成功。宿主验收通过真实命名管道验证工作区身份、并发启动、任务、证据、重启和快照完整性。桌面冒烟的 `--isolated` 参数将测试窗口放到独立桌面。应用的 `--data-root` 参数只隔离用户数据。

构建解决方案后，可单独运行 Git 分支删除、贮藏和变更树等检查。

```powershell
& ./tests/DevWorkbench.DesktopSecurityTests/bin/Release/net8.0-windows/DevWorkbench.DesktopSecurityTests.exe
```

## 版本与渠道

版本号来自 [Directory.Build.props](../Directory.Build.props) 的 `Version`，不含前缀 `v`。不兼容变更提升主版本，新增功能提升次版本，修复提升修订号。同一目标版本的预览编号从 1 递增。

| 触发条件 | 工作流行为 |
| --- | --- |
| Pull Request 或推送到 `main` | 还原依赖并构建解决方案 |
| 推送 `vX.Y.Z-preview.N` | 验证版本，构建并测试 x64 和 x86，发布 GitHub Pre-release，不设为 Latest |
| 推送 `vX.Y.Z` | 同样验证两个架构，发布正式版 |

## 从预览版到正式版

1. 将 `Directory.Build.props` 中的版本设为 `X.Y.Z-preview.1`，提交源码、测试和文档，推送到 `main`。对照 `git rev-parse HEAD` 和 `git ls-remote origin refs/heads/main`，确认提交一致。
2. 在该提交上创建附注标签 `vX.Y.Z-preview.1`，单独推送该标签。标签附注会成为 GitHub 发行说明。
3. 等待标签的两个 Windows 构建任务和发布任务成功。下载发行包，按下方步骤检查。若需要修复，提交后递增预览编号，保留已推送的标签。
4. 预览版验收通过后，仅将版本改为 `X.Y.Z`，再次提交并推送。核对远端提交后推送附注标签 `vX.Y.Z`。正式版会重新构建并运行同一套验证。

## 核对发行包

在 [GitHub Releases](https://github.com/f-e-n-g-0531/DevWorkbench/releases) 确认预览版标记为 Pre-release，正式版成为 Latest。每版应包含两个 ZIP 和一份 `SHA256SUMS.txt`。在同一目录下载三个文件后，可用 PowerShell 检查哈希。

```powershell
foreach ($line in Get-Content -LiteralPath ./SHA256SUMS.txt) {
    $expected, $file = $line -split '  ', 2
    $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($actual -ne $expected) { throw "SHA-256 mismatch: $file" }
    Write-Host "OK $file"
}
```

两份 ZIP 的文件名分别以 `win-x64.zip` 和 `win-x86.zip` 结尾。源代码和构建脚本可从同名标签取得。
