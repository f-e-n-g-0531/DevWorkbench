#!/usr/bin/env bash
set -euo pipefail

# Keep the original Cargo output and exit status. Only publish source locations,
# compiler codes and test identifiers in annotations, never assertion values.
phase=$1
shift
log=$(mktemp "${BUILD_ROOT:?}/cargo-$phase.XXXXXX")
trap 'rm -f "$log"' EXIT
if cargo "$phase" --manifest-path src-tauri/Cargo.toml --target "${APP_TARGET:?}" --locked "$@" 2>&1 | tee "$log"; then
  exit 0
else
  status=$?
fi
awk '
  { sub(/\r$/, ""); gsub(/\\/, "/") }
  /^error(\[E[0-9]+\])?:/ { code=$1; diagnostic=1 }
  diagnostic && $1 == "-->" && $2 ~ /^src\/[A-Za-z0-9_\/.+-]+\.rs:[0-9]+:[0-9]+$/ {
    print "::error::Rust " code " " $2; diagnostic=0
  }
  /^test [A-Za-z0-9_:]+ \.\.\. FAILED$/ { print "::error::Failed Rust test: " $2 }
  /panicked at src\/[A-Za-z0-9_\/.+-]+\.rs:[0-9]+:[0-9]+:/ {
    match($0, /src\/[A-Za-z0-9_\/.+-]+\.rs:[0-9]+:[0-9]+:/)
    print "::error::Rust panic at " substr($0, RSTART, RLENGTH-1)
    panic_detail = 1
    next
  }
  panic_detail {
    # Classify only the line immediately following a panic. Do not copy its text.
    panic_detail = 0
    if (/Err.*SVN did not complete the operation/) print "::error::SVN mutation command failed"
    if (/Err.*SVN could not verify the final working copy/) print "::error::SVN result verification failed"
    if (/Err.*The repository changed\. Review the selection again/) print "::error::Approval fingerprint changed"
    if (/Err.*The data directory is in use/) print "::error::Data directory lock in use"
    if (match($0, /Os \{ code: [0-9]+,/)) {
      os_code = substr($0, RSTART+11, RLENGTH-12)
      if (os_code ~ /^[0-9]+$/ && length(os_code) <= 10) print "::error::OS error code " os_code
    }
  }
' "$log"
exit "$status"
