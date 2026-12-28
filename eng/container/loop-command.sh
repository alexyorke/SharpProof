#!/usr/bin/env bash
set -euo pipefail

source_root="${SHARPPROOF_LOOP_SOURCE_ROOT:-/workspace/HostSource}"
target_root="${SHARPPROOF_REPO_ROOT:-/workspace/SharpProof}"
artifacts_root="${SHARPPROOF_LOOP_ARTIFACTS_ROOT:-/workspace/LoopArtifacts}"
origin_url="${SHARPPROOF_ORIGIN_URL:-}"

if [[ $# -eq 0 ]]; then
  echo "Usage: sharpproof-loop <sp-command> [arguments...]" >&2
  exit 2
fi
if [[ ! -d "${source_root}" ]]; then
  echo "SharpProof loop source is missing: ${source_root}" >&2
  exit 125
fi
if [[ -z "${origin_url}" ||
  "${origin_url}" == *$'\n'* ||
  "${origin_url}" == *$'\r'* ]]; then
  echo "SharpProof loop origin URL is missing or invalid." >&2
  exit 125
fi

source_root="$(realpath -e "${source_root}")"
artifacts_root="$(realpath -e "${artifacts_root}")"
target_parent="$(realpath -e "$(dirname "${target_root}")")"
target_root="${target_parent}/$(basename "${target_root}")"
if [[ "${target_root}" = "/" || "${target_root}" = "${source_root}" ]]; then
  echo "SharpProof loop target must be a separate private workspace." >&2
  exit 125
fi
case "${target_root}" in
  /workspace/*) ;;
  *)
    echo "SharpProof loop target must remain under /workspace." >&2
    exit 125
    ;;
esac

# Lock the shared volume's directory inode, rather than a removable file in
# one container's /tmp. Cloning into this directory does not replace its inode.
mkdir -p -- "${target_root}"
exec {loop_lock_fd}< "${target_root}"
if ! flock --nonblock "${loop_lock_fd}"; then
  echo "Another SharpProof loop command owns the private build workspace." >&2
  exit 125
fi
# shellcheck disable=SC2329 # A trap calls it.
release_lock() {
  exec {loop_lock_fd}<&-
}
trap release_lock EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

trust_git_directory() {
  local path="$1"
  if ! git config --global --get-all safe.directory 2> /dev/null |
    grep -Fxq -- "${path}"; then
    git config --global --add safe.directory "${path}"
  fi
}

trust_git_directory "${source_root}"
if ! git -C "${source_root}" rev-parse --is-inside-work-tree \
  > /dev/null 2>&1; then
  echo "SharpProof loop source must be a Git checkout visible in Docker." >&2
  exit 125
fi
source_git_directory="$(git -C "${source_root}" rev-parse --absolute-git-dir)"
trust_git_directory "${source_git_directory}"
source_head="$(git -C "${source_root}" rev-parse HEAD)"

work_root="$(mktemp -d /tmp/sharpproof-loop.XXXXXXXX)"
# shellcheck disable=SC2329 # A trap calls it.
cleanup() {
  rm -rf -- "${work_root}"
  release_lock
}
trap cleanup EXIT

# List the source paths that can differ from HEAD. When the host wrapper
# precomputes this NUL-delimited manifest natively on Windows, reading it skips
# walking the bind-mounted tree over 9P (tens of seconds -> sub-second).
# Otherwise fall back to scanning inside the container: size and modification
# time find tracked edits, while untracked files are listed concurrently.
source_manifest="${work_root}/source-files"
host_manifest="${SHARPPROOF_LOOP_SOURCE_MANIFEST:-}"
if [[ -n "${host_manifest}" ]]; then
  if [[ ! -f "${host_manifest}" || ! -r "${host_manifest}" ]]; then
    echo "SharpProof loop source manifest is unreadable: ${host_manifest}" >&2
    exit 125
  fi
  : > "${source_manifest}"
  while IFS= read -r -d '' manifest_path; do
    if [[ -z "${manifest_path}" || "${manifest_path}" == /* ||
      "${manifest_path}" == ".." || "${manifest_path}" == ../* ||
      "${manifest_path}" == */.. || "${manifest_path}" == */../* ]]; then
      echo "SharpProof loop source manifest contains an unsafe path: ${manifest_path}" >&2
      exit 125
    fi
    printf '%s\0' "${manifest_path}" >> "${source_manifest}"
  done < "${host_manifest}"
else
  git -C "${source_root}" -c core.checkStat=minimal -c core.trustctime=false diff \
    --name-only --no-renames --no-ext-diff --ignore-submodules=all -z HEAD -- . \
    > "${source_manifest}.tracked" &
  tracked_listing=$!
  git -C "${source_root}" ls-files -z \
    --others --exclude-standard -- > "${source_manifest}"
  git -C "${source_root}" ls-files -z \
    --others --ignored --exclude-standard -- nupkgs/ >> "${source_manifest}"
  wait "${tracked_listing}"
  cat -- "${source_manifest}.tracked" >> "${source_manifest}"
fi

if [[ ! -d "${target_root}/.git" ]]; then
  if [[ -d "${target_root}" ]] &&
    find "${target_root}" -mindepth 1 -maxdepth 1 -print -quit |
    grep -q .; then
    echo "SharpProof loop workspace is nonempty but is not a Git checkout." >&2
    exit 125
  fi
  git clone --quiet --shared --no-checkout \
    "${source_root}" "${target_root}"
fi

trust_git_directory "${target_root}"
if git -C "${target_root}" remote get-url origin > /dev/null 2>&1; then
  git -C "${target_root}" remote set-url origin "${origin_url}"
else
  git -C "${target_root}" remote add origin "${origin_url}"
fi
# Unlike the Docker Desktop bind-mounted source, this private Linux volume
# preserves executable bits. Keep its tracked modes canonical.
git -C "${target_root}" config core.filemode true

# Build output stays in this volume, because writing bin/ and obj/ to the host
# mount is slow. Evidence is exported after the command.
if [[ -L "${target_root}/artifacts" ]]; then
  rm -f -- "${target_root}/artifacts"
fi
mkdir -p -- "${target_root}/artifacts"
# Evidence left by an earlier command must not overwrite newer host files.
find "${target_root}/artifacts" -mindepth 1 -maxdepth 1 \
  ! -name bin ! -name obj ! -name toolset ! -name tmp -exec rm -rf -- {} +
if ! grep -Fxq '/artifacts' "${target_root}/.git/info/exclude"; then
  printf '/artifacts\n' >> "${target_root}/.git/info/exclude"
fi

# Build the wanted tree, then write only the files whose content differs, so the
# other timestamps still tell MSBuild that nothing changed. The loop index
# records what the previous command wrote.
wanted_index="${work_root}/index"
loop_index="${target_root}/.git/sharpproof-loop-index"
GIT_INDEX_FILE="${wanted_index}" git -C "${target_root}" read-tree "${source_head}"
GIT_INDEX_FILE="${wanted_index}" git -C "${source_root}" \
  --git-dir="${target_root}/.git" --work-tree="${source_root}" \
  -c core.filemode=false \
  update-index --add --remove --replace -z --stdin < "${source_manifest}"
wanted_tree="$(GIT_INDEX_FILE="${wanted_index}" git -C "${target_root}" write-tree)"
GIT_INDEX_FILE="${loop_index}" git -C "${target_root}" \
  read-tree --reset -u "${wanted_tree}"
GIT_INDEX_FILE="${loop_index}" git -C "${target_root}" clean -fdq
# Present the edits as the finite tasks do: uncommitted changes against HEAD.
git -C "${target_root}" update-ref --no-deref HEAD "${source_head}"
git -C "${target_root}" reset --quiet
git -C "${target_root}" add --intent-to-add --all -- .
echo "SharpProof loop: workspace synchronized after ${SECONDS}s." >&2

export SHARPPROOF_REPO_ROOT="${target_root}"
if [[ "$1" == oss-audit ]]; then
  export SHARPPROOF_OSS_AUDIT_INPUT_ROOT="${artifacts_root}/oss-audit"
fi
cd "${target_root}"
set +e
# Compiler servers outlive the command, so they must not inherit the lock.
(
  exec {loop_lock_fd}<&-
  exec sp "$@"
)
command_status=$?
set -e
tar -C "${target_root}/artifacts" \
  --exclude='./bin' --exclude='./obj' --exclude='./toolset' --exclude='./tmp' \
  -cf - . | tar -C "${artifacts_root}" --no-overwrite-dir -xf -
exit "${command_status}"
