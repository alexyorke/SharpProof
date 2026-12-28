#!/usr/bin/env bash
set -euo pipefail

repo_root="${SHARPPROOF_REPO_ROOT:-/workspace/SharpProof}"
command_name="${1:-dev}"
if [[ $# -gt 0 ]]; then
  shift
fi

if [[ "$(id -u)" = "0" ]] && id sharpproof > /dev/null 2>&1; then
  install -d -o sharpproof -g sharpproof \
    /home/sharpproof/.nuget \
    /home/sharpproof/.nuget/NuGet \
    /home/sharpproof/.nuget/packages \
    /home/sharpproof/.nuget/packages/.scratch \
    /home/sharpproof/.dotnet \
    /run/sharpproof-leases \
    "${repo_root}"
  if [[ "${command_name}" != "dev" && "${command_name}" != "doctor" ]] ||
    [[ -n "${SHARPPROOF_HYBRID_ARTIFACTS_ROOT:-}" ]]; then
    install -d -o sharpproof -g sharpproof "${repo_root}/artifacts"
  fi
  if [[ "${command_name}" = "coverage-merge" ]]; then
    install -d -o sharpproof -g sharpproof "${repo_root}/artifacts/coverage"
    rm -f -- "${repo_root}/artifacts/coverage/summary.md" "${repo_root}/artifacts/coverage/uncovered-lines.txt"
  elif [[ "${command_name}" = "scan-image" ]]; then
    rm -f -- "${repo_root}/artifacts/toolchain-vulnerabilities.json"
  fi
  if [[ "${SHARPPROOF_LONGFUZZ_OUTPUT:-}" = /workspace/LongFuzzOutput ]]; then
    # CI supplies a fresh dedicated bind mount so progress is visible before
    # the private task workspace exports its other evidence.
    install -d -o sharpproof -g sharpproof /workspace/LongFuzzOutput
  fi
  export HOME=/home/sharpproof
  exec runuser --user sharpproof --preserve-environment -- \
    /usr/local/bin/sharpproof-container "${command_name}" "$@"
fi

container_contract="${SHARPPROOF_CONTAINER_CONTRACT:-}"
if [[ -z "${container_contract}" || ! -f "${container_contract}" ]]; then
  echo "SharpProof canonical container contract is missing." >&2
  exit 125
fi

if [[ "$(uname -s)" != "Linux" || "$(uname -m)" != "x86_64" ]]; then
  echo "SharpProof verification requires the canonical linux/amd64 container." >&2
  exit 125
fi

source_has_git=false
if git_directory="$(git -c safe.directory="${repo_root}" -C "${repo_root}" \
  rev-parse --absolute-git-dir 2> /dev/null)"; then
  source_has_git=true
  git config --global --add safe.directory "${repo_root}"
  git config --global --add safe.directory "${git_directory}"
fi

unset SHARPPROOF_GOLDEN_SOURCE_ROOT
if [[ "${command_name}" = "doctor" ]]; then
  # Inspect the selected consumer and its existing imports/assets in place.
  # A disposable task clone intentionally omits ignored restore outputs.
  cd "${repo_root}"
  exec pwsh -NoLogo -NoProfile -File ./eng/scripts/Invoke-SharpProofDoctor.ps1 "$@"
fi

warn_if_tooling_stale() {
  local workspace_container="${repo_root}/eng/container"
  if [[ ! -f "${workspace_container}/toolchain.json" || ! -f /opt/sharpproof/toolchain.json ]]; then
    return 0
  fi
  local drifted=() pair image_file workspace_rel workspace_file image_hash workspace_hash
  for pair in \
    "/opt/sharpproof/toolchain.json:eng/container/toolchain.json" \
    "/opt/sharpproof/Dockerfile:eng/container/Dockerfile" \
    "/usr/local/bin/sharpproof-container:eng/container/entrypoint.sh" \
    "/opt/sharpproof/lint/package.json:eng/lint/package.json" \
    "/opt/sharpproof/lint/package-lock.json:eng/lint/package-lock.json"; do
    image_file="${pair%%:*}"
    workspace_rel="${pair#*:}"
    workspace_file="${repo_root}/${workspace_rel}"
    if [[ -f "${image_file}" && -f "${workspace_file}" ]]; then
      image_hash="$(tr -d '\r' < "${image_file}" | sha256sum | awk '{print $1}')"
      workspace_hash="$(tr -d '\r' < "${workspace_file}" | sha256sum | awk '{print $1}')"
      if [[ "${image_hash}" != "${workspace_hash}" ]]; then
        drifted+=("${workspace_rel}")
      fi
    fi
  done
  export SHARPPROOF_ENTRYPOINT_FRESHNESS_CHECKED=1
  if ((${#drifted[@]} > 0)); then
    echo "WARNING: Running tooling image is stale relative to workspace (${drifted[*]}). Run './ci.sh doctor' for details, or refresh with 'SHARPPROOF_IMAGE_REGISTRY=ghcr.io/alexyorke/sharpproof-tooling ./ci.sh image-pull' or './ci.sh image'." >&2
    if [[ "${SHARPPROOF_REQUIRE_FRESH_IMAGE:-}" == 1 ]]; then
      exit 2
    fi
  fi
}

warn_if_tooling_stale

if [[ "${command_name}" = "dev" ]]; then
  exec /bin/bash "$@"
fi

if [[ "${command_name}" = "scan-image" || "${command_name}" = "coverage-merge" ]]; then
  # Inspect the running container rootfs or merge bind-mounted coverage shards
  # directly in place without cloning the repository into /tmp.
  cd "${repo_root}"
  exec pwsh -NoLogo -NoProfile -File ./eng/scripts/Invoke-SharpProofContainer.ps1 \
    -Command "${command_name}" "$@"
fi

case "${command_name}" in
  test | test-changed | semantic-tests | portable-tests | worker-tests | package-tests)
    golden_source_root="$(realpath -e "${SHARPPROOF_LOOP_SOURCE_ROOT:-${repo_root}}")"
    if [[ ! -f "${golden_source_root}/SharpProof.slnx" ||
      ! -f "${golden_source_root}/eng/Versions.props" ]]; then
      echo "SharpProof golden source root is not a repository." >&2
      exit 125
    fi
    export SHARPPROOF_GOLDEN_SOURCE_ROOT="${golden_source_root}"
    ;;
  *)
    unset SHARPPROOF_UPDATE_GOLDEN
    ;;
esac

requires_clean_exact_commit_source() {
  case "$1" in
    nightly | fuzz-nightly | pack | pack-tool)
      return 0
      ;;
    *)
      return 1
      ;;
  esac
}

requires_git_source() {
  if requires_clean_exact_commit_source "$1"; then
    return 0
  fi
  case "$1" in
    layout | lint | quick | pr | security | pr-gates | test-changed | coverage)
      return 0
      ;;
    *)
      return 1
      ;;
  esac
}

