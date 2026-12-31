# WPF v0.2.11 本地宿主 API 与工作区存储

[返回首页](../README.md) · [桌面使用指南](desktop.md) · [代码结构](architecture.md) · [构建与验收](build-and-release.md) · [客户端实现](../src/DevWorkbench.Client/TaskHostClient.cs)

本文记录 WPF `v0.2.11`（`daca3d8`）的命名管道协议，供扩展开发者及维护者参考。Tauri 的比较任务通过主窗口 IPC 调用进程内队列，接口见 [Tauri 架构](tauri-architecture.md)。

WPF 桌面通过本机命名管道连接任务宿主，登记工作区、恢复最近记录并检查连接。此版本随桌面发布的宿主返回空的 `TaskKinds`。下文的任务、证据和快照 API 供开发者接入处理器时使用。桌面代码报告的保存位置见[桌面使用指南](desktop.md)。

验收使用独立的 `DevWorkbench.TestHost.exe`。它在显式传入 `--data-root` 时注册 `test.controlled`，不会随桌面发行。验收目录保留每轮独立的 SQLite、正文和证据。

## 目录

- [从桌面客户端连接](#从桌面客户端连接)
- [请求和文件传输](#请求和文件传输)
- [工作区身份和存储](#工作区身份和存储)
- [连接、重试和恢复](#连接重试和恢复)
- [不可变差异快照](#不可变差异快照)
- [注册任务处理器](#注册任务处理器)

## 从桌面客户端连接

WPF 工程引用 `DevWorkbench.Client`，由它带入 `DevWorkbench.Core`。联合发布将宿主和原生 SQLite 放在桌面旁的 `host` 子目录。桌面程序以安装目录拼接宿主绝对路径并调用客户端。Windows 桌面端需要 .NET 10 Desktop Runtime。示例中的 `token` 来自界面操作。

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
| 选目录及切换 | `OpenWorkspaceAsync(path)` 返回工作区 ID 和路径，桌面按 ID 恢复该工作区的选择。 |
| 重开 | 保存当前 `WorkspaceRecord.Id`，启动时调用 `ReopenWorkspaceAsync(id)`，或列出 `ListRecentWorkspacesAsync()` 的最近 20 项。显示 `Available`、`Missing`、`Replaced` 或 `Inaccessible`，从已保存 ID 读取历史任务。 |
| 新任务 | 先在客户端生成 GUID 并暂存 `SubmitTaskRequest`，调用 `SubmitTaskAsync(request)`。使用 `HostInfo.TaskKinds` 判断宿主已注册的任务类型。 |
| 刷新状态 | `GetTaskAsync(id)` 查询任务。用 `ListTasksAsync(workspaceId, beforeSequence, limit)` 按工作区倒序取任务，下一页传上一页末条 `Sequence`。任务进入终态后停止轮询。 |
| 取消及证据 | `CancelTaskAsync(id)` 返回当前记录。使用 `ListEvidenceAsync(taskId, afterId, limit)` 找证据，下一页传末条证据 ID。使用 `ReadEvidenceAsync(id, stream)` 校验并写入目标流。 |

## 请求和文件传输

客户端和宿主共用 `Wire` 定义的操作名、协议版本和元数据格式。单帧元数据最大 1 MiB。快照和证据正文单独传输，只有长度与 SHA-256 均通过校验的文件才会写入目标流。[协议定义](../src/DevWorkbench.Core/Wire.cs) · [宿主实现](../src/DevWorkbench.TaskHost/HostServer.cs)

## 工作区身份和存储

工作区身份基于 Windows 文件系统的卷、目录文件 ID 和创建时间，支持目录 junction 等路径别名。移动目录后，若这些标识保持不变，显式打开新路径会沿用原 ID。原路径出现另一真实目录时，旧 ID 会显示 `Replaced`。如果只能读取目录属性，无法列举其中的内容，既有工作区返回 `Inaccessible` 并保留 ID。

宿主默认写入当前用户的 `%LOCALAPPDATA%\DevWorkbench`，也可通过 `HostProfile(dataRoot)` 或宿主 `--data-root` 指向同用户专用的稳定本地目录。存储目录包含 `workbench.sqlite3`、SQLite WAL 相关文件、进程独占的 `.host.lock` 及 `files`。文件名是内部 ID。客户端按快照或证据 ID 读取，任务和工作区通过客户端修改。命名管道拒绝远程连接，ACL 授权当前 Windows 用户 SID，客户端发送请求前检查管道所有者。重复启动同一目录的宿主会退出并返回码 2。

## 连接、重试和恢复

- **启动和重连**。首次连接调用 `ConnectOrStartAsync`。宿主获取目录锁、初始化 SQLite 并恢复记录后开始应答 `PingAsync`。每项请求单独建立管道，连接可在多线程并发使用。界面在 I/O 异常或超时后可用同一客户端实例再次调用 `ConnectOrStartAsync`，再根据原 ID 刷新。新的 `InstanceId` 表示宿主已更换。
- **任务请求丢失响应**。按原 GUID 查询。若需重新提交同一请求，沿用原 GUID、工作区、类型、快照 ID 和完全相同的 `InputJson`。原请求已提交时返回其现存记录，参数变动返回 `task_conflict`。新 GUID 表示全新任务。页面的取消令牌只取消 IPC 等待，任务取消走 `CancelTaskAsync`。
- **关闭**。桌面正常退出时，通过 `ShutdownInstalledHostAsync` 关闭同一安装目录和数据配置的任务宿主，并等待进程退出。独立客户端可调用 `ShutdownAsync` 主动关闭其连接的宿主。有排队或活动任务时返回 `host_busy`。确认关闭后，宿主停止接单、取消正在传输的 IPC 并退出。重新启动沿用数据目录。
- **恢复**。每个数据目录有一个 FIFO 执行队列。活跃任务在重启时标记 `Interrupted`，`ResultUnknown` 为真，同时保留最后进度和已入库证据。此前始终处于 `Queued` 的任务标记为启动前 `Cancelled`，`StartedUtc` 为空。两种任务均保留原 ID，人工确认后可用新 ID 重做。

`TaskHostException.Code` 表示宿主返回的错误类别，包括 `workspace_missing`、`workspace_inaccessible`、`workspace_unavailable`、`task_kind_unavailable`、`task_conflict`、`snapshot_not_found`、`snapshot_conflict`、`host_busy` 和 `protocol_mismatch`。连接错误、超时和操作取消通过 .NET 异常传递。任务页和证据页每页 1 至 50 项，`InputJson` 用于任务小参数（最多 1024 个 UTF-16 代码单元）。快照定义的 JSON 上限为 512 KiB，正文和证据用流读写。

## 不可变差异快照

下游采集器解析仓库身份、固定端点和文件范围后，生成 GUID 并调用 `CreateSnapshotAsync(id, definition, body, length)`。正文保持采集的原始字节。宿主写入临时文件，计算 SHA-256，关闭并移动文件后写入 SQLite 索引。同一 ID 和完全一致的定义、文件顺序及正文返回原记录。内容有变动时使用新 ID。

- **Git** 使用 `RepositoryIdentity(Git, key)`。同一 Git 实例由采集器复用稳定的仓库键，例如源于同一 canonical Git common directory 的键。基端和目标均使用完整的 40 位或 64 位提交对象 ID。直接比较两个提交时 `ParentNumber = null`。指定目标提交的某一父侧时，填从 1 开始的父序号和已解析的父提交 ID。根提交使用 `ParentNumber = 0` 和 `BaseCommitId = null`。
- **SVN** 使用 `RepositoryIdentity(Svn, uuid)`，键为仓库 UUID。基端和目标各由固定数字修订及仓库相对路径组成，可比较不同路径。完整仓库根路径用空字符串。
- **文件范围** 使用相对于仓库的、以 `/` 分隔的路径列表。重命名可以包含两个历史名称。空列表表示零个选定文件。采集器负责证明端点、父关系和文件范围与正文对应。
- **读取和引用**。`GetSnapshotAsync(id)` 读取索引。 `ReadSnapshotAsync(id, destination)` 校验长度及 SHA-256，返回 `Verified`、`Missing`、`HashMismatch` 或 `Unavailable`。校验成功时才向传入的流写入正文，可省略流只校验。中途传输异常时丢弃客户端写入了一部分的目标文件并重试读取。需要复用同一份差异的自定义任务可在各自的 `SubmitTaskRequest.SnapshotId` 传同一 ID，其任务记录将各自保留该引用。

## 注册任务处理器

在宿主启动时向 `HostApplication.RunAsync(args, handlers)` 注册 `IWorkTaskHandler`。种类名来自 handler 的 `Kind`。处理器接收已确认的工作区和已校验的可选快照流。调用 `WorkTaskContext.PublishEvidenceAsync` 并等待证据入库后，再结束任务。 `ReportProgress` 持久化 0–100 的单调进度和可选消息。宿主管理快照流的生命周期。处理器应将取消令牌传给耗时操作，并在实际停止后传播取消。正常返回记录为 `Succeeded`，确认取消记录为 `Cancelled`，其余异常记录为 `Failed`。向用户展示的错误应使用可读的信息。
