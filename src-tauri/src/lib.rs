mod ai;
mod credentials;
mod export;
mod git_creation;
mod git_patch;
mod migration;
mod preview;
mod repository;
mod svn_browser;
mod svn_tunnel;
mod tasks;
mod tools;
mod updates;
mod workspace;

use std::{path::PathBuf, sync::Arc};

use repository::{
    ChangeSet, ConflictSide, Diff, DiffSource, GitConflictEditor, GitHeadMovement, GitReference,
    GitRemoteConfiguration, GitRemoteStatus, GitStash, GitWorktree, HistoryItem, IgnoredPaths,
    RevisionDetails, SvnPathInfo, Upstream, WriteAction, WriteApproval,
};
use tauri::{Manager, State, WindowEvent};
use workspace::{
    Navigate, Operation, PickerPage, Preferences, Result, WindowGeometry, Workbench, WorkspaceState,
};

async fn run_local<T: Send + 'static>(
    state: State<'_, Arc<Workbench>>,
    operation: impl FnOnce(&Workbench) -> Result<T> + Send + 'static,
) -> Result<T> {
    let workbench = Arc::clone(&state);
    tauri::async_runtime::spawn_blocking(move || operation(&workbench))
        .await
        .map_err(|_| "The local operation ended unexpectedly")?
}

#[tauri::command]
async fn workspace_state(state: State<'_, Arc<Workbench>>) -> Result<WorkspaceState> {
    run_local(state, Workbench::state).await
}

#[tauri::command]
async fn browse_directory(
    state: State<'_, Arc<Workbench>>,
    navigation: Navigate,
) -> Result<PickerPage> {
    run_local(state, |workbench| workbench.picker_page(navigation)).await
}

#[tauri::command]
async fn select_directory(
    state: State<'_, Arc<Workbench>>,
    page_id: String,
) -> Result<WorkspaceState> {
    run_local(state, move |workbench| workbench.select_directory(&page_id)).await
}

#[tauri::command]
async fn select_git_clone_source(
    state: State<'_, Arc<Workbench>>,
    page_id: String,
) -> Result<git_creation::LocalSourceChoice> {
    run_local(state, move |wb| wb.select_git_clone_source(&page_id)).await
}

#[tauri::command]
async fn prepare_git_creation(
    state: State<'_, Arc<Workbench>>,
    page_id: String,
    action: git_creation::CreateAction,
) -> Result<git_creation::CreationReview> {
    run_local(state, move |wb| wb.prepare_git_creation(&page_id, action)).await
}

#[tauri::command]
async fn test_svn_checkout(
    state: State<'_, Arc<Workbench>>,
    url: String,
    login: Option<credentials::SvnLogin>,
) -> Result<git_creation::SvnConnection> {
    run_local(state, move |wb| wb.test_svn_checkout(&url, login)).await
}

#[tauri::command]
async fn git_rebase_commits(
    state: State<'_, Arc<Workbench>>,
    id: String,
    base: String,
    head: String,
    branch: String,
) -> Result<Vec<repository::HistoryItem>> {
    run_local(state, move |wb| {
        wb.git_rebase_commits(&id, &base, &head, &branch)
    })
    .await
}

#[tauri::command]
async fn execute_git_creation(
    state: State<'_, Arc<Workbench>>,
    approval_id: String,
) -> Result<git_creation::CreationResult> {
    run_local(state, move |wb| wb.execute_git_creation(&approval_id)).await
}

#[tauri::command]
async fn reopen_workspace(state: State<'_, Arc<Workbench>>, id: String) -> Result<WorkspaceState> {
    run_local(state, move |workbench| workbench.reopen(&id)).await
}

#[tauri::command]
async fn refresh_workspace(state: State<'_, Arc<Workbench>>) -> Result<WorkspaceState> {
    run_local(state, Workbench::refresh).await
}

#[tauri::command]
async fn set_scan_depth(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    depth: u8,
) -> Result<WorkspaceState> {
    run_local(state, move |workbench| {
        workbench.set_depth(&workspace_id, depth)
    })
    .await
}

