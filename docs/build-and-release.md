# 桌面构建与发行验证

[返回首页](../README.md) · [Tauri CI](../.github/workflows/tauri.yml) · [源码对齐表](tauri-migration.md) · [WPF 验证](../.github/workflows/windows.yml)

## Tauri 2 构建矩阵

在各目标的原生系统与架构上构建。CI 使用 GitHub 托管 runner，任务时限为 60 分钟。Pull Request、`main` 和 `integration/**` 推送、`v*` 标签推送和手动触发均执行相同的验证。标签必须匹配应用版本。工作流只授予 `contents: read`，第三方 Action 固定到完整提交，checkout 清除 Git 凭据。CI 无签名、无公证、无安装及更新请求。工件保存在各 runner 临时目录，任务结束后随 runner 回收。需要保留候选文件时，在独立构建机重跑本地命令。

| 构建平台与架构 | Runner | Rust target | 安装包 | 更新包 |
| --- | --- | --- | --- | --- |
| Windows x64 | `windows-2025` | `x86_64-pc-windows-msvc` | NSIS `.exe`、WiX `.msi` | 原 `.exe`、原 `.msi` |
| macOS Intel | `macos-15-intel` | `x86_64-apple-darwin` | `.dmg` | 同架构 `.app.tar.gz` |
| macOS Apple Silicon | `macos-26` | `aarch64-apple-darwin` | `.dmg` | 同架构 `.app.tar.gz` |
| Linux x64 | `ubuntu-24.04` | `x86_64-unknown-linux-gnu` | `.AppImage`、`.deb` | 原 `.AppImage` |
| Linux ARM64 | `ubuntu-24.04-arm` | `aarch64-unknown-linux-gnu` | `.AppImage`、`.deb` | 原 `.AppImage` |

Windows ARM64、x86、macOS universal 和其他 Linux 包格式暂未纳入矩阵。macOS 同时构建 `.app` 和 `.dmg`，候选目录收集 `.app.tar.gz` 与 `.dmg`。Linux 兼容性以实际验证的发行版、桌面会话和 WebKitGTK 版本为准。

