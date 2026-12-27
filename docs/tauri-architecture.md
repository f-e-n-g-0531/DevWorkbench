# Tauri 应用架构与本地宿主

[首页](../README.md) · [桌面指南](tauri-desktop.md) · [原命名管道协议](task-host.md)

## 运行边界

根 `package.json` 和 pnpm 锁管理 Vite/React。`web/` 是 WebView 代码，`dist/` 是生成目录。`src-tauri/` 运行 Rust 和 SQLite，使用 `tauri.conf.json` 引用前端产物。用户可见构建版本来自根 `package.json`。Cargo 的内部包版本用于工作区依赖管理。

`web/src/protocol.ts` 封装应用命令。Rust 在 `src-tauri/build.rs` 声明应用命令，在 `src-tauri/src/lib.rs` 注册实现，`capabilities/main.json` 仅给主窗口相应权限。Vite 构建无远程页面依赖，CSP 保留本机 IPC 和内置样式、图片所需来源。进程执行、SQLite、凭据、HTTP 和更新由 Rust 负责。

`workspace.rs` 管理目录浏览票据、工作区、最近记录和窗口设置。`repository.rs` 验证仓库及路径，限制 Git/SVN CLI 参数、配置来源、输出和等待时间。写操作先用当前仓库状态、操作、路径和文件内容生成一次性短期批准，再复验并执行。`ai.rs` 将批准绑定到配置和固定请求数据。`updates.rs` 选择与安装格式匹配的版本并交给 Tauri updater 做签名校验和安装。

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
| `import_legacy` | 读取经显式选择的 Windows 旧数据目录副本，校验工作区身份，或导入当前用户的活动 AI 档案和所选 HTTPS 工作副本的 SVN 账号。 |

切换界面工作区后，队列继续按原快照执行，证据仅可在所属工作区读取。恢复时原运行中任务记为 `interrupted` 且结果未知，原排队任务记为 `cancelled`。证据和任务存储一起提交。当前接口通过主 WebView IPC 使用。Windows 旧命名管道的帧、独立宿主启动、探活、关闭、自定义处理器注册、任意快照正文传输和证据分页尚无兼容入口。旧项目、测试以及原 API 文档继续保留供使用和回归。

## 打包与更新边界

Windows 配置 NSIS/MSI，macOS 配置 DMG，Linux 配置 AppImage/deb。应用许可和 notices 通过资源映射放入包内。更新清单选择 NSIS/MSI、macOS app 及 Linux AppImage 对应包型与架构的资产。Release 读取 `latest.json`，Preview 从已发布的预览标签定位 `preview.json`。Rust 限制跨域与重定向来源、复验发布标签和资产名称，然后由 Tauri 校验下载签名、可信签名版本和已安装版本。缺受信公钥时关闭更新网络路径。