#[tauri::command]
async fn preferences(state: State<'_, Arc<Workbench>>) -> Result<Preferences> {
    run_local(state, Workbench::preferences).await
}

#[tauri::command]
async fn save_preferences(state: State<'_, Arc<Workbench>>, value: Preferences) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.set_setting("preferences", &value)
    })
    .await
}

#[tauri::command]
async fn operation_log(state: State<'_, Arc<Workbench>>) -> Result<Vec<Operation>> {
    run_local(state, Workbench::operations).await
}

#[tauri::command]
async fn save_export(
    state: State<'_, Arc<Workbench>>,
    page_id: String,
    name: String,
    source: export::ExportSource,
) -> Result<()> {
    run_local(state, move |wb| wb.export(&page_id, &name, source)).await
}

#[tauri::command]
async fn repository_status(state: State<'_, Arc<Workbench>>, id: String) -> Result<ChangeSet> {
    run_local(state, move |workbench| workbench.status(&id)).await
}

#[tauri::command]
async fn repository_ignored_paths(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<IgnoredPaths> {
    run_local(state, move |workbench| workbench.ignored_paths(&id)).await
}

#[tauri::command]
async fn git_external_diff(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: repository::DiffSource,
    paths: Vec<String>,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.git_external_diff(&id, &source, &paths)
    })
    .await
}

#[tauri::command]
async fn legacy_archive(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    offset: u32,
) -> Result<Vec<migration::ArchivedItem>> {
    run_local(state, move |wb| wb.legacy_archive(&workspace_id, offset)).await
}

#[tauri::command]
async fn legacy_report(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    item: String,
    sha256: String,
) -> Result<migration::ArchivedReport> {
    run_local(state, move |wb| {
        wb.legacy_report(&workspace_id, &item, &sha256)
    })
    .await
}

#[tauri::command]
async fn legacy_exclusions(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    scope: migration::LegacyFilterScope,
) -> Result<Vec<String>> {
    run_local(state, move |workbench| {
        workbench.legacy_exclusions(&workspace_id, scope)
    })
    .await
}

#[tauri::command]
async fn launch_repository_tool(
    state: State<'_, Arc<Workbench>>,
    id: String,
    tool: tools::DesktopTool,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.launch_repository_tool(&id, tool)
    })
    .await
}

#[tauri::command]
async fn git_remote_status(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<GitRemoteStatus> {
    run_local(state, move |workbench| workbench.git_remote_status(&id)).await
}

#[tauri::command]
async fn git_references(state: State<'_, Arc<Workbench>>, id: String) -> Result<Vec<GitReference>> {
    run_local(state, move |workbench| workbench.git_references(&id)).await
}

#[tauri::command]
async fn set_git_branch_hidden(
    state: State<'_, Arc<Workbench>>,
    id: String,
    branch: Upstream,
    hidden: bool,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.set_git_branch_hidden(&id, &branch, hidden)
    })
    .await
}

#[tauri::command]
async fn git_reference_folders(app: State<'_, Arc<Workbench>>, id: String) -> Result<Vec<String>> {
    run_local(app, move |wb| wb.git_reference_folders(&id)).await
}

#[tauri::command]
async fn save_git_reference_folders(
    state: State<'_, Arc<Workbench>>,
    id: String,
    folders: Vec<String>,
) -> Result<()> {
    run_local(state, move |wb| wb.save_git_reference_folders(&id, folders)).await
}

