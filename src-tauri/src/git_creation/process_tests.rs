use std::{
    env,
    fs::{self, File},
    path::Path,
    process::{Command, Stdio},
};

use super::{Duration, Error, Instant, POLL, output, thread};

const FIXTURE_DIRECTORY: &str = "DEVWORKBENCH_GIT_CREATION_TEST_DIRECTORY";
const FIXTURE_MODE: &str = "DEVWORKBENCH_GIT_CREATION_TEST_MODE";

fn worker(directory: &Path, mode: &str) -> Command {
    let mut command = Command::new(env::current_exe().unwrap());
    command
        .args([
            "--exact",
            "git_creation::process::tests::process_tree_worker",
            "--nocapture",
        ])
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .env(FIXTURE_DIRECTORY, directory)
        .env(FIXTURE_MODE, mode);
    command
}

#[test]
fn process_tree_worker() {
    let Some(mode) = env::var_os(FIXTURE_MODE) else {
        return;
    };
    let directory = env::var_os(FIXTURE_DIRECTORY).unwrap();
    let directory = Path::new(&directory);
    if mode == "alone" {
        return;
    }
    if mode == "nonzero" {
        std::process::exit(1);
    }
    if mode == "helper" {
        let lock = File::create(directory.join("helper.lock")).unwrap();
        lock.lock().unwrap();
        fs::write(directory.join("helper.ready"), []).unwrap();
        thread::sleep(Duration::from_secs(15));
        return;
    }
    let mut helper = worker(directory, "helper").spawn().unwrap();
    let deadline = Instant::now() + Duration::from_secs(4);
    while !directory.join("helper.ready").is_file() {
        assert!(Instant::now() < deadline, "helper did not start");
        thread::sleep(POLL);
    }
    if mode == "exiting" {
        // Only this isolated worker exits; its helper must keep the stdout pipe open.
        std::process::exit(0);
    }
    helper.wait().unwrap();
}

#[test]
fn cleanup_preserves_the_exit_status_of_a_lone_process() {
    let temp = tempfile::tempdir().unwrap();
    let run = |mode| output(worker(temp.path(), mode), 4096, Duration::from_secs(5));
    run("alone").unwrap();
    assert_eq!(run("nonzero"), Err(Error::Exit(1)));
}

#[test]
fn command_and_output_timeouts_terminate_the_helper() {
    for (mode, expected) in [
        ("running", Error::CommandTimedOut),
        ("exiting", Error::OutputTimedOut),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let result = output(worker(temp.path(), mode), 4096, Duration::from_secs(5));
        assert_eq!(result, Err(expected), "{mode}");
        assert!(temp.path().join("helper.ready").is_file());
        let lock = File::options()
            .read(true)
            .write(true)
            .open(temp.path().join("helper.lock"))
            .unwrap();
        let deadline = Instant::now() + Duration::from_secs(2);
        while lock.try_lock().is_err() {
            assert!(Instant::now() < deadline, "helper survived {mode} timeout");
            thread::sleep(POLL);
        }
    }
}
