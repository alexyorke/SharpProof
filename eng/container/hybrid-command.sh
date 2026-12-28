#!/usr/bin/env bash
set -euo pipefail

repo_root="${SHARPPROOF_REPO_ROOT:-/workspace/SharpProof}"
artifacts_export_root="${SHARPPROOF_HYBRID_ARTIFACTS_ROOT:-}"

if [[ $# -eq 0 ]]; then
  echo "Usage: sharpproof-hybrid <sp-command> [arguments...]" >&2
  exit 2
fi
if [[ ! -d "${repo_root}" ]]; then
  echo "SharpProof hybrid repository root is missing: ${repo_root}" >&2
  exit 125
fi

repo_root="$(realpath -e "${repo_root}")"
artifacts_dir="${repo_root}/artifacts"
mkdir -p -- "${artifacts_dir}"

# Serialize builds against the per-worktree native artifacts volume using its
# directory inode so concurrent exec calls cannot corrupt obj/ or bin/.
exec {hybrid_lock_fd}< "${artifacts_dir}"
if ! flock --nonblock "${hybrid_lock_fd}"; then
  echo "Another SharpProof hybrid command owns the private artifacts volume." >&2
  exit 125
fi
# shellcheck disable=SC2329 # A trap calls it.
release_lock() {
  exec {hybrid_lock_fd}<&-
}
trap release_lock EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

# Evidence left by an earlier command must not overwrite newer host files.
find "${artifacts_dir}" -mindepth 1 -maxdepth 1 \
  ! -name bin ! -name obj ! -name toolset ! -name tmp -exec rm -rf -- {} +

export SHARPPROOF_REPO_ROOT="${repo_root}"
cd "${repo_root}"
set +e
# Compiler servers outlive the command, so they must not inherit the lock.
(
  exec {hybrid_lock_fd}<&-
  exec sp "$@"
)
command_status=$?
set -e

if [[ -n "${artifacts_export_root}" && -d "${artifacts_export_root}" ]]; then
  resolved_export="$(realpath -e "${artifacts_export_root}")"
  resolved_artifacts="$(realpath -e "${artifacts_dir}")"
  if [[ "${resolved_export}" != "${resolved_artifacts}" ]]; then
    tar -C "${artifacts_dir}" \
      --exclude='./bin' --exclude='./obj' --exclude='./toolset' --exclude='./tmp' \
      -cf - . | tar -C "${resolved_export}" --no-overwrite-dir -xf -
  fi
fi
exit "${command_status}"