#[tauri::command]
async fn git_remote_configuration(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<GitRemoteConfiguration> {
    run_local(state, move |workbench| {
        workbench.git_remote_configuration(&id)
    })
    .await
}

#[tauri::command]
async fn git_stashes(state: State<'_, Arc<Workbench>>, id: String) -> Result<Vec<GitStash>> {
    run_local(state, move |workbench| workbench.git_stashes(&id)).await
}

#[tauri::command]
async fn git_worktrees(state: State<'_, Arc<Workbench>>, id: String) -> Result<Vec<GitWorktree>> {
    run_local(state, move |workbench| workbench.git_worktrees(&id)).await
}

#[tauri::command]
async fn git_head_log(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<Vec<GitHeadMovement>> {
    run_local(state, move |workbench| workbench.git_head_log(&id)).await
}

#[tauri::command]
async fn git_conflict_preview(
    state: State<'_, Arc<Workbench>>,
    id: String,
    path: String,
    side: ConflictSide,
) -> Result<Option<preview::GitConflictPreview>> {
    run_local(state, move |workbench| {
        workbench.git_conflict_preview(&id, &path, side)
    })
    .await
}

#[tauri::command]
async fn git_conflict_editor(
    state: State<'_, Arc<Workbench>>,
    id: String,
    path: String,
) -> Result<GitConflictEditor> {
    run_local(state, move |workbench| {
        workbench.git_conflict_editor(&id, &path)
    })
    .await
}

#[tauri::command]
async fn git_tree(
    state: State<'_, Arc<Workbench>>,
    id: String,
    revision: String,
    directory: String,
) -> Result<repository::GitTreeListing> {
    run_local(state, move |workbench| {
        workbench.git_tree(&id, &revision, &directory)
    })
    .await
}

#[tauri::command]
async fn git_tree_preview(
    state: State<'_, Arc<Workbench>>,
    id: String,
    revision: String,
    path: String,
) -> Result<preview::PreviewSide> {
    run_local(state, move |workbench| {
        workbench.git_tree_preview(&id, &revision, &path)
    })
    .await
}

#[tauri::command]
async fn git_file_blame(
    state: State<'_, Arc<Workbench>>,
    id: String,
    revision: String,
    path: String,
) -> Result<Diff> {
    run_local(state, move |workbench| {
        workbench.git_file_blame(&id, &revision, &path)
    })
    .await
}

#[tauri::command]
async fn svn_path_info(
    state: State<'_, Arc<Workbench>>,
    id: String,
    path: String,
) -> Result<SvnPathInfo> {
    run_local(state, move |workbench| workbench.svn_path_info(&id, &path)).await
}

#[tauri::command]
async fn svn_changelists(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<Vec<repository::SvnChangelist>> {
    run_local(state, move |workbench| workbench.svn_changelists(&id)).await
}

#[tauri::command]
async fn svn_remote_status(
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<repository::SvnRemoteStatus> {
    run_local(state, move |workbench| workbench.svn_remote_status(&id)).await
}

#[tauri::command]
async fn svn_account(
    state: State<'_, Arc<Workbench>>,
    repository_id: Option<String>,
) -> Result<credentials::SvnAccountStatus> {
    run_local(state, move |wb| wb.svn_account(repository_id.as_deref())).await
}

#[tauri::command]
async fn save_svn_account(
    state: State<'_, Arc<Workbench>>,
    repository_id: Option<String>,
    endpoint: Option<String>,
    login: Option<credentials::SvnLogin>,
) -> Result<()> {
    run_local(state, move |wb| {
        wb.save_svn_account(repository_id.as_deref(), endpoint.as_deref(), login)
    })
    .await
}

#[tauri::command]
async fn svn_list(
    state: State<'_, Arc<Workbench>>,
    id: String,
    location: Option<svn_browser::SvnRemotePath>,
) -> Result<svn_browser::SvnListing> {
    run_local(state, move |wb| wb.svn_list(&id, location)).await
}

#[tauri::command]
async fn svn_file_preview(
    state: State<'_, Arc<Workbench>>,
    id: String,
    location: svn_browser::SvnRemotePath,
    encoding: preview::TextEncoding,
) -> Result<preview::Preview> {
    run_local(state, move |wb| {
        wb.svn_remote_preview(&id, &location, encoding)
    })
    .await
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
async fn repository_history(
    state: State<'_, Arc<Workbench>>,
    id: String,
    offset: usize,
    path: Option<String>,
    branch: Option<Upstream>,
    branches: Option<Vec<Upstream>>,
    search: Option<repository::GitHistorySearch>,
    stash: Option<repository::StashTarget>,
) -> Result<Vec<HistoryItem>> {
    run_local(state, move |workbench| {
        let selected = match (branch, branches) {
            (Some(_), Some(_)) => return Err("Ambiguous history selection".into()),
            (Some(single), None) => Some(vec![single]),
            (None, multiple) => multiple,
        };
        workbench.scoped_history(
            &id,
            offset,
            path.as_deref(),
            selected.as_deref(),
            search.as_ref(),
            stash.as_ref(),
        )
    })
    .await
}

#[tauri::command]
async fn revision_details(
    state: State<'_, Arc<Workbench>>,
    id: String,
    revision: String,
    parent: Option<String>,
) -> Result<RevisionDetails> {
    run_local(state, move |workbench| {
        workbench.revision_details(&id, &revision, parent.as_deref())
    })
    .await
}

#[tauri::command]
async fn repository_diff(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: DiffSource,
    encoding: Option<preview::TextEncoding>,
    sha256: Option<String>,
) -> Result<Diff> {
    run_local(state, move |workbench| match encoding {
        Some(encoding) => workbench.diff_with_encoding(
            &id,
            &source,
            encoding,
            sha256.as_deref().ok_or("Missing diff snapshot")?,
        ),
        None => workbench.diff(&id, &source),
    })
    .await
}

#[tauri::command]
async fn repository_preview(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: DiffSource,
    encoding: preview::TextEncoding,
) -> Result<preview::Preview> {
    run_local(state, move |wb| wb.preview(&id, &source, encoding)).await
}

#[tauri::command]
async fn open_preview_pdf(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: DiffSource,
    version: export::PreviewVersion,
    sha256: String,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.open_preview_pdf(&id, &source, version, &sha256)
    })
    .await
}

#[tauri::command]
async fn read_preview_pdf(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: DiffSource,
    version: export::PreviewVersion,
    sha256: String,
) -> Result<tauri::ipc::Response> {
    let bytes = run_local(state, move |wb| {
        wb.read_preview_pdf(&id, &source, version, &sha256)
    })
    .await?;
    Ok(tauri::ipc::Response::new(bytes))
}

#[tauri::command]
async fn prepare_write(
    state: State<'_, Arc<Workbench>>,
    id: String,
    action: WriteAction,
) -> Result<WriteApproval> {
    run_local(state, move |workbench| workbench.prepare_write(&id, action)).await
}

#[tauri::command]
async fn execute_write(
    state: State<'_, Arc<Workbench>>,
    approval_id: String,
    repository_id: String,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.execute_write_for(&approval_id, Some(&repository_id))
    })
    .await
}

fn data_root_from_args(
    mut args: impl Iterator<Item = std::ffi::OsString>,
) -> Result<Option<PathBuf>> {
    let Some(flag) = args.next() else {
        return Ok(None);
    };
    if flag != "--data-root" {
        return Err("Expected --data-root followed by an absolute directory".into());
    }
    let path = args
        .next()
        .map(PathBuf::from)
        .ok_or("Missing data directory")?;
    if !path.is_absolute() || args.next().is_some() {
        return Err("Expected one absolute data directory".into());
    }
    Ok(Some(path))
}

fn data_root() -> Result<Option<PathBuf>> {
    data_root_from_args(std::env::args_os().skip(1))
}

#[tauri::command]
async fn submit_capture(
    state: State<'_, Arc<Workbench>>,
    input: tasks::Capture,
) -> Result<tasks::Task> {
    let workbench = Arc::clone(&state);
    tauri::async_runtime::spawn_blocking(move || workbench.submit_capture(input))
        .await
        .map_err(|_| "The local operation ended unexpectedly")?
}

#[tauri::command]
async fn list_tasks(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    before: Option<String>,
) -> Result<tasks::TaskPage> {
    run_local(state, move |workbench| {
        workbench.tasks(&workspace_id, before.as_deref())
    })
    .await
}

#[tauri::command]
async fn cancel_capture(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    id: String,
) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.cancel_capture(&workspace_id, &id)
    })
    .await
}

