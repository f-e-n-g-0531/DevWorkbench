# 工作区和任务宿主接入

## 构建与验证

在 Windows 使用 x64 .NET 10 SDK，在仓库根目录运行以下 PowerShell 命令。

```powershell
dotnet restore DevWorkbench.slnx
dotnet build DevWorkbench.slnx -c Release --no-restore
dotnet publish src/DevWorkbench.TaskHost -c Release -r win-x64 --self-contained false -o artifacts/host
dotnet run --project tests/DevWorkbench.Acceptance -c Release --no-build -- `
  artifacts/host/DevWorkbench.TaskHost.exe `
  tests/DevWorkbench.TestHost/bin/Release/net10.0-windows/DevWorkbench.TestHost.exe `
  artifacts/acceptance
```

验收程序返回退出码 0 表示通过，并将每轮独立的 SQLite、正文和证据留在输出目录供复核。测试启动两个实际可执行程序并经 Windows 命名管道访问数据。生产宿主当前公布空的 `TaskKinds`。只有独立的 `DevWorkbench.TestHost.exe` 在传入显式 `--data-root` 时注册 `test.controlled`，测试工程的发布已禁用。

阶段一验证环境为 Windows 11 Pro 23H2 x64（22631.3155）、.NET SDK 10.0.300、系统 .NET 10.0.11 运行时，使用 Microsoft.Data.Sqlite 10.0.11 和 SQLitePCLRaw 2.1.12。8 组验收覆盖通过客户端启动和关闭发布版宿主、并发启动和单实例、真实目录身份、任务和证据、正常及强制重启、共享快照和完整性检查。WPF 窗口到宿主的冒烟、安装包联合运行、独立 Windows 账号和远程连接拒绝的实机验证尚未执行。

## WPF 消费方式

WPF 工程引用 `DevWorkbench.Client`，由它带入 `DevWorkbench.Core`。安装布局可把发布的宿主目录放在桌面程序旁的 `host` 子目录，保留原生 SQLite 和许可证文件。框架依赖式的宿主使用 Windows .NET 10 运行时。桌面程序以安装目录拼接宿主绝对路径，调用客户端，示例中的 `token` 来自界面操作。

```csharp
using DevWorkbench.Client;
using DevWorkbench.Core;