提交 `b5cf58c` 已通过矩阵的五个目标，包括无签名候选包核对。实际安装、卸载、签名更新和原生桌面交互待独立验收。[Tauri CI #25](https://github.com/f-e-n-g-0531/DevWorkbench/actions/runs/52848720419)

### 依赖

- 通用依赖包括 Node.js 24、根 `package.json` 的 `packageManager` 固定版本的 pnpm、Rust stable 与目标组件、`rustfmt`、`clippy`、Python 3.12、Git、`svn`、`svnadmin` 和 `svnlook`。SVN 在 Windows runner 使用 SlikSVN 1.14.5。macOS 缺失工具时，Apple Silicon 用 Homebrew，Intel 用核过 SHA-256 的 micromamba 安装固定版本的 conda-forge Subversion，仅将三个 SVN 命令加入工具路径。Git/SVN 测试使用临时仓库。
- Linux x64 用无头 Chrome 和模拟 IPC 检查双语界面、主题、旧数据归档、Git 引用筛选和旧偏好导入、贮藏和标签历史、工作树列表、路径操作及 SVN 确认。Windows 路径匹配和 SQLite 事务由 Rust 夹具验证。各平台分步执行 Rust 格式、编译、测试和严格 Clippy 检查。[浏览器冒烟](../scripts/tests/stash_ui_smoke.mjs) · [Rust 检查入口](../scripts/ci-rust.sh)
- 根目录提交 `pnpm-lock.yaml`，Rust 提交 `src-tauri/Cargo.lock`。前端安装使用 `--frozen-lockfile`，Cargo 检查、测试和打包均使用 `--locked`。锁定版本的 Tauri CLI 需支持 `build --no-sign`，例如 `@tauri-apps/cli` 2.13.1。已查阅该版本的命令实现。
- Windows 需要 MSVC C++ Build Tools、Windows SDK、WebView2 Runtime、WiX 所需的 Windows 功能和 7-Zip。Tauri 可还原公开 NSIS/WiX 打包工具。MSI 检查使用 Windows Installer 的只读数据库接口。
- macOS 需要 Xcode Command Line Tools 与系统 `hdiutil`，Intel 与 Apple Silicon 分开出包。
- Ubuntu runner 安装 WebKitGTK 4.1、Ayatana AppIndicator、librsvg、OpenSSL、libsecret、libxdo、FUSE 2 兼容库、patchelf、pkg-config、C/C++ 工具链及 Subversion。AppImage 打包工具使用 `APPIMAGE_EXTRACT_AND_RUN=1`。

### 本地复现

从仓库根目录使用 Bash。Windows 用 Git Bash 和 MSVC 工具链。以下为 Windows x64 命令，其他平台按页首链接中的工作流矩阵替换 `target`、`platform` 和 `bundles`。

```bash
set -euo pipefail
target=x86_64-pc-windows-msvc
platform=windows-x86_64
bundles=nsis,msi
work=$(mktemp -d)
if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then
  work=$(cygpath -m "$work")
fi
export CARGO_TARGET_DIR="$work/cargo"
export CI=true APPIMAGE_EXTRACT_AND_RUN=1

version=$(node -p "require('./package.json').version")
tag="v$version"
python -B scripts/tauri_release.py build-config --version "$version" --tag "$tag" \
  --output "$work/unsigned.json"

pnpm install --frozen-lockfile
pnpm typecheck
pnpm test
pnpm build
cargo fmt --manifest-path src-tauri/Cargo.toml --all -- --check
cargo check --manifest-path src-tauri/Cargo.toml --target "$target" --locked
cargo test --manifest-path src-tauri/Cargo.toml --target "$target" --locked
cargo clippy --manifest-path src-tauri/Cargo.toml --target "$target" --locked --all-targets -- -D warnings
pnpm tauri build --ci --no-sign --target "$target" --bundles "$bundles" \
  --config "$work/unsigned.json" -- --locked

python -B scripts/tauri_release.py stage --tag "$tag" --version "$version" \
  --platform "$platform" --bundles "$CARGO_TARGET_DIR/$target/release/bundle" \
  --output "$work/$platform" --inspect-native
printf '%s\n' "$work/$platform"
```

macOS 和 Linux 使用 `python` 指向 Python 3.12，也可在命令中使用 `python3.12`。Windows 要求 PATH 上有 `7z` 和 PowerShell 7 `pwsh`。前端依赖与 Vite 产物分别落在源码目录 `node_modules/` 和 `dist/`。如需把这些文件也隔离到临时目录，先把已提交的候选源码用 `git archive HEAD` 展开到临时源码目录，再从该目录开始。

Tauri 包在 `$CARGO_TARGET_DIR/<target>/release/bundle/`，子目录为 `nsis/`、`msi/`、`dmg/`、`macos/`、`appimage/`、`deb/`。CI 的候选目录为 `$RUNNER_TEMP/devworkbench-candidate/<platform>/`。每个平台会写入 `candidate.json`、`SHA256SUMS.txt` 和重命名后的包。名称以 `DevWorkbench-<tag>-<platform>` 开头，NSIS 后缀为 `-nsis.exe`，其余使用 `.msi`、`.dmg`、`.app.tar.gz`、`.AppImage`、`.deb`。候选清单标记 `unsigned`。

阶段检查读取 NSIS PE 头与 7-Zip 包索引、MSI 数据库 x64 标识、DMG 校验信息、macOS 更新归档内的 Mach-O 与许可证、AppImage ELF 头，以及 deb 架构和包列表。NSIS 启动存根允许是 x86，AppImage ELF 头属于其运行时。内嵌应用架构、DMG 安装后的内容和完整资源清单需按包型核验。以下命令检查分发逻辑、工作流和差异格式。

```bash
python -B -m unittest discover -s scripts/tests -v
actionlint .github/workflows/tauri.yml .github/workflows/windows.yml
git diff --check
```

## 版本和更新渠道

构建应用使用根 `package.json` 的 `X.Y.Z` 或 `X.Y.Z-preview.N`，`N` 从 1 递增，各段禁止前导零。Git 标签是应用版本前加 `v`，更新清单 `version` 使用无前缀的同一版本。Tauri 的覆盖配置保持完整 SemVer。WiX 的数字版本与 macOS `CFBundleVersion` 使用基础 `X.Y.Z`。Windows Installer 对同一基础版本的 Preview 连续升级及转 Release 需以真机确认，Tauri updater 另以已签名的完整 SemVer 判定版本。

当前 Tauri 构建版本字段为 `0.2.11`。仓库已有的 `v0.2.11` 标签对应 WPF 源码，Tauri 发行需要独立确定版本和对应标签。[对齐基线](tauri-migration.md)

| 渠道 | GitHub Release 状态 | 标签 | 静态清单资产 |
| --- | --- | --- | --- |
| Release | 正式发行，可设置为 Latest | `vX.Y.Z` | `latest.json` |
| Preview | Pre-release，保留预览标识 | `vX.Y.Z-preview.N` | `preview.json` |

客户端 Release 渠道使用正式发行资产。Preview 需从仓库的发行列表按 SemVer 选择已发布、非草稿、符合预览标签且包含 `preview.json` 的版本，或使用受信的精确预览标签。GitHub 的 `releases/latest` 只用于 Release。渠道切换时继续拒绝相同或更旧的 SemVer。验证流程使用本地数据模拟更新查询、选择、下载和拒绝；真实 GitHub 更新访问须在独立验收中确认。

| 平台键 | 清单 URL 指向的包 |
| --- | --- |
| `windows-x86_64-nsis` | NSIS `.exe` |
| `windows-x86_64-msi` | WiX `.msi` |
| `darwin-x86_64-app` | Intel `.app.tar.gz` |
| `darwin-aarch64-app` | Apple Silicon `.app.tar.gz` |
| `linux-x86_64-appimage` | x64 `.AppImage` |
| `linux-aarch64-appimage` | ARM64 `.AppImage` |

清单以 `version`、UTC `pub_date`、`notes` 和 `platforms` 组成。每个键对应同标签下的 HTTPS 资产 URL 与该文件的 Tauri v2 `.sig` 文本。Linux deb 走发行版包管理器或人工换包，开发态和未识别的分发格式禁用自动安装。Rust 限制更新来源和重定向目标并保留 HTTPS 校验。客户端使用编译时环境变量 `DEVWORKBENCH_UPDATER_PUBLIC_KEY` 提供受信公钥，缺失时关闭更新网络路径。下载校验启用 `requireSignedVersion`，以签名可信注释中的版本与清单版本做比较并拒绝降级。SHA-256 用于传输完整性检查和工件盘点。[客户端更新实现](../src-tauri/src/updates.rs)

### 离线核对最终候选

发布维护者在获授权的独立环境准备平台签名、公证和 updater 签名。签名应覆盖最终字节，包括完成平台签名、公证及相应封装后的 Windows 安装器、macOS 应用归档和 AppImage。采用支持 `version:` 可信注释的签名输出，并将原始 Tauri v2 签名保存为与候选同名的 `<asset>.sig`。签名材料需由维护者独立提供。

在隔离目录汇总矩阵的 10 个最终包和 6 个更新包的签名侧车。使用维护者核对过的客户端公钥配置值保存为文件，格式为 Tauri 的 Base64 公钥文本，系统 PATH 提供 `minisign`。以下命令只读取本地文件并离线校验。

```bash
python -B scripts/tauri_release.py emit-update --tag "$tag" --assets "$final_packages" \
  --public-key "$trusted_updater_key" --pub-date "$release_timestamp_utc" \
  --output "$manifest_dir"
```

时间使用 `YYYY-MM-DDTHH:MM:SSZ`。输出目录须尚未存在。脚本核对 6 个更新资产的签名及签名内版本，再生成对应渠道的清单和该批文件的 `SHA256SUMS.txt`。把生成的清单、哈希和本地候选包放在同一目录，可模拟对下载目录复验。

```bash
python -B scripts/tauri_release.py verify-update --tag "$tag" --assets "$download_dir" \
  --public-key "$trusted_updater_key"
```

离线检查不下载或执行安装器。真实平台证书链、Windows 发布者和签名时间戳、macOS Developer ID／公证／票据、Linux 目标环境、安装及更新链路仍需独立验收。启动和 RSS 需要各平台在冷启动、打开大型 Git/SVN 工作区、渲染大 Diff 及闲置情形下测量。使用专属临时数据根与隔离会话，保留平台、架构、构建提交、样本、测量方法和结果。商店分发需要另行审核。

## 客户端接入与许可证

- 根 `package.json` 提供 `typecheck`、一次性非交互 `test`、`build` 和 `pnpm tauri build` 入口，Vite 输出根 `dist/`。`src-tauri/tauri.conf.json` 指向 `../dist`，应用标识符跨架构保持稳定。CI 由脚本通过临时覆盖文件显式禁用 updater 工件签名，并使用 `--no-sign`。
- 将 `bundle.license` 设为 `AGPL-3.0-only`，以仓库实际许可为准，并指向根 `LICENSE` 作为 `bundle.licenseFile`。在 `bundle.resources` 映射 `../LICENSE` 到 `LICENSE`、`../THIRD-PARTY-NOTICES.md` 到 `THIRD-PARTY-NOTICES.md`、`../licenses/` 到 `licenses/`。对应文件随应用分发，macOS 位于 `.app/Contents/Resources/`。各安装格式均需检查完整文件集合。签名候选的 WiX 数字版本、`allowDowngrades: false`、macOS 数字 bundle 版本与无签名 CI 构建保持一致。
- 保留最小 Tauri 权限、CSP 和 Rust 侧路径与外部程序约束。更新选择、来源验证、签名验证和安装决策放在客户端受信代码内；前端仅传递已定义的渠道和操作。CI 凭据、签名私钥及证书不进入应用、工作流或日志。

## 旧 Windows WPF 维护与回退

旧版 v0.2.11（`daca3d81ebfc327e40d46406b25f1f9f5e4e3468`）使用框架依赖式 `DevWorkbench-vX.Y.Z-win-x64.zip`、`DevWorkbench-vX.Y.Z-win-x86.zip` 和 `SHA256SUMS.txt`，`host/` 内有 TaskHost 和 SQLite 原生库。旧 updater 通过这套 ZIP 文件名和哈希工作；它无法安装 Tauri 安装器或验证 Tauri 更新签名。存量用户首次跨代使用适配架构的独立安装包，并按客户端迁移说明使用备份数据验证。旧版本从保留的已知工作目录和数据副本恢复。

仓库保留 WPF 维护和验证入口。历史 CI 在标签构建 x64/x86、运行宿主验收与隔离桌面冒烟，再发布 ZIP。现有 `windows.yml` 为手动 x64 验证，x86 使用下方本地命令。可用 `git show daca3d81:.github/workflows/windows.yml` 查阅历史发布流程。[WPF 验证](../.github/workflows/windows.yml)

在 Windows 的 WPF 源码目录运行 PowerShell 7，使用 .NET 10 SDK、目标架构的 .NET 10 Desktop Runtime 与 Git/SVN。第一组命令构建并运行宿主验收和桌面逻辑测试。验证 x86 时使用 x86 Desktop Runtime，并把命令中的 `win-x64` 替换为 `win-x86`。

```powershell
$legacy = Join-Path ([IO.Path]::GetTempPath()) ("DevWorkbench-legacy-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $legacy | Out-Null
$package = Join-Path $legacy 'win-x64'
dotnet restore DevWorkbench.slnx
dotnet build DevWorkbench.slnx -c Release --no-restore
./scripts/Publish-Windows.ps1 -RuntimeIdentifier win-x64 -OutputDirectory $package
& ./tests/DevWorkbench.Acceptance/bin/Release/net10.0-windows/DevWorkbench.Acceptance.exe `
  (Join-Path $package 'host/DevWorkbench.TaskHost.exe') `
  tests/DevWorkbench.TestHost/bin/Release/net10.0-windows/DevWorkbench.TestHost.exe `
  (Join-Path $legacy 'acceptance')
& ./tests/DevWorkbench.DesktopSecurityTests/bin/Release/net10.0-windows/DevWorkbench.DesktopSecurityTests.exe
```

宿主验收通过真实命名管道验证工作区身份、并发、任务、证据、重启与快照；桌面逻辑测试保留 Git 贮藏和变更树检查。以下桌面命令只在获授权的测试会话执行，`--isolated` 将窗口放到独立桌面，`--data-root` 仅隔离应用数据。

```powershell
& ./tests/DevWorkbench.DesktopSmoke/bin/Release/net10.0-windows/DevWorkbench.DesktopSmoke.exe `
  --isolated $package (Join-Path $legacy 'desktop-smoke')
```

核对既有旧版 ZIP 时，把文件与原 `SHA256SUMS.txt` 放在同一目录，从该目录运行 `sha256sum -c SHA256SUMS.txt`，并保留 ZIP 的主程序、`host/`、许可证和第三方声明的目录关系。
