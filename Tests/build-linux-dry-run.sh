#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
test_root="$(mktemp -d)"
trap 'rm -rf "$test_root"' EXIT

DIST_DIR="$test_root/dist" BUNDLE_NAME=dry-run-test \
  "$repo_root/scripts/build-linux.sh" --dry-run --release --version v6.2.0-linux.2 \
  > "$test_root/output.log" 2>&1 || { cat "$test_root/output.log"; exit 1; }

grep -q 'Release published: v6.2.0-linux.2' "$test_root/output.log"
[[ ! -e "$test_root/dist" ]]
printf 'PASS: Linux release dry run completes without creating output\n'