var profile = new HostProfile();
var client = new TaskHostClient(profile);
var hostExe = Path.Combine(AppContext.BaseDirectory, "host", "DevWorkbench.TaskHost.exe");
HostInfo host = await client.ConnectOrStartAsync(hostExe, TimeSpan.FromSeconds(10), token);
WorkspaceRecord[] recent = await client.ListRecentWorkspacesAsync(token);
```

| 交互 | 客户端 API |
| --- | --- |
| 选目录及切换 | `OpenWorkspaceAsync(path)` 返回工作区 ID 和路径。WPF 切换当前视图并以该 ID 查询任务。 |
| 重开 | 保存当前 `WorkspaceRecord.Id`，启动时调用 `ReopenWorkspaceAsync(id)`，或列出 `ListRecentWorkspacesAsync()` 的最近 20 项。显示 `Available`、`Missing`、`Replaced` 或 `Inaccessible`，从已保存 ID 读取历史任务。 |
| 新任务 | 先在客户端生成 GUID 并暂存 `SubmitTaskRequest`，调用 `SubmitTaskAsync(request)`。使用 `HostInfo.TaskKinds` 判断宿主已注册的任务类型。 |
| 刷新状态 | `GetTaskAsync(id)` 查原任务。审核分组依据 `WorkspaceId`，任务中心用 `ListTasksAsync(workspaceId, beforeSequence, limit)` 倒序取任务，下一页传上一页末条 `Sequence`。按窗口可见性轮询，终态停止对单项的轮询。 |
| 取消及证据 | `CancelTaskAsync(id)` 返回当前记录。使用 `ListEvidenceAsync(taskId, afterId, limit)` 找证据，下一页传末条证据 ID。使用 `ReadEvidenceAsync(id, stream)` 校验并写入目标流。 |

按 ID 查询不存在的记录时返回 `null`。工作区身份基于 Windows 文件系统的卷、目录文件 ID 和创建时间，支持目录 junction 等路径别名。将已登记目录移动后，显式打开新路径会沿用其 ID。原路径出现另一真实目录时，旧 ID 会显示 `Replaced`。

宿主默认写入当前用户的 `%LOCALAPPDATA%\DevWorkbench`，也可通过 `HostProfile(dataRoot)` 或宿主 `--data-root` 指向同用户专用的稳定本地目录。存储目录包含 `workbench.sqlite3`、SQLite WAL 相关文件、进程独占的 `.host.lock` 及 `files`。文件名是内部 ID。客户端按快照或证据 ID 读取，任务和工作区通过客户端修改。命名管道拒绝远程连接，ACL 授权当前 Windows 用户 SID，客户端发送请求前检查管道所有者。重复启动同一目录的宿主会退出并返回码 2。

- **启动和重连**。首次连接调用 `ConnectOrStartAsync`。宿主获取目录锁、初始化 SQLite 并恢复记录后开始应答 `PingAsync`。每项请求单独建立管道，连接可在多线程并发使用。界面在 I/O 异常或超时后可用同一客户端实例再次调用 `ConnectOrStartAsync`，再根据原 ID 刷新。新的 `InstanceId` 表示宿主已更换。
- **任务请求丢失响应**。按原 GUID 查询。若需重新提交同一请求，沿用原 GUID、工作区、类型、快照 ID 和完全相同的 `InputJson`。原请求已提交时返回其现存记录，参数变动返回 `task_conflict`。新 GUID 表示全新任务。页面的取消令牌只取消 IPC 等待，任务取消走 `CancelTaskAsync`。
- **关闭**。普通窗口关闭只停止该窗口的轮询。独立宿主继续运行，其他窗口可以连接。需要主动退出宿主时调用 `ShutdownAsync`，有排队或活动任务时返回 `host_busy`。收到确认后宿主停止接单、取消正在传输的 IPC 并退出。连接在退出应答时断开可通过再次探测确认。有进程句柄时可等待退出。重新启动沿用数据目录。
- **恢复**。每个数据目录有一个 FIFO 执行队列。活跃任务在重启时标记 `Interrupted`，`ResultUnknown` 为真，同时保留最后进度和已入库证据。此前始终处于 `Queued` 的任务标记为启动前 `Cancelled`，`StartedUtc` 为空。两种任务均保留原 ID，人工确认后可用新 ID 重做。

`TaskHostException.Code` 表示宿主返回的错误类别，包括 `workspace_missing`、`workspace_inaccessible`、`workspace_unavailable`、`task_kind_unavailable`、`task_conflict`、`snapshot_not_found`、`snapshot_conflict`、`host_busy` 和 `protocol_mismatch`。连接错误、超时和操作取消通过 .NET 异常传递。任务页和证据页每页 1 至 50 项，`InputJson` 用于任务小参数（最多 1024 个 UTF-16 代码单元）。快照定义的 JSON 上限为 512 KiB，正文和证据用流读写。

## 不可变差异快照

下游采集器解析仓库身份、固定端点和文件范围后，生成 GUID 并调用 `CreateSnapshotAsync(id, definition, body, length)`。正文保持采集的原始字节。宿主写入临时文件，计算 SHA-256，关闭并移动文件后写入 SQLite 索引。同一 ID 和完全一致的定义、文件顺序及正文返回原记录。内容有变动时使用新 ID。

- **Git** 使用 `RepositoryIdentity(Git, key)`。同一 Git 实例由采集器复用稳定的仓库键，例如源于同一 canonical Git common directory 的键。基端和目标均使用完整的 40 位或 64 位提交对象 ID。直接比较两个提交时 `ParentNumber = null`。指定目标提交的某一父侧时，填从 1 开始的父序号和已解析的父提交 ID。根提交使用 `ParentNumber = 0` 和 `BaseCommitId = null`。
- **SVN** 使用 `RepositoryIdentity(Svn, uuid)`，键为仓库 UUID。基端和目标各由固定数字修订及仓库相对路径组成，可比较不同路径。完整仓库根路径用空字符串。
- **文件范围** 使用相对于仓库的、以 `/` 分隔的路径列表。重命名可以包含两个历史名称。空列表表示零个选定文件。采集器负责证明端点、父关系和文件范围与正文对应。
- **读取和引用**。`GetSnapshotAsync(id)` 读取索引。 `ReadSnapshotAsync(id, destination)` 校验长度及 SHA-256，返回 `Verified`、`Missing`、`HashMismatch` 或 `Unavailable`。校验成功时才向传入的流写入正文，可省略流只校验。中途传输异常时丢弃客户端写入了一部分的目标文件并重试读取。审查、报告等在各自的 `SubmitTaskRequest.SnapshotId` 传同一 ID，其任务记录将各自保留该引用。

## 注册真实处理器

后续产品入口在宿主组合处向 `HostApplication.RunAsync(args, handlers)` 注册 `IWorkTaskHandler`。种类名来自 handler 的 `Kind`。处理器接收已确认的工作区和已校验的可选快照流。异步调用 `WorkTaskContext.PublishEvidenceAsync`，await 入库后再结束任务。 `ReportProgress` 持久化 0–100 的单调进度和可选消息。宿主管理快照流的生命周期。处理器应将取消令牌传给耗时操作，并在实际停止后传播取消。正常返回记录为 `Succeeded`，确认取消记录为 `Cancelled`，其余异常记录为 `Failed`。预期需展示在任务中心的错误应使用用户可读的信息。