#[tauri::command]
async fn read_evidence(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    id: String,
) -> Result<tasks::Evidence> {
    run_local(state, move |workbench| {
        workbench.read_evidence(&workspace_id, &id)
    })
    .await
}

#[tauri::command]
async fn read_capture_snapshot(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    id: String,
) -> Result<tasks::SnapshotInfo> {
    run_local(state, move |workbench| {
        workbench.read_capture_snapshot(&workspace_id, &id)
    })
    .await
}

fn restore_window(window: &tauri::WebviewWindow, workbench: &Workbench) -> tauri::Result<()> {
    if let Ok(Some(geometry)) = workbench.setting::<WindowGeometry>("window") {
        if let Some(monitor) =
            window.monitor_from_point(f64::from(geometry.x) + 60.0, f64::from(geometry.y) + 20.0)?
        {
            let max = monitor.size();
            window.set_size(tauri::PhysicalSize::new(
                geometry.width.min(max.width),
                geometry.height.min(max.height),
            ))?;
            window.set_position(tauri::PhysicalPosition::new(geometry.x, geometry.y))?;
        }
        if geometry.maximized {
            window.maximize()?;
        }
    }
    window.show()
}

#[cfg(not(target_os = "macos"))]
fn webview_data_directory(root: &std::path::Path) -> std::io::Result<PathBuf> {
    let directory = root.join("webview");
    workspace::create_unlinked_directory(&directory).map_err(std::io::Error::other)
}

