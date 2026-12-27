mod repository;
mod tasks;
mod workspace;

use std::{path::PathBuf, sync::Arc};

use repository::{ChangeSet, Diff, DiffSource, HistoryItem, WriteAction, WriteApproval};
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
    run_local(state, |workbench| workbench.state(false)).await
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
async fn repository_status(state: State<'_, Arc<Workbench>>, id: String) -> Result<ChangeSet> {
    run_local(state, move |workbench| workbench.status(&id)).await
}

#[tauri::command]
async fn repository_history(
    state: State<'_, Arc<Workbench>>,
    id: String,
    offset: usize,
) -> Result<Vec<HistoryItem>> {
    run_local(state, move |workbench| workbench.history(&id, offset)).await
}

#[tauri::command]
async fn repository_diff(
    state: State<'_, Arc<Workbench>>,
    id: String,
    source: DiffSource,
) -> Result<Diff> {
    run_local(state, move |workbench| workbench.diff(&id, &source)).await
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
async fn execute_write(state: State<'_, Arc<Workbench>>, approval_id: String) -> Result<()> {
    run_local(state, move |workbench| {
        workbench.execute_write(&approval_id)
    })
    .await
}

fn data_root() -> Result<Option<PathBuf>> {
    let mut args = std::env::args_os().skip(1);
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
) -> Result<Vec<tasks::Task>> {
    run_local(state, move |workbench| workbench.tasks(&workspace_id)).await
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

fn save_window(window: &tauri::Window, workbench: &Workbench) -> tauri::Result<()> {
    if window.is_minimized()? {
        return Ok(());
    }
    let maximized = window.is_maximized()?;
    let mut geometry = if maximized {
        workbench.setting::<WindowGeometry>("window").ok().flatten()
    } else {
        None
    };
    if geometry.is_none() {
        let position = window.outer_position()?;
        let size = window.inner_size()?;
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
        let _ = workbench.set_setting("window", &geometry);
    }
    Ok(())
}

pub fn run() {
    tauri::Builder::default()
        .setup(|application| {
            let root = match data_root().map_err(std::io::Error::other)? {
                Some(root) => root,
                None => application.path().app_local_data_dir()?,
            };
            let workbench = Arc::new(Workbench::open(&root).map_err(std::io::Error::other)?);
            application.manage(Arc::clone(&workbench));
            if let Some(window) = application.get_webview_window("main") {
                restore_window(&window, &workbench)?;
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            if matches!(event, WindowEvent::CloseRequested { .. }) {
                let workbench = window.state::<Arc<Workbench>>();
                let _ = save_window(window, &workbench);
            }
        })
        .invoke_handler(tauri::generate_handler![
            workspace_state,
            browse_directory,
            select_directory,
            reopen_workspace,
            refresh_workspace,
            set_scan_depth,
            preferences,
            save_preferences,
            operation_log,
            repository_status,
            repository_history,
            repository_diff,
            prepare_write,
            execute_write,
            submit_capture,
            list_tasks,
            cancel_capture,
            read_evidence,
        ])
        .run(tauri::generate_context!())
        .expect("DevWorkbench failed to start");
}