assert_clean_exact_commit_source() {
  # "dirty" still reports a submodule whose commit differs from the superproject's pinned commit,
  # but it does not inspect a submodule's working tree, so it needs no submodule git metadata for
  # that part. Working-tree edits inside a submodule are therefore not checked by this guard.
  if ! git -C "${repo_root}" diff --quiet --ignore-submodules=dirty -- ||
    ! git -C "${repo_root}" diff --cached --quiet \
      --ignore-submodules=dirty "${source_commit}" --; then
    echo "SharpProof ${command_name} requires clean exact-commit source; tracked index or working-tree changes were found." >&2
    exit 2
  fi

  local untracked_path
  while IFS= read -r -d '' untracked_path; do
    case "${untracked_path}" in
      nupkgs/*)
        # Package jobs receive the exact package archives; other source remains forbidden.
        ;;
      *)
        echo "SharpProof ${command_name} requires clean exact-commit source; an untracked source path was found." >&2
        exit 2
        ;;
    esac
  done < <(git -C "${repo_root}" ls-files \
    --others --exclude-standard -z --)
}

if requires_git_source "${command_name}" &&
  [[ "${source_has_git}" != "true" ]]; then
  echo "SharpProof ${command_name} requires accessible Git metadata for source comparison or certifying evidence. For host Git worktrees, run: pwsh -File eng/scripts/Invoke-SharpProof.ps1 ${command_name} (the wrapper mounts resolved Git metadata read-only)." >&2
  exit 2
fi

if [[ "${source_has_git}" = "true" ]]; then
  # Pin the tree once for the cleanliness check, checkout and edit comparison.
  source_commit="$(git -C "${repo_root}" rev-parse HEAD)"
fi
if requires_clean_exact_commit_source "${command_name}"; then
  assert_clean_exact_commit_source
fi

task_root="$(mktemp -d /tmp/sharpproof-task.XXXXXXXX)"
mkdir -p "${repo_root}/artifacts"
if [[ "${source_has_git}" = "true" ]]; then
  git clone --quiet --shared --no-checkout "${repo_root}" "${task_root}"
  git config --global --add safe.directory "${task_root}"
  source_origin="$(git -C "${repo_root}" remote get-url origin 2> /dev/null || true)"
  if [[ -n "${source_origin}" ]]; then
    git -C "${task_root}" remote set-url origin "${source_origin}"
  fi
  git -C "${task_root}" checkout --quiet --detach "${source_commit}"
  # Docker Desktop bind mounts do not preserve meaningful Git executable
  # bits. Ignore their synthetic working-tree modes in the disposable clone;
  # real mode changes committed between Git trees remain part of comparisons.
  git -C "${task_root}" config core.filemode false
  # The Windows wrapper checked tracked edits, untracked files and ignored
  # nupkgs on the host for this invocation. Only reuse that result for the
  # same checkout, and only for impacted preflight commands.
  host_checked=false
  case "${command_name}" in
    layout | docs | format-check | lint | security | coverage-changed | test | corpus | samples)
      if [[ "${GITHUB_ACTIONS:-}" != true && "${SHARPPROOF_PREFLIGHT_CLEAN_HEAD:-}" == "${source_commit}" ]]; then
        host_checked=true
      fi
      ;;
  esac
  if [[ "${host_checked}" = false ]]; then
    # The disposable clone never initializes submodules, so the parent tree is the
    # whole source. --ignore-submodules=all keeps the comparison away from each
    # submodule's git directory; that directory is unreachable from inside the
    # container when the checkout is a Git worktree, and a submodule with
    # CRLF-normalized files would otherwise look dirty.
    # The host wrote the index, and a bind mount does not reproduce the host's
    # inode, owner or change time, so git would read every file to compare them:
    # about a minute on Docker Desktop for Windows. Size and modification time
    # find the edits to copy. An edit that keeps both is missed. The checks for
    # certifying commands above still compare contents.
    source_diff=(git -C "${repo_root}" -c core.checkStat=minimal -c core.trustctime=false diff)
    # Certifying tasks must keep the checked-out tree even if new edits or a
    # commit appear on the host after the clean-source check.
    if ! requires_clean_exact_commit_source "${command_name}" &&
      ! "${source_diff[@]}" --quiet --ignore-submodules=all "${source_commit}" --; then
      "${source_diff[@]}" \
        --binary --full-index --no-ext-diff --ignore-submodules=all "${source_commit}" -- . |
        git -C "${task_root}" apply \
          --binary --whitespace=nowarn -
    fi
    while IFS= read -r -d '' untracked_path; do
      if requires_clean_exact_commit_source "${command_name}" && [[ "${untracked_path}" != nupkgs/* ]]; then
        continue
      fi
      mkdir -p -- "${task_root}/$(dirname -- "${untracked_path}")"
      cp -a -- \
        "${repo_root}/${untracked_path}" \
        "${task_root}/${untracked_path}"
    done < <(git -C "${repo_root}" ls-files \
      --others --exclude-standard -z --)
    # Package jobs download immutable archives under nupkgs/. Those file
    # extensions are intentionally ignored by Git, so the general untracked
    # copy above cannot see them. Preserve only ignored package-job inputs;
    # do not broaden the snapshot to other ignored build output.
    while IFS= read -r -d '' package_path; do
      mkdir -p -- "${task_root}/$(dirname -- "${package_path}")"
      cp -a -- \
        "${repo_root}/${package_path}" \
        "${task_root}/${package_path}"
    done < <(git -C "${repo_root}" ls-files \
      --others --ignored --exclude-standard -z -- nupkgs/)
  fi
else
  tar \
    --exclude='./artifacts' \
    --exclude='./.git' \
    --exclude='*/bin' \
    --exclude='*/bin/*' \
    --exclude='*/obj' \
    --exclude='*/obj/*' \
    --exclude='./.vs' \
    --exclude='./.baseline-check' \
    --exclude='./.claude' \
    --exclude='./.claude/*' \
    -C "${repo_root}" -cf - . | tar -C "${task_root}" -xf -
fi
mkdir -p "${task_root}/artifacts"
if [[ "${source_has_git}" = "true" ]] &&
  [[ -d "${task_root}/.git" ]]; then
  # Keep generated task artifacts outside tracked-file discovery.
  printf '/artifacts\n' >> "${task_root}/.git/info/exclude"
  # Include copied additions in changed-line checks and remove deleted paths
  # from tracked-file discovery after moves. Only the disposable task index
  # is modified; existing content edits remain unstaged.
  git -C "${task_root}" add --intent-to-add --all -- .
fi
export SHARPPROOF_REPO_ROOT="${task_root}"
if [[ "${command_name}" == oss-audit ]]; then
  # The audit reads the oss-corpus outputs from the bind-mounted checkout; the
  # disposable task clone never contains ignored artifacts.
  export SHARPPROOF_OSS_AUDIT_INPUT_ROOT="${repo_root}/artifacts/oss-audit"
fi
cd "${task_root}"
set +e
lease_prefix=()
if [[ "${GITHUB_ACTIONS:-}" != "true" && "${SHARPPROOF_CONCURRENCY_LEASE:-1}" != "0" && -x /usr/local/bin/sharpproof-lease-exec ]]; then
  lease_prefix=(/usr/local/bin/sharpproof-lease-exec --kind job --)
fi
if [[ "${command_name}" == arcade ]]; then
  "${lease_prefix[@]}" bash ./eng/build.sh "$@"
else
  "${lease_prefix[@]}" pwsh -NoLogo -NoProfile -File ./eng/scripts/Invoke-SharpProofContainer.ps1 \
    -Command "${command_name}" "$@"
fi
task_status=$?
set -e
# Export evidence and packages on success or failure. Compiler intermediates,
# tool restore output and temporary build roots stay in the disposable task.
tar -C "${task_root}/artifacts" \
  --exclude='./bin' --exclude='./obj' --exclude='./toolset' --exclude='./tmp' \
  -cf - . | tar -C "${repo_root}/artifacts" --no-overwrite-dir -xf -
exit "${task_status}"