fn persist_window_geometry(
    workbench: &Workbench,
    position: tauri::PhysicalPosition<i32>,
    size: tauri::PhysicalSize<u32>,
    maximized: bool,
) -> Result<()> {
    let mut geometry = if maximized {
        workbench.setting::<WindowGeometry>("window")?
    } else {
        None
    };
    if geometry.is_none() {
        geometry = Some(WindowGeometry {
            x: position.x,
            y: position.y,
            width: size.width,
            height: size.height,
            maximized,
        });
    }
    if let Some(mut geometry) = geometry {
        geometry.maximized = maximized;
        workbench.set_setting("window", &geometry)?;
    }
    Ok(())
}

fn save_window(window: &tauri::Window, workbench: &Workbench) -> tauri::Result<()> {
    if window.is_minimized()? {
        return Ok(());
    }
    persist_window_geometry(
        workbench,
        window.outer_position()?,
        window.inner_size()?,
        window.is_maximized()?,
    )
    .map_err(std::io::Error::other)?;
    Ok(())
}

#[tauri::command]
async fn ai_configuration(state: State<'_, Arc<Workbench>>) -> Result<ai::AiConfiguration> {
    run_local(state, Workbench::ai_settings).await
}

#[tauri::command]
async fn save_ai_configuration(
    state: State<'_, Arc<Workbench>>,
    id: Option<String>,
    value: ai::AiProfileSettings,
    token: Option<String>,
) -> Result<()> {
    run_local(state, move |wb| wb.save_ai_settings(id, value, token)).await
}

#[tauri::command]
async fn change_ai_profile(
    state: State<'_, Arc<Workbench>>,
    id: String,
    remove: bool,
) -> Result<()> {
    run_local(state, move |wb| wb.change_ai_profile(&id, remove)).await
}

#[tauri::command]
async fn list_ai_models(state: State<'_, Arc<Workbench>>, id: String) -> Result<Vec<String>> {
    run_local(state, move |wb| wb.ai_models(&id)).await
}

#[tauri::command]
async fn prepare_ai(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    scope: ai::AiScope,
    excludes: Vec<String>,
) -> Result<ai::AiApproval> {
    run_local(state, move |wb| {
        wb.prepare_ai(workspace_id, scope, excludes)
    })
    .await
}

#[tauri::command]
async fn execute_ai(state: State<'_, Arc<Workbench>>, id: String) -> Result<ai::AiResult> {
    run_local(state, move |wb| wb.execute_ai(&id)).await
}

#[tauri::command]
async fn pause_ai(state: State<'_, Arc<Workbench>>, id: String) -> Result<bool> {
    run_local(state, move |wb| wb.pause_ai(&id)).await
}

#[tauri::command]
async fn cancel_ai(state: State<'_, Arc<Workbench>>, id: String, discard: bool) -> Result<bool> {
    run_local(state, move |wb| wb.cancel_ai(&id, discard)).await
}

#[tauri::command]
async fn ai_history(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
) -> Result<Vec<ai::AiResult>> {
    run_local(state, move |wb| wb.ai_history(&workspace_id)).await
}

