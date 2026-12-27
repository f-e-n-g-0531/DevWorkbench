fn main() {
    let manifest = tauri_build::AppManifest::new().commands(&[
        "workspace_state",
        "browse_directory",
        "select_directory",
        "reopen_workspace",
        "refresh_workspace",
        "set_scan_depth",
        "preferences",
        "save_preferences",
        "operation_log",
        "repository_status",
        "repository_history",
        "repository_diff",
        "prepare_write",
        "execute_write",
        "submit_capture",
        "list_tasks",
        "cancel_capture",
        "read_evidence",
    ]);
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(manifest))
        .expect("Cannot build DevWorkbench command permissions");
}
