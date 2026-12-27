fn main() {
    println!("cargo:rerun-if-env-changed=DEVWORKBENCH_UPDATER_PUBLIC_KEY");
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
        "import_legacy",
        "repository_status",
        "repository_history",
        "repository_diff",
        "repository_preview",
        "prepare_write",
        "execute_write",
        "submit_capture",
        "list_tasks",
        "cancel_capture",
        "read_evidence",
        "ai_configuration",
        "save_ai_configuration",
        "list_ai_models",
        "prepare_ai",
        "execute_ai",
        "ai_history",
        "read_ai_result",
        "update_settings",
        "save_update_channel",
        "check_update",
        "install_update",
    ]);
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(manifest))
        .expect("Cannot build DevWorkbench command permissions");
}