#[tauri::command]
async fn read_ai_result(
    state: State<'_, Arc<Workbench>>,
    workspace_id: String,
    id: String,
) -> Result<ai::AiOutput> {
    run_local(state, move |wb| wb.read_ai_output(&workspace_id, &id)).await
}

#[tauri::command]
async fn update_settings(state: State<'_, Arc<Workbench>>) -> Result<updates::UpdateSettings> {
    run_local(state, updates::settings).await
}

#[tauri::command]
async fn save_update_channel(
    state: State<'_, Arc<Workbench>>,
    channel: updates::Channel,
) -> Result<updates::UpdateSettings> {
    run_local(state, move |wb| updates::save_channel(wb, channel)).await
}

#[tauri::command]
async fn check_update(
    app: tauri::AppHandle,
    state: State<'_, Arc<Workbench>>,
) -> Result<Option<updates::Offer>> {
    updates::check(&app, &state).await
}

#[tauri::command]
async fn install_update(
    app: tauri::AppHandle,
    state: State<'_, Arc<Workbench>>,
    id: String,
) -> Result<()> {
    updates::install(&app, &state, &id).await
}

pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_updater::Builder::new().build())
        .setup(|application| {
            let root = match data_root().map_err(std::io::Error::other)? {
                Some(root) => root,
                None => application.path().app_local_data_dir()?,
            };
            let workbench = Arc::new(Workbench::open(&root).map_err(std::io::Error::other)?);
            application.manage(Arc::clone(&workbench));
            let config = application
                .config()
                .app
                .windows
                .iter()
                .find(|config| config.label == "main")
                .ok_or_else(|| std::io::Error::other("Missing main window configuration"))?;
            let builder = tauri::WebviewWindowBuilder::from_config(application, config)?;
            #[cfg(target_os = "macos")]
            let builder = builder.incognito(true);
            #[cfg(not(target_os = "macos"))]
            let builder = builder.data_directory(
                workspace::display_path(&webview_data_directory(&workbench.root)?).into(),
            );
            let window = builder.build()?;
            restore_window(&window, &workbench)?;
            Ok(())
        })
        .on_window_event(|window, event| {
            if matches!(event, WindowEvent::CloseRequested { .. }) {
                let workbench = window.state::<Arc<Workbench>>();
                if let Err(error) = save_window(window, &workbench) {
                    eprintln!("Unable to save window geometry: {error}");
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            workspace_state,
            browse_directory,
            select_directory,
            select_git_clone_source,
            prepare_git_creation,
            test_svn_checkout,
            git_rebase_commits,
            execute_git_creation,
            reopen_workspace,
            refresh_workspace,
            set_scan_depth,
            preferences,
            save_preferences,
            operation_log,
            save_export,
            migration::import_legacy,
            legacy_archive,
            legacy_report,
            legacy_exclusions,
            repository_status,
            repository_ignored_paths,
            git_external_diff,
            launch_repository_tool,
            git_remote_status,
            git_references,
            set_git_branch_hidden,
            git_reference_folders,
            save_git_reference_folders,
            git_remote_configuration,
            git_stashes,
            git_worktrees,
            git_head_log,
            git_conflict_preview,
            git_conflict_editor,
            git_tree,
            git_tree_preview,
            git_file_blame,
            svn_path_info,
            svn_remote_status,
            svn_changelists,
            svn_account,
            save_svn_account,
            svn_list,
            svn_file_preview,
            repository_history,
            revision_details,
            repository_diff,
            repository_preview,
            open_preview_pdf,
            read_preview_pdf,
            prepare_write,
            execute_write,
            submit_capture,
            list_tasks,
            cancel_capture,
            read_evidence,
            read_capture_snapshot,
            ai_configuration,
            save_ai_configuration,
            change_ai_profile,
            list_ai_models,
            prepare_ai,
            execute_ai,
            pause_ai,
            cancel_ai,
            ai_history,
            read_ai_result,
            update_settings,
            save_update_channel,
            check_update,
            install_update,
        ])
        .build(tauri::generate_context!())
        .expect("DevWorkbench failed to start")
        .run(|app, event| {
            if matches!(event, tauri::RunEvent::Exit)
                && let Ok(mut copies) = app.state::<Arc<Workbench>>().preview_copies.lock()
            {
                copies.clear();
            }
        });
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::OsString;

    #[test]
    fn data_root_argument_requires_one_absolute_directory() {
        let root = std::env::current_dir().unwrap().join("isolated-data");
        let parsed = data_root_from_args(
            [OsString::from("--data-root"), root.clone().into_os_string()].into_iter(),
        )
        .unwrap();
        assert_eq!(parsed, Some(root.clone()));
        assert!(data_root_from_args([OsString::from("--data-root")].into_iter()).is_err());
        assert!(
            data_root_from_args(
                [OsString::from("--data-root"), OsString::from("relative")].into_iter()
            )
            .is_err()
        );
        assert!(
            data_root_from_args(
                [
                    OsString::from("--data-root"),
                    root.into_os_string(),
                    OsString::from("extra")
                ]
                .into_iter()
            )
            .is_err()
        );
    }

    #[test]
    fn separate_data_roots_isolate_database_webview_and_window_state() {
        let fixture = tempfile::tempdir().unwrap();
        let first_root = fixture.path().join("instance-one");
        let second_root = fixture.path().join("instance-two");
        let first = Workbench::open(&first_root).unwrap();
        let second = Workbench::open(&second_root).unwrap();

        #[cfg(not(target_os = "macos"))]
        {
            assert_eq!(
                webview_data_directory(&first.root).unwrap(),
                first.root.join("webview")
            );
            assert_eq!(
                webview_data_directory(&second.root).unwrap(),
                second.root.join("webview")
            );
            assert!(first.root.join("webview").is_dir());
            assert!(second.root.join("webview").is_dir());
        }
        assert_ne!(
            first.root.join("tauri.sqlite3"),
            second.root.join("tauri.sqlite3")
        );
        assert!(first.root.join("tauri.sqlite3").is_file());
        assert!(second.root.join("tauri.sqlite3").is_file());

        persist_window_geometry(
            &first,
            tauri::PhysicalPosition::new(120, 80),
            tauri::PhysicalSize::new(1280, 800),
            false,
        )
        .unwrap();
        let normal = first.setting::<WindowGeometry>("window").unwrap().unwrap();
        assert_eq!(
            (normal.x, normal.y, normal.width, normal.height),
            (120, 80, 1280, 800)
        );
        persist_window_geometry(
            &first,
            tauri::PhysicalPosition::new(0, 0),
            tauri::PhysicalSize::new(1920, 1080),
            true,
        )
        .unwrap();
        let maximized = first.setting::<WindowGeometry>("window").unwrap().unwrap();
        assert_eq!(
            (maximized.x, maximized.y, maximized.width, maximized.height),
            (120, 80, 1280, 800)
        );
        assert!(maximized.maximized);
        assert!(
            second
                .setting::<WindowGeometry>("window")
                .unwrap()
                .is_none()
        );

        drop(first);
        let restarted = Workbench::open(&first_root).unwrap();
        let restored = restarted
            .setting::<WindowGeometry>("window")
            .unwrap()
            .unwrap();
        assert_eq!(
            (restored.x, restored.y, restored.width, restored.height),
            (120, 80, 1280, 800)
        );
        assert!(restored.maximized);
    }

    #[cfg(windows)]
    #[test]
    fn linked_webview_directory_is_rejected() {
        use std::os::windows::fs::symlink_dir;

        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("data");
        let outside = fixture.path().join("outside");
        std::fs::create_dir_all(&root).unwrap();
        std::fs::create_dir(&outside).unwrap();
        if symlink_dir(&outside, root.join("webview")).is_err() {
            eprintln!(
                "Skipping linked WebView directory assertions because symlink creation is unavailable"
            );
            return;
        }
        assert!(webview_data_directory(&root).is_err());
        assert!(Workbench::open(&root.join("linked-child")).is_ok());
        assert!(Workbench::open(&root.join("webview").join("child")).is_err());
        assert!(!outside.join("child").exists());
    }
}
