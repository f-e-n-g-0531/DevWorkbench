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
  }
' "$log"
exit "$status"
