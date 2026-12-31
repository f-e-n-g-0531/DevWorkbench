# Tauri 应用架构与本地宿主

[首页](../README.md) · [Tauri 使用指南](tauri-desktop.md) · [WPF v0.2.11 宿主 API](task-host.md)

## 运行边界

根 `package.json` 和 pnpm 锁管理 Vite/React。`web/` 是 WebView 代码，`dist/` 是生成目录。`src-tauri/` 运行 Rust 和 SQLite，使用 `tauri.conf.json` 引用前端产物。用户可见构建版本来自根 `package.json`。Cargo 的内部包版本用于工作区依赖管理。

前端封装应用命令，Rust 声明命令并注册实现。权限配置将相应能力授予主窗口。Vite 构建无远程页面依赖，CSP 保留本机 IPC 和内置样式、图片所需来源。进程执行、SQLite、凭据、HTTP 和更新由 Rust 负责。[前端 IPC](../web/src/protocol.ts) · [命令声明](../src-tauri/build.rs) · [命令注册](../src-tauri/src/lib.rs) · [主窗口权限](../src-tauri/capabilities/main.json)

工作区模块管理目录浏览票据、工作区身份、最近记录和窗口设置。仓库模块校验仓库及路径，限制 Git/SVN CLI 参数、配置来源、输出和等待时间。写操作以当前仓库状态和所选操作生成一次性短期批准，再复验并执行。AI 模块将批准绑定到配置和固定请求数据。[工作区](../src-tauri/src/workspace.rs) · [仓库](../src-tauri/src/repository.rs) · [AI](../src-tauri/src/ai.rs)

## 任务宿主及迁移

进程内宿主使用 `tauri.sqlite3` 和 `.tauri.lock`，支持 `--data-root` 隔离。启用 WAL 与外键检查。已有工作区 ID 与目录身份绑定。Windows 使用卷标识、文件索引和创建时间，Unix 使用设备号、inode 及可用的创建时间。目录选择和扫描拒绝符号链接及重解析点。

Windows 和 Linux 将 WebView 目录放在数据根下，macOS 使用非持久 WebView，偏好和状态仍从 SQLite 恢复。SVN 账号在系统凭据库中以数据根命名空间保存。Rust 按 HTTPS 源匹配账号，通过标准输入将密码交给 SVN，禁用认证缓存，并以限于该源的 loopback CONNECT 通道保留 SVN 自身的 TLS 验证。HTTPS 账号变更会使未执行的 SVN 写入批准过期。

| Tauri 调用 | 行为 |
| --- | --- |
| `workspace_state`, `select_directory`, `reopen_workspace` | 查询最近工作区，消费有界目录票据，按已登记的 ID 重开。 |
| `submit_capture` | 接收请求 UUID、工作区、仓库、两个固定版本及可选文件。相同请求 UUID 与相同输入幂等，输入不同时报错。入库同时保存工作区和仓库身份的快照，执行前校验长度和 SHA-256。 |
| `list_tasks`, `cancel_capture` | 采集任务按入队序号倒序，每页 50 项。由返回的任务 ID 查询更早记录，游标限同一工作区。可申请取消。单数据根有一个 FIFO 执行队列。 |
| `read_capture_snapshot` | 按当前工作区和任务 ID 校验快照长度、SHA-256 与任务定义，返回公开的范围、正文长度及摘要。 |
| `read_evidence` | 校验任务归属、主体长度和 SHA-256 后返回文本。 |
| `import_legacy` | 按模式读取经显式选定的 WPF 数据副本。支持导入工作区与偏好、同一 Windows 用户的活动 AI 档案和 SVN 账号、当前仓库的 Git 引用偏好，以及归档符合条件的旧报告和任务数据。 |
| `legacy_archive`、`legacy_report`、`legacy_exclusions` | 按当前工作区分页显示旧数据归档，复核指定报告正文后只读预览，或将旧工作区排除规则读入当前 AI 表单。 |

切换界面工作区后，队列继续按原快照执行，证据仅可在所属工作区读取。恢复时原运行中任务记为 `interrupted` 且结果未知，原排队任务记为 `cancelled`。证据和任务存储一起提交。当前接口通过主 WebView IPC 使用。WPF 命名管道的帧协议、独立宿主生命周期、自定义处理器注册、通用快照正文传输和证据分页尚无兼容入口。归档内容只供查询，旧任务不会加入当前队列。[任务队列](../src-tauri/src/tasks.rs) · [导入源码](../src-tauri/src/migration.rs) · [旧数据导入边界](tauri-migration.md#旧数据导入边界)

## 打包与更新边界

Windows 配置 NSIS/MSI，macOS 配置 DMG，Linux 配置 AppImage/deb。应用许可和第三方声明通过资源映射放入包内。更新资产按包型和架构选择，Release 读取 `latest.json`，Preview 从已发布的预览标签定位 `preview.json`。Rust 限制跨域与重定向来源、复验发布标签和资产名称，然后由 Tauri 校验下载签名、可信签名版本和已安装版本。受信公钥来自编译环境中的 `DEVWORKBENCH_UPDATER_PUBLIC_KEY`，缺失时关闭更新网络路径。[更新源码](../src-tauri/src/updates.rs) · [构建与发行](build-and-release.md)
