#!/usr/bin/env bash
# The whole CI, runnable locally. GitHub Actions runs each lane on its own
# runner by calling this script; nothing else in .github decides what runs.
#
#   ./ci.sh                 build the image, run every lane in order, merge coverage
#   ./ci.sh ci              mirror all 12 CI lanes in parallel with exact CI parity and merge coverage
#                           (--jobs N, --merge-master, --base <ref>, --no-fetch, --fail-fast, [lane ...])
#   ./ci.sh build projects  run the named lanes
#   ./ci.sh preflight       run impacted CI gates vs origin/master (--base <ref>, --full, --plan)
#   ./ci.sh doctor          verify local tooling image freshness, drift, and container doctor
#   ./ci.sh --ci-parity ... mirror CI's CPU/memory/tmpfs limits and environment (--clean-cache for fresh volumes)
#   ./ci.sh tooling <cmd>   run a tooling command with worktree and parity wiring
#   ./ci.sh image           build the tooling image (or pull it; see pull_or_build_image)
#   ./ci.sh image-pull      try only the verified cache, before restoring build inputs
#   ./ci.sh coverage        merge artifacts/coverage/**/lines.tsv inside the canonical container
#   ./ci.sh scan-image      scan the canonical tooling image rootfs with Grype inside the container
#   ./ci.sh nightly oss-census fuzz-0  scheduled lanes (nightly.yml); release-packages (release.yml)
#   ./ci.sh oss-audit       audit every extracted corpus repository (oss-audit.yml, after its extractions)
#   ./ci.sh --list          print the lane names as JSON (the CI matrix)
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
# Git Bash on Windows would otherwise rewrite container paths.
export MSYS_NO_PATHCONV=1
# compose.yaml names images after the Compose project, which defaults to the
# lowercased directory name.
project="${COMPOSE_PROJECT_NAME:-$(basename "$PWD" | tr '[:upper:]' '[:lower:]' | tr -cd 'a-z0-9_-')}"
export COMPOSE_PROJECT_NAME="$project"
image="${SHARPPROOF_TOOLING_IMAGE:-${project}-tooling:local}"

lanes=(
  build
  worker-a4 worker-b projects gates-corpus-b gates-shards
  package-0 package-1 package-2 package-3
  self-apply repository
)

# Extra Compose override files for one compose_run call.
compose_overrides=()
clean_cache=0
clean_nuget_volume=""
clean_dotnet_volume=""

enable_ci_parity() {
  export SHARPPROOF_CONTAINER_CPU_LIMIT=4
  export SHARPPROOF_CONTAINER_MEMORY_LIMIT=12g
  export SHARPPROOF_TMPFS_SIZE=4g
  export GITHUB_ACTIONS=true
  export SHARPPROOF_CONCURRENCY_LEASE=0
  export SHARPPROOF_CI_PACKAGE_VERSION="${SHARPPROOF_CI_PACKAGE_VERSION:-0.0.0-ci.1.1}"
}

cleanup_clean_cache() {
  if [[ -n "$clean_nuget_volume" || -n "$clean_dotnet_volume" ]]; then
    docker volume rm -f "$clean_nuget_volume" "$clean_dotnet_volume" > /dev/null 2>&1 || true
  fi
}

enable_clean_cache() {
  if ((clean_cache)); then return 0; fi
  clean_cache=1
  local suffix
  suffix="$$-$(date +%s)-${RANDOM}"
  clean_nuget_volume="${project}-clean-nuget-${suffix}"
  clean_dotnet_volume="${project}-clean-dotnet-${suffix}"
  export SHARPPROOF_CLEAN_NUGET_VOLUME="$clean_nuget_volume"
  export SHARPPROOF_CLEAN_DOTNET_VOLUME="$clean_dotnet_volume"
  trap cleanup_clean_cache EXIT
}

docker_host_path() {
  if command -v cygpath > /dev/null 2>&1; then
    cygpath -m "$1"
  else
    printf '%s\n' "$1"
  fi
}

compose_run() {
  local common git_directory relative pointer="" status=0 mounts=() effective_files=() override runtime=()
  if [[ -n "${DOTNET_TieredPGO:-}" ]]; then runtime=(-e DOTNET_TieredPGO); fi
  common="$(git rev-parse --path-format=absolute --git-common-dir)" || return
  git_directory="$(git rev-parse --absolute-git-dir)" || return
  common="${common%/}"
  if [[ "$git_directory" != "$common" ]]; then
    relative="${git_directory#"$common/"}"
    if [[ "$relative" == "$git_directory" ]]; then
      echo "Worktree metadata must be inside its Git common directory." >&2
      return 2
    fi
    pointer="$(mktemp)" || return
    printf 'gitdir: /git-common/%s\n' "$relative" > "$pointer"
    chmod a+r "$pointer"
    mounts=(--volume "$(docker_host_path "$common"):/git-common:ro"
    --volume "$(docker_host_path "$pointer"):/workspace/SharpProof/.git:ro")
  fi
  if ((${#compose_overrides[@]} > 0 || clean_cache)); then
    effective_files=(-f compose.yaml)
    for override in "${compose_overrides[@]}"; do
      effective_files+=(-f "$override")
    done
    if ((clean_cache)); then
      effective_files+=(-f eng/ci/compose.clean-cache.yaml)
    fi
  fi
  docker compose "${effective_files[@]}" run --rm "${mounts[@]}" "${runtime[@]}" "$@" || status=$?
  if [[ -n "$pointer" ]]; then rm -f -- "$pointer"; fi
  return "$status"
}

tooling() {
  local extra_env=()
  if [[ -n "${SHARPPROOF_REQUIRE_FRESH_IMAGE:-}" ]]; then
    extra_env=(-e SHARPPROOF_REQUIRE_FRESH_IMAGE)
  fi
  compose_run -e GITHUB_RUN_ID -e GITHUB_RUN_ATTEMPT -e GITHUB_SHA "${extra_env[@]}" tooling "$@"
}

# Instrumented test runs stay below a hosted runner's 16 GB of RAM.
coverage_shard() {
  SHARPPROOF_CONTAINER_MEMORY_LIMIT="${SHARPPROOF_CONTAINER_MEMORY_LIMIT:-12g}" \
    SHARPPROOF_TMPFS_SIZE="${SHARPPROOF_TMPFS_SIZE:-4g}" \
    tooling coverage "$@"
}

# The key covers everything the windows-native stage reads: the stage text,
# its base image, the cross-build recipe, and the Windows z3 entries of the catalog.
image_key() {
  {
    grep '^ARG DOTNET_SDK_IMAGE=' eng/container/Dockerfile
    awk '/^FROM / { stage = ($0 == "FROM ${DOTNET_SDK_IMAGE} AS windows-native") } stage' \
      eng/container/Dockerfile
    git ls-files --stage eng/container/windows-native
    jq --sort-keys --compact-output '{version: .z3.version, windows: .z3.windows, windowsArm64: .z3.windowsArm64, windowsX86: .z3.windowsX86, windowsCrossBuild: .z3.windowsCrossBuild}' eng/container/toolchain.json
  } | sha256sum | cut -c1-64 | sed 's/^/sharpproof-windows-native-/'
}

musl_image_key() {
  {
    grep '^ARG DOTNET_SDK_IMAGE=' eng/container/Dockerfile
    awk '/^FROM / { stage = ($0 == "FROM ${DOTNET_SDK_IMAGE} AS musl-native") } stage' \
      eng/container/Dockerfile
    git ls-files --stage eng/container/musl-native
    jq --sort-keys --compact-output '{version: .z3.version, linuxMuslX64: .z3.linuxMuslX64, linuxMuslArm64: .z3.linuxMuslArm64, muslCrossBuild: .z3.muslCrossBuild}' eng/container/toolchain.json
  } | sha256sum | cut -c1-64 | sed 's/^/sharpproof-musl-native-/'
}

freebsd_image_key() {
  {
    grep '^ARG DOTNET_SDK_IMAGE=' eng/container/Dockerfile
    awk '/^FROM / { stage = ($0 == "FROM ${DOTNET_SDK_IMAGE} AS freebsd-native") } stage' \
      eng/container/Dockerfile
    git ls-files --stage eng/container/freebsd-native
    jq --sort-keys --compact-output '{version: .z3.version, freebsdX64: .z3.freebsdX64, freebsdArm64: .z3.freebsdArm64, freebsdCrossBuild: .z3.freebsdCrossBuild}' eng/container/toolchain.json
  } | sha256sum | cut -c1-64 | sed 's/^/sharpproof-freebsd-native-/'
}

# Compiling Z3 for Windows, musl Linux, or FreeBSD is the bulk of an uncached build.
# With SHARPPROOF_WINDOWS_NATIVE_CACHE / SHARPPROOF_MUSL_NATIVE_CACHE /
# SHARPPROOF_FREEBSD_NATIVE_CACHE set to a directory, reuse its payload or save
# the freshly built one there. The toolchain stage re-verifies all binaries
# against their pinned digests either way.
build_image() {
  local cache="${SHARPPROOF_WINDOWS_NATIVE_CACHE:-}" musl_cache="${SHARPPROOF_MUSL_NATIVE_CACHE:-}" freebsd_cache="${SHARPPROOF_FREEBSD_NATIVE_CACHE:-}"
  local native_context=() musl_context=() freebsd_context=()
  if [[ -n "$cache" && -f "$cache/payload/win-x64/libz3.dll" && -f "$cache/payload/win-arm64/libz3.dll" && -f "$cache/payload/win-x86/libz3.dll" ]]; then
    native_context=(--build-context "windows-native=$cache")
  fi
  if [[ -n "$musl_cache" && -f "$musl_cache/payload/linux-musl-x64/libz3.so" && -f "$musl_cache/payload/linux-musl-arm64/libz3.so" ]]; then
    musl_context=(--build-context "musl-native=$musl_cache")
  fi
  if [[ -n "$freebsd_cache" && -f "$freebsd_cache/payload/freebsd-x64/libz3.so" && -f "$freebsd_cache/payload/freebsd-arm64/libz3.so" ]]; then
    freebsd_context=(--build-context "freebsd-native=$freebsd_cache")
  fi
  docker buildx build --platform linux/amd64 --file eng/container/Dockerfile --target toolchain \
    --load --tag "$image" --label "io.sharpproof.tooling.tree=$(tooling_tag)" \
    --build-arg USER_UID=1000 --build-arg USER_GID=1000 \
    "${native_context[@]}" "${musl_context[@]}" "${freebsd_context[@]}" --progress plain .
  if [[ -n "$cache" && ${#native_context[@]} -eq 0 ]]; then
    save_native_payload windows-native "$cache"
  fi
  if [[ -n "$musl_cache" && ${#musl_context[@]} -eq 0 ]]; then
    save_native_payload musl-native "$musl_cache"
  fi
  if [[ -n "$freebsd_cache" && ${#freebsd_context[@]} -eq 0 ]]; then
    save_native_payload freebsd-native "$freebsd_cache"
  fi
}

# Writes the payload of a stage that build_image has just compiled to <dir>/payload.
# The stage comes from the build cache, so nothing compiles again.
save_native_payload() {
  rm -rf "$2" && mkdir -p "$2"
  docker buildx build --platform linux/amd64 --file eng/container/Dockerfile --target "$1-export" \
    --output "type=local,dest=$2" --progress plain .
}

# The tree hash selects a cache candidate. Provenance authorizes its use.
tooling_tag() {
  git ls-files --stage -- eng/container eng/lint/package.json eng/lint/package-lock.json | sha256sum | cut -c1-64
}

verify_and_pull_image() {
  local registry="$1" tag="$2" destination="$3" remote digest version
  [[ -n "$registry" ]] || return 1
  remote="$registry:$tag" || return 1
  digest="$(docker buildx imagetools inspect "$remote" --format '{{.Manifest.Digest}}' 2> /dev/null || true)"
  version="$(gh --version 2> /dev/null | head -1 | awk '{print $3}' || true)"
  # CLI 2.102 fixes workflow-prefix and case-insensitive source-ref matching.
  [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ && "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] &&
    [[ "$(printf '%s\n' 2.102.0 "$version" | sort -V | head -1)" == 2.102.0 ]] &&
    GH_TOKEN="${GH_TOKEN:-${GITHUB_TOKEN:-}}" gh attestation verify "oci://$registry@$digest" --repo alexyorke/SharpProof \
      --signer-workflow alexyorke/SharpProof/.github/workflows/ci.yml \
      --source-ref refs/heads/master --deny-self-hosted-runners &&
    docker pull --quiet --platform linux/amd64 "$registry@$digest" &&
    docker tag "$registry@$digest" "$destination"
}

pull_image() {
  verify_and_pull_image "${SHARPPROOF_IMAGE_REGISTRY:-}" "$(tooling_tag)" "$image"
}

# SHARPPROOF_IMAGE_PUSH=1 always builds a fresh image for attestation.
pull_or_build_image() {
  local registry="${SHARPPROOF_IMAGE_REGISTRY:-}" remote digest
  if [[ -n "$registry" && "${SHARPPROOF_IMAGE_PUSH:-}" != 1 ]]; then
    if pull_image; then return; fi
    echo "::notice::No verified tooling cache available. Building pinned sources."
  fi
  build_image
  if [[ -n "$registry" && "${SHARPPROOF_IMAGE_PUSH:-}" == 1 ]]; then
    remote="$registry:$(tooling_tag)"
    docker tag "$image" "$remote"
    docker push --quiet "$remote"
    digest="$(docker buildx imagetools inspect "$remote" --format '{{.Manifest.Digest}}')"
    [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
    printf 'image-name=%s\nimage-digest=%s\n' "$registry" "$digest" >> "$GITHUB_OUTPUT"
  fi
}

# Lint runs directly inside the unified canonical tooling image.
lint() {
  compose_run -e GITHUB_TOKEN tooling lint
}

run_pwsh_file() {
  local script="$1"
  shift
  if command -v pwsh > /dev/null 2>&1; then
    pwsh -NoLogo -NoProfile -File "$script" "$@"
  elif command -v powershell.exe > /dev/null 2>&1; then
    powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "$script" "$@"
  else
    docker run --rm --platform linux/amd64 --entrypoint pwsh \
      --volume "$(docker_host_path "$PWD"):/repo:ro" --workdir /repo "$image" \
      -NoLogo -NoProfile -File "$script" "$@"
  fi
}

check_host_image_freshness() {
  local quiet="${1:-0}" expected_tree actual_tree
  if ! docker image inspect "$image" > /dev/null 2>&1; then
    echo "Tooling image '$image' is not present locally. Run 'SHARPPROOF_IMAGE_REGISTRY=ghcr.io/alexyorke/sharpproof-tooling ./ci.sh image-pull' or './ci.sh image'." >&2
    return 1
  fi
  expected_tree="$(tooling_tag)"
  actual_tree="$(docker image inspect --format '{{index .Config.Labels "io.sharpproof.tooling.tree"}}' "$image" 2> /dev/null || true)"
  if [[ -n "$actual_tree" && "$actual_tree" != "$expected_tree" ]]; then
    echo "Tooling image '$image' label io.sharpproof.tooling.tree ($actual_tree) does not match workspace eng/container ($expected_tree). Refresh with 'SHARPPROOF_IMAGE_REGISTRY=ghcr.io/alexyorke/sharpproof-tooling ./ci.sh image-pull' or './ci.sh image'." >&2
    return 1
  fi
  if [[ "$quiet" != 1 && -n "$actual_tree" ]]; then
    echo "Host tooling image label matches workspace eng/container (${expected_tree:0:12})." >&2
  fi
  return 0
}

run_doctor() {
  local base_ref="" no_fetch=0 strict_drift=0 status=0 doctor_args=() plan_args=()
  while (($#)); do
    case "$1" in
      --ci-parity) enable_ci_parity ;;
      --clean-cache) enable_clean_cache ;;
      --base)
        if (($# < 2)); then
          echo "--base requires a Git ref." >&2
          return 2
        fi
        base_ref="$2"
        shift
        ;;
      --no-fetch) no_fetch=1 ;;
      --strict-drift) strict_drift=1 ;;
      --)
        shift
        doctor_args+=("$@")
        break
        ;;
      *) doctor_args+=("$1") ;;
    esac
    shift
  done

  check_host_image_freshness 0 || status=1

  plan_args=(-Format Shell)
  if [[ -n "$base_ref" ]]; then plan_args+=(-BaseRef "$base_ref"); fi
  if ((no_fetch)); then plan_args+=(-NoFetch); fi
  local plan_output drift_severity="" drift_message="" fetch_status="" kind field_a field_b
  if plan_output="$(run_pwsh_file eng/scripts/Get-SharpProofPreflightPlan.ps1 "${plan_args[@]}" 2> /dev/null)"; then
    while IFS=$'\t' read -r kind field_a field_b; do
      case "$kind" in
        DRIFT_SEVERITY) drift_severity="$field_a" ;;
        DRIFT_MESSAGE) drift_message="$field_a" ;;
        FETCH_STATUS) fetch_status="$field_a" ;;
      esac
    done <<< "$plan_output"
    if [[ "$drift_severity" == error || "$drift_severity" == warning ]]; then
      echo "Upstream drift [$drift_severity] (fetch: $fetch_status): $drift_message" >&2
      if ((strict_drift)) && [[ "$drift_severity" == error ]]; then
        status=1
      fi
    elif [[ -n "$drift_message" ]]; then
      echo "Upstream drift [ok] (fetch: $fetch_status): $drift_message" >&2
    fi
  fi

  if docker image inspect "$image" > /dev/null 2>&1; then
    tooling doctor "${doctor_args[@]}" || status=1
  fi
  return "$status"
}

run_preflight_gate() {
  local gate="$1" resolved_base="$2"
  case "$gate" in
    layout) layout ;;
    docs) docs ;;
    format-check) format_check ;;
    lint) lint ;;
    tooling-regressions) tooling_regressions ;;
    build-analyzers) tooling security -Configuration Release ;;
    coverage-changed) tooling coverage-changed -ComparisonRef "$resolved_base" ;;
    isolated-coverage) tooling security -Configuration Release -IncludeIsolatedCoverage ;;
    architecture) tooling test -Configuration Release -Target src/SharpProof.Architecture.Tests/SharpProof.Architecture.Tests.csproj ;;
    fixed-semantic-edges) tooling test -Configuration Release -Target tests/SharpProof.Fuzz.Tests/SharpProof.Fuzz.Tests.csproj -TestFilter FullyQualifiedName~FrontendSemanticEdgeCaseTests ;;
    corpus) tooling corpus -Configuration Release ;;
    api-evidence) tooling test -Configuration Release -Target SharpProof.ApiEvidence.Tests.slnf -TestFilter 'FullyQualifiedName~DotnetApiInventoryTests|FullyQualifiedName~ApiSpecRuntimeOracleTests' ;;
    packaging)
      tooling test -Configuration Release -Target src/SharpProof.Package.IntegrationTests/SharpProof.Package.IntegrationTests.csproj -TestFilter FullyQualifiedName~PackageLayoutSmokeTests &&
        tooling samples -Configuration Release
      ;;
    *) run_lane "$gate" ;;
  esac
}

run_preflight() {
  local base_ref="" full=0 plan_only=0 no_fetch=0 allow_stale_image=0 allow_stale_base=0
  while (($#)); do
    case "$1" in
      --ci-parity) enable_ci_parity ;;
      --clean-cache) enable_clean_cache ;;
      --base)
        if (($# < 2)); then
          echo "--base requires a Git ref." >&2
          return 2
        fi
        base_ref="$2"
        shift
        ;;
      --full) full=1 ;;
      --plan) plan_only=1 ;;
      --no-fetch) no_fetch=1 ;;
      --allow-stale-image) allow_stale_image=1 ;;
      --allow-stale-base) allow_stale_base=1 ;;
      *)
        echo "Unknown preflight option '$1'. Supported: --base <ref> --full --plan --no-fetch --allow-stale-image --allow-stale-base --ci-parity --clean-cache" >&2
        return 2
        ;;
    esac
    shift
  done

  local plan_args=(-Format Shell)
  if [[ -n "$base_ref" ]]; then plan_args+=(-BaseRef "$base_ref"); fi
  if ((full)); then plan_args+=(-Full); fi
  if ((no_fetch)); then plan_args+=(-NoFetch); fi

  local plan_output
  plan_output="$(run_pwsh_file eng/scripts/Get-SharpProofPreflightPlan.ps1 "${plan_args[@]}")" || return

  local mode="" requested_base="" resolved_base="" changed_count=0 fetch_status="" drift_severity="" drift_message=""
  local gate_ids=() gate_reasons=() kind field_a field_b
  while IFS=$'\t' read -r kind field_a field_b; do
    case "$kind" in
      MODE) mode="$field_a" ;;
      REQUESTED_BASE) requested_base="$field_a" ;;
      RESOLVED_BASE) resolved_base="$field_a" ;;
      CHANGED_COUNT) changed_count="$field_a" ;;
      FETCH_STATUS) fetch_status="$field_a" ;;
      DRIFT_SEVERITY) drift_severity="$field_a" ;;
      DRIFT_MESSAGE) drift_message="$field_a" ;;
      GATE)
        gate_ids+=("$field_a")
        gate_reasons+=("$field_b")
        ;;
    esac
  done <<< "$plan_output"

  echo "SharpProof preflight ($mode)"
  echo "  Base ref:       $requested_base ($resolved_base)"
  echo "  Changed files:  $changed_count"
  echo "  Upstream drift: [$drift_severity] $drift_message (fetch: $fetch_status)"
  if ((${#gate_ids[@]} == 0)); then
    echo "  Selected gates: (none)"
  else
    echo "  Selected gates: ${#gate_ids[@]}"
    local idx
    for ((idx = 0; idx < ${#gate_ids[@]}; idx++)); do
      echo "    - ${gate_ids[$idx]}: ${gate_reasons[$idx]}"
    done
  fi

  if ((plan_only)); then
    return 0
  fi

  if [[ "$drift_severity" == error ]]; then
    if ((allow_stale_base)); then
      echo "WARNING: Proceeding past stale-base/corpus drift because --allow-stale-base was specified." >&2
    else
      echo "Preflight blocked by upstream drift: $drift_message (pass --allow-stale-base to override)." >&2
      return 1
    fi
  elif [[ "$drift_severity" == warning ]]; then
    echo "WARNING: $drift_message" >&2
  fi

  if ((! allow_stale_image)); then
    check_host_image_freshness 0 || return 1
    tooling doctor || {
      echo "Preflight blocked by tooling image freshness check (pass --allow-stale-image to override)." >&2
      return 1
    }
  fi

  if ((${#gate_ids[@]} == 0)); then
    echo "No changed files require additional gates. Pass --full to mirror all CI lanes."
    return 0
  fi

  if ((full)); then
    rm -rf artifacts/coverage
  fi

  local failed=() gate
  for gate in "${gate_ids[@]}"; do
    echo "::group::preflight:$gate"
    run_preflight_gate "$gate" "$resolved_base" || failed+=("$gate")
    echo "::endgroup::"
  done
  if ((${#failed[@]})); then
    echo "Preflight failed gates: ${failed[*]}" >&2
    return 1
  fi
  echo "Preflight passed (${#gate_ids[@]} gate(s))."
}

# Projects already runs the API inventory and catalog tests under coverage.
# Require fresh reports from this run even in a reused local checkout.
project_coverage() {
  local report reports=(artifacts/api-coverage/{catalog,intrinsic}-test-evidence.{json,md})
  rm -f -- "${reports[@]}" || return
  coverage_shard -CoveragePart Semantic -TaskGroup ProjectsWithoutFuzz || return
  for report in "${reports[@]}"; do
    if [[ ! -s "$report" ]]; then
      echo "Missing or empty API evidence: $report" >&2
      return 1
    fi
  done
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    cat artifacts/api-coverage/{catalog,intrinsic}-test-evidence.md >> "$GITHUB_STEP_SUMMARY"
  fi
}

scan_image() {
  tooling scan-image
}

# Run the last check in the foreground and the others beside it. Their output
# follows as a group each, and any failure fails the lane.
side_by_side() {
  local status=0 index names=("${@:1:$#-1}") pids=() logs=()
  # One short container creates the shared volumes first: containers that mount
  # a new volume at the same time race to populate it.
  tooling dev -c true || return
  for index in "${!names[@]}"; do
    logs[index]="$(mktemp)" || return
    "${names[index]}" > "${logs[index]}" 2>&1 &
    pids[index]=$!
  done
  all_of "${@: -1}" || status=$?
  for index in "${!names[@]}"; do
    local side_status=0
    wait "${pids[index]}" || side_status=$?
    echo "::group::${names[index]}"
    cat "${logs[index]}"
    echo "::endgroup::"
    rm -f -- "${logs[index]}"
    if ((side_status)); then
      echo "Failed: ${names[index]}" >&2
      status=1
    fi
  done
  return "$status"
}

# Lint mostly waits for the link check's requests, so the corpus and the image
# scan run beside it.
repository_checks() {
  local scan=(scan_image)
  # A pull request that leaves the image and the scan alone has nothing new to
  # scan; advisories published since are found by the scan of every master push.
  # Any failure to compare counts as a change.
  if [[ -n "${SHARPPROOF_IMAGE_SCAN_BASE:-}" ]] &&
    git diff --quiet "$SHARPPROOF_IMAGE_SCAN_BASE" HEAD -- eng/container eng/lint/package.json \
      eng/lint/package-lock.json eng/security/scan-tools.json .grype.yaml \
      eng/scripts/Invoke-SharpProofImageScan.ps1; then
    echo "Image scan skipped: this pull request does not change the image or the scan."
    scan=()
  fi
  side_by_side lint "${scan[@]+"${scan[@]}"}" gates_repository
}

# Run every check, then fail if any did, so one CI run reports them all.
# errexit is off inside `check || ...`, so multi-command checks chain with &&.
all_of() {
  local failed=()
  for check in "$@"; do
    echo "::group::$check"
    "$check" || failed+=("$check")
    echo "::endgroup::"
  done
  if ((${#failed[@]})); then
    echo "Failed: ${failed[*]}" >&2
    return 1
  fi
}
# One LongFuzz shard: a disjoint 250,000-seed range from LONGFUZZ_SEED_BASE
# (random by default) for LONGFUZZ_MINUTES (default 300, at most 320).
fuzz_shard() {
  local shard="$1" out per_shard=250000
  local minutes="${LONGFUZZ_MINUTES:-300}" base="${LONGFUZZ_SEED_BASE:-$((RANDOM * 32768 + RANDOM))}"
  if ! [[ "$minutes" =~ ^[0-9]+$ ]] || ((minutes < 1 || minutes > 320)); then
    echo "::error::LONGFUZZ_MINUTES must be an integer from 1 to 320." >&2
    return 2
  fi
  if ! [[ "$base" =~ ^[0-9]+$ ]] || ((base > 2000000000)); then
    echo "::error::LONGFUZZ_SEED_BASE must be an integer from 0 to 2000000000." >&2
    return 2
  fi
  local start=$((base + shard * per_shard))
  local end=$((start + per_shard))
  mkdir -p artifacts/long-fuzz
  out="$(mktemp -d "$PWD/artifacts/long-fuzz/shard-${shard}.XXXXXXXX")"
  echo "LongFuzz shard $shard: seeds [$start, $end), $minutes minutes."
  compose_run --volume "$(docker_host_path "$out"):/workspace/LongFuzzOutput" \
    -e SHARPPROOF_LONGFUZZ_SEED_START="$start" -e SHARPPROOF_LONGFUZZ_SEED_END="$end" \
    -e SHARPPROOF_LONGFUZZ_MINUTES="$minutes" -e SHARPPROOF_LONGFUZZ_OUTPUT=/workspace/LongFuzzOutput \
    tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter TestCategory=LongFuzz &
  local fuzz_pid=$! status=0
  # vstest does not stream test output, so follow the harness event log;
  # its ::error:: lines become live annotations in CI.
  tail -n +1 -F --pid="$fuzz_pid" "$out/events.log" 2> /dev/null &
  local tail_pid=$!
  wait "$fuzz_pid" || status=$?
  wait "$tail_pid" || true

  local hits="$out/hits.jsonl" errors=0
  {
    echo "## LongFuzz shard $shard"
    echo
    echo "| Harness | Cases | Seeds | Minutes | Hits |"
    echo "| --- | ---: | --- | ---: | ---: |"
    for stats in "$out"/stats-*.json; do
      [[ -f "$stats" ]] || continue
      jq -r '"| \(.Harness) | \(.Cases) | \(.SeedStart)..\(.LastSeed) | \(.ElapsedMinutes) | \(.Hits) |"' "$stats"
    done
    echo
    if [[ -s "$hits" ]]; then
      echo "| Harness | Kind | Severity | Count |"
      echo "| --- | --- | --- | ---: |"
      jq -rs 'group_by([.Harness, .Kind, .Severity])[]
        | "| \(.[0].Harness) | \(.[0].Kind) | \(.[0].Severity) | \(length) |"' "$hits"
      echo
      echo "First findings (full sources are in ${out#"$PWD/"}):"
      echo
      jq -rs '.[0:25][]
        | "- `\(.Harness)` seed \(.Seed) **\(.Kind)** \(.Claim | gsub("[`|\n]"; " ") | .[0:120]) -> `\(.SourceFile)`"' "$hits"
    else
      echo "No findings."
    fi
  } | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
  if [[ -s "$hits" ]]; then
    errors=$(jq -s '[.[] | select(.Severity == "error")] | length' "$hits")
  fi
  echo "$errors error finding(s)."
  ((status == 0 && errors == 0))
}

# Pack the product and developer packages, then run the package tests
# against that packed feed (task workspaces copy nupkgs/, not artifacts/).
# The consumer image is the consumer stage on top of the exact tooling image
# this run packs with. Export an OCI archive before packaging so templates
# pin its manifest digest without granting the build any registry write access.
consumer_image() {
  local repository="${SHARPPROOF_CONSUMER_REPOSITORY:-ghcr.io/alexyorke/sharpproof-preview}"
  local version digest skopeo
  # The host needs only Docker: PowerShell runs in the tooling image.
  version="$(docker run --rm --platform linux/amd64 --entrypoint pwsh -e SHARPPROOF_CI_PACKAGE_VERSION \
    --volume "$(docker_host_path "$PWD"):/repo:ro" --workdir /repo "$image" -NoLogo -NoProfile -Command \
    'Import-Module ./eng/scripts/SharpProof.ReleaseConfiguration.psm1; Get-SharpProofEffectivePackageVersion -RepositoryRoot .')" || return
  mkdir -p artifacts/consumer-image
  docker buildx build --platform linux/amd64 --file eng/container/Dockerfile --target consumer \
    --build-context "toolchain=docker-image://$image" \
    --build-arg "SHARPPROOF_PACKAGE_VERSION=$version" \
    --tag "$repository:$version" --load --progress plain . || return
  docker run --rm --platform linux/amd64 "$repository:$version" --info > /dev/null || return
  skopeo="$(jq -r .skopeo eng/security/release-tools.json)"
  docker run --rm --platform linux/amd64 -v /var/run/docker.sock:/var/run/docker.sock \
    -v "$(docker_host_path "$PWD/artifacts/consumer-image"):/out" "$skopeo" copy \
    "docker-daemon:$repository:$version" oci-archive:/out/image.tar:consumer || return
  digest="$(docker run --rm --platform linux/amd64 \
    -v "$(docker_host_path "$PWD/artifacts/consumer-image"):/out:ro" "$skopeo" inspect \
    --format '{{.Digest}}' oci-archive:/out/image.tar)" || return
  if [[ ! "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]; then
    echo "The consumer image build reported no digest." >&2
    return 1
  fi
  SHARPPROOF_CONSUMER_IMAGE="$repository@$digest"
  echo "$SHARPPROOF_CONSUMER_IMAGE" > artifacts/consumer-image/reference.txt
  echo "Consumer image staged for approval: $SHARPPROOF_CONSUMER_IMAGE"
}

release_packages() {
  # The canonical entrypoint normalizes repository/artifacts ownership to
  # UID 1000. Hosted runners use a different UID: create host-written export
  # directories before entering the container, and retain their ownership.
  mkdir -p nupkgs artifacts/release-evidence artifacts/consumer-image
  rm -f nupkgs/*.nupkg nupkgs/*.snupkg
  if [[ -z "${SHARPPROOF_CONSUMER_IMAGE:-}" ]]; then consumer_image || return; fi
  tooling pack -Configuration Release
  compose_run -e GITHUB_RUN_ID -e GITHUB_RUN_ATTEMPT -e GITHUB_SHA \
    -e "SHARPPROOF_CONSUMER_IMAGE=$SHARPPROOF_CONSUMER_IMAGE" tooling pack-tool -Configuration Release
  cp artifacts/container-packages/*.nupkg artifacts/container-packages/*.snupkg nupkgs/
  tooling package-tests -Configuration Release -PackageSource nupkgs \
    -TestFilter 'TestCategory!=Performance&TestCategory!=Coverage&TestCategory!=Corpus'
  cp artifacts/tool-packages/*.nupkg nupkgs/
  bash eng/scripts/release-evidence.sh
}

docs() { tooling docs; }
layout() { tooling layout; }
tooling_regressions() { bash tests/tooling/run.sh -v; }
# The consumer workflow's baseline helper; nothing else runs its tests.
consumer_baseline() { bash eng/scripts/Test-SharpProofConsumerBaseline.sh; }
security_isolated() { tooling security -Configuration Release -IncludeIsolatedCoverage; }
format_check() { tooling format-check; }
self_apply_check() { tooling self-apply -Configuration Release; }
gates_repository() { coverage_shard -CoveragePart Semantic -TaskGroup GatesRepositoryCI; }
gates_corpus_b() { coverage_shard -CoveragePart Semantic -TaskGroup GatesCorpusB; }

default_ci_jobs() {
  local cpus=4 jobs
  if command -v nproc > /dev/null 2>&1; then
    cpus="$(nproc)"
  elif command -v sysctl > /dev/null 2>&1; then
    cpus="$(sysctl -n hw.ncpu 2> /dev/null || echo 4)"
  fi
  if ! [[ "$cpus" =~ ^[0-9]+$ ]] || ((cpus < 4)); then
    echo 1
    return
  fi
  jobs=$((cpus / 4))
  if ((jobs < 1)); then jobs=1; fi
  if ((jobs > 4)); then jobs=4; fi
  echo "$jobs"
}

is_ci_lane_or_coverage() {
  local candidate="$1" item
  if [[ "$candidate" == coverage ]]; then return 0; fi
  for item in "${lanes[@]}"; do
    if [[ "$item" == "$candidate" ]]; then return 0; fi
  done
  return 1
}

format_local_ci_timings() {
  local origin="$1"
  shift
  printf '## Local CI timings\n\n'
  if (($# == 0)); then
    printf 'No completed lanes to profile.\n'
    return 0
  fi
  printf 'Seconds from the first lane start. Latest finishes appear first.\n\n'
  printf '| Lane | Result | Start | Duration | Finish |\n'
  printf '| --- | --- | ---: | ---: | ---: |\n'
  local record lane result start end start_rel dur finish_rel
  while IFS='|' read -r _ lane result start end; do
    start_rel=$((start - origin))
    dur=$((end - start))
    finish_rel=$((end - origin))
    printf '| %s | %s | %d | %d | %d |\n' "$lane" "$result" "$start_rel" "$dur" "$finish_rel"
  done < <(
    for record in "$@"; do
      printf '%s\n' "$record"
    done | sort -t'|' -k1,1nr
  )
}

merge_worktree_parent=""
merge_worktree_path=""

cleanup_merge_worktree() {
  if [[ -n "$merge_worktree_path" && -e "$merge_worktree_path" ]]; then
    git worktree remove --force "$merge_worktree_path" > /dev/null 2>&1 || true
  fi
  if [[ -n "$merge_worktree_parent" && -d "$merge_worktree_parent" ]]; then
    rm -rf -- "$merge_worktree_parent" || true
  fi
  merge_worktree_path=""
  merge_worktree_parent=""
  git worktree prune > /dev/null 2>&1 || true
}

run_ci_with_merge_master() {
  local base_ref="$1" no_fetch="$2"
  shift 2
  local forwarded=("$@")
  local dirty head_sha base_sha conflicts status=0

  dirty="$(git status --porcelain --untracked-files=normal)"
  if [[ -n "$dirty" ]]; then
    echo "--merge-master requires a clean working tree (commit or stash changes first). Dirty paths:" >&2
    printf '%s\n' "$dirty" >&2
    return 2
  fi

  if ((! no_fetch)) && [[ "$base_ref" == origin/master ]]; then
    if ! GIT_TERMINAL_PROMPT=0 git fetch --quiet --no-tags origin master 2> /dev/null; then
      echo "WARNING: Could not fetch origin/master; using local ref if available." >&2
    fi
  fi

  head_sha="$(git rev-parse --verify 'HEAD^{commit}')" || return
  if ! base_sha="$(git rev-parse --verify "${base_ref}^{commit}" 2> /dev/null)"; then
    echo "Could not resolve base ref '$base_ref' for --merge-master." >&2
    return 2
  fi

  merge_worktree_parent="$(mktemp -d "${TMPDIR:-/tmp}/sharpproof-ci-merge.XXXXXXXX")" || return
  merge_worktree_path="${merge_worktree_parent}/repo"
  trap cleanup_merge_worktree EXIT

  if ! git worktree add --detach --quiet "$merge_worktree_path" "$base_sha"; then
    cleanup_merge_worktree
    trap - EXIT
    return 1
  fi
  if ! git -C "$merge_worktree_path" \
    -c user.name="SharpProof Local CI" \
    -c user.email="local-ci@sharpproof.invalid" \
    -c commit.gpgsign=false \
    merge --no-ff --no-edit \
    -m "Synthetic local CI merge of ${head_sha:0:12} into ${base_ref} (${base_sha:0:12})" \
    "$head_sha" > /dev/null 2>&1; then
    conflicts="$(git -C "$merge_worktree_path" diff --name-only --diff-filter=U || true)"
    echo "Merge conflict combining HEAD (${head_sha:0:12}) into ${base_ref} (${base_sha:0:12}):" >&2
    if [[ -n "$conflicts" ]]; then
      local conflict
      while IFS= read -r conflict; do
        [[ -n "$conflict" ]] && printf '  %s\n' "$conflict" >&2
      done <<< "$conflicts"
    fi
    git -C "$merge_worktree_path" merge --abort > /dev/null 2>&1 || true
    cleanup_merge_worktree
    trap - EXIT
    return 1
  fi

  echo "Created synthetic merge worktree: HEAD (${head_sha:0:12}) + ${base_ref} (${base_sha:0:12})"
  SHARPPROOF_CI_SOURCE_LABEL="synthetic merge ${head_sha:0:12} + ${base_ref} (${base_sha:0:12})" \
    COMPOSE_PROJECT_NAME="$project" \
    bash "$merge_worktree_path/ci.sh" ci "${forwarded[@]}" || status=$?

  local rel_copy
  for rel_copy in \
    artifacts/ci-run/timings.md \
    artifacts/coverage/summary.md \
    artifacts/coverage/uncovered-lines.txt \
    artifacts/lint/summary.md \
    artifacts/toolchain-vulnerabilities.json; do
    if [[ -f "$merge_worktree_path/$rel_copy" ]]; then
      mkdir -p "$(dirname "$rel_copy")"
      cp -f -- "$merge_worktree_path/$rel_copy" "$rel_copy"
    fi
  done

  cleanup_merge_worktree
  trap - EXIT
  return "$status"
}

run_ci_lane_isolated() {
  local lane="$1" run_id="$2" log_path="${3:-}"
  local lane_project="${project}-ci-${run_id}-${lane}"
  (
    export COMPOSE_PROJECT_NAME="$lane_project"
    project="$lane_project"
    enable_ci_parity
    clean_cache=0
    clean_nuget_volume=""
    clean_dotnet_volume=""
    enable_clean_cache
    # shellcheck disable=SC2329 # Invoked by trap below.
    cleanup_lane_resources() {
      cleanup_clean_cache
      if [[ "$lane" == gates-corpus-b ]]; then
        docker image rm -f "${lane_project}-tooling-tests:local" "${lane_project}-consumer-baseline-tests:local" > /dev/null 2>&1 || true
      fi
    }
    trap cleanup_lane_resources EXIT
    if [[ -n "$log_path" ]]; then
      run_lane "$lane" > "$log_path" 2>&1
    else
      run_lane "$lane"
    fi
  )
}

run_ci() {
  local jobs="" merge_master=0 base_ref="origin/master" no_fetch=0 fail_fast=0 skip_image_build=0
  local requested=()
  while (($#)); do
    case "$1" in
      --list)
        printf '["%s"' "${lanes[0]}"
        printf ',"%s"' "${lanes[@]:1}"
        printf ']\n'
        return 0
        ;;
      --jobs | -j)
        if (($# < 2)); then
          echo "$1 requires an integer from 1 to 12." >&2
          return 2
        fi
        jobs="$2"
        shift
        ;;
      --merge-master) merge_master=1 ;;
      --base)
        if (($# < 2)); then
          echo "--base requires a Git ref." >&2
          return 2
        fi
        base_ref="$2"
        shift
        ;;
      --no-fetch) no_fetch=1 ;;
      --fail-fast) fail_fast=1 ;;
      --skip-image-build) skip_image_build=1 ;;
      -*)
        echo "Unknown ci option '$1'. Supported: --jobs <1..12> --merge-master --base <ref> --no-fetch --fail-fast --skip-image-build --list" >&2
        return 2
        ;;
      *) requested+=("$1") ;;
    esac
    shift
  done

  if [[ -z "$jobs" ]]; then
    jobs="$(default_ci_jobs)"
  fi
  if ! [[ "$jobs" =~ ^[0-9]+$ ]] || ((jobs < 1 || jobs > 12)); then
    echo "--jobs must be an integer from 1 to 12." >&2
    return 2
  fi

  local lane
  for lane in "${requested[@]}"; do
    if ! is_ci_lane_or_coverage "$lane"; then
      echo "Unknown CI lane '$lane'. Supported: ${lanes[*]} coverage" >&2
      return 2
    fi
  done

  if ((merge_master)); then
    local forwarded=(--jobs "$jobs")
    if ((fail_fast)); then forwarded+=(--fail-fast); fi
    if ((skip_image_build)); then forwarded+=(--skip-image-build); fi
    if ((${#requested[@]} > 0)); then forwarded+=("${requested[@]}"); fi
    run_ci_with_merge_master "$base_ref" "$no_fetch" "${forwarded[@]}"
    return $?
  fi

  enable_ci_parity

  if ((! skip_image_build)); then
    if ! check_host_image_freshness 1 2> /dev/null; then
      pull_or_build_image || return
    fi
  fi
  export SHARPPROOF_TOOLING_IMAGE="$image"

  local run_all=0 target_lanes=()
  if ((${#requested[@]} == 0)); then
    run_all=1
    target_lanes=("${lanes[@]}")
  else
    target_lanes=("${requested[@]}")
  fi

  local run_id tree_tag source_label
  run_id="$(date +%s)-$$"
  tree_tag="$(tooling_tag)"
  source_label="${SHARPPROOF_CI_SOURCE_LABEL:-workspace HEAD ($(git rev-parse --short=12 HEAD 2> /dev/null || echo unknown))}"
  local effective_jobs="$jobs"
  if ((effective_jobs > ${#target_lanes[@]})); then
    effective_jobs="${#target_lanes[@]}"
  fi

  echo "SharpProof local CI (${#target_lanes[@]} lane(s), parallelism: ${effective_jobs}, parity: 4 vCPU / 12g RAM / 4g tmpfs / clean volumes)"
  echo "  Image:  $image (tree: ${tree_tag:0:12})"
  echo "  Source: $source_label"

  mkdir -p artifacts/ci-run
  if ((run_all)); then
    rm -rf artifacts/coverage
  fi

  local origin_epoch
  origin_epoch="$(date +%s)"
  local timing_records=() failed_lanes=() failed_logs=()

  if ((${#target_lanes[@]} == 1)); then
    local single_lane="${target_lanes[0]}" single_start single_end single_status=0 single_result="PASS"
    single_start="$(date +%s)"
    printf '[%4ds] START  %-16s (1/1)\n' "$((single_start - origin_epoch))" "$single_lane"
    run_ci_lane_isolated "$single_lane" "$run_id" "" || single_status=$?
    single_end="$(date +%s)"
    if ((single_status != 0)); then
      single_result="FAIL"
      failed_lanes+=("$single_lane")
    fi
    printf '[%4ds] %-6s %-16s (%ds)\n' "$((single_end - origin_epoch))" "$single_result" "$single_lane" "$((single_end - single_start))"
    timing_records+=("${single_end}|${single_lane}|${single_result}|${single_start}|${single_end}")
  else
    local active_pids=() active_lanes=() active_starts=() active_logs=()
    # shellcheck disable=SC2329 # Invoked by trap below.
    cleanup_ci_children() {
      local p
      for p in "${active_pids[@]}"; do
        kill "$p" > /dev/null 2>&1 || true
      done
    }
    trap cleanup_ci_children INT TERM

    local next_idx=0 total="${#target_lanes[@]}" started_count=0 stop_launching=0
    while ((next_idx < total || ${#active_pids[@]} > 0)); do
      while ((stop_launching == 0 && next_idx < total && ${#active_pids[@]} < effective_jobs)); do
        local next_lane="${target_lanes[$next_idx]}"
        local lane_log="artifacts/ci-run/${next_lane}.log"
        local now_s
        now_s="$(date +%s)"
        next_idx=$((next_idx + 1))
        started_count=$((started_count + 1))
        run_ci_lane_isolated "$next_lane" "$run_id" "$lane_log" &
        local child_pid=$!
        active_pids+=("$child_pid")
        active_lanes+=("$next_lane")
        active_starts+=("$now_s")
        active_logs+=("$lane_log")
        printf '[%4ds] START  %-16s (%d/%d active: %d/%d)\n' \
          "$((now_s - origin_epoch))" "$next_lane" "$started_count" "$total" "${#active_pids[@]}" "$effective_jobs"
      done

      local reaped=0 i new_pids=() new_lanes=() new_starts=() new_logs=()
      for ((i = 0; i < ${#active_pids[@]}; i++)); do
        local pid="${active_pids[$i]}"
        if ! kill -0 "$pid" 2> /dev/null; then
          local rc=0 finish_s result="PASS"
          wait "$pid" || rc=$?
          finish_s="$(date +%s)"
          if ((rc != 0)); then
            result="FAIL"
            failed_lanes+=("${active_lanes[$i]}")
            failed_logs+=("${active_logs[$i]}")
            printf '[%4ds] FAIL   %-16s (%ds) -> %s\n' \
              "$((finish_s - origin_epoch))" "${active_lanes[$i]}" "$((finish_s - active_starts[i]))" "${active_logs[$i]}"
            if ((fail_fast)); then
              stop_launching=1
            fi
          else
            printf '[%4ds] PASS   %-16s (%ds)\n' \
              "$((finish_s - origin_epoch))" "${active_lanes[$i]}" "$((finish_s - active_starts[i]))"
          fi
          timing_records+=("${finish_s}|${active_lanes[$i]}|${result}|${active_starts[$i]}|${finish_s}")
          reaped=1
        else
          new_pids+=("${active_pids[$i]}")
          new_lanes+=("${active_lanes[$i]}")
          new_starts+=("${active_starts[$i]}")
          new_logs+=("${active_logs[$i]}")
        fi
      done
      active_pids=("${new_pids[@]}")
      active_lanes=("${new_lanes[@]}")
      active_starts=("${new_starts[@]}")
      active_logs=("${new_logs[@]}")
      if ((reaped == 0 && ${#active_pids[@]} > 0)); then
        sleep 0.2
      fi
    done
    trap - INT TERM
  fi

  if ((run_all)); then
    if ((${#failed_lanes[@]} == 0)); then
      local cov_start cov_end cov_status=0 cov_result="PASS"
      cov_start="$(date +%s)"
      printf '[%4ds] START  %-16s (merge 100%% floor)\n' "$((cov_start - origin_epoch))" "coverage"
      run_ci_lane_isolated coverage "$run_id" "" || cov_status=$?
      cov_end="$(date +%s)"
      if ((cov_status != 0)); then
        cov_result="FAIL"
        failed_lanes+=("coverage")
      fi
      printf '[%4ds] %-6s %-16s (%ds)\n' "$((cov_end - origin_epoch))" "$cov_result" "coverage" "$((cov_end - cov_start))"
      timing_records+=("${cov_end}|coverage|${cov_result}|${cov_start}|${cov_end}")
    else
      echo "Skipping coverage merge because lane(s) failed: ${failed_lanes[*]}" >&2
    fi
  fi

  local timings_md
  timings_md="$(format_local_ci_timings "$origin_epoch" "${timing_records[@]}")"
  printf '%s\n' "$timings_md" | tee artifacts/ci-run/timings.md

  if ((${#failed_lanes[@]} > 0)); then
    echo "Local CI failed lanes: ${failed_lanes[*]}" >&2
    local idx
    for ((idx = 0; idx < ${#failed_logs[@]}; idx++)); do
      local flog="${failed_logs[$idx]}"
      if [[ -f "$flog" ]]; then
        echo "--- tail of $flog ---" >&2
        tail -n 40 "$flog" >&2 || true
      fi
    done
    return 1
  fi
  echo "Local CI passed (${#timing_records[@]} step(s), wall: $(($(date +%s) - origin_epoch))s)."
}

run_lane() {
  # A check lane is one pass over many short-lived .NET processes: instrumenting
  # them for dynamic PGO costs more CPU than the reoptimized code gives back.
  if [[ " ${lanes[*]} " == *" $1 "* ]]; then local -x DOTNET_TieredPGO=0; fi
  case "$1" in
    # Dependency audit, the full analyzer build with -warnaserror (which
    # format-check relies on for everything beyond whitespace), the isolated
    # Attributes/Fuzz-console coverage hosts over that build, and format-check.
    # The format check needs no build, so it runs beside the analyzer build.
    build) side_by_side format_check security_isolated ;;
    # Semantic coverage groups and package partitions, balanced near 5-6 minutes.
    worker-a4) coverage_shard -CoveragePart Semantic -TaskGroup WorkerA4 ;;
    worker-b) coverage_shard -CoveragePart Semantic -TaskGroup WorkerB ;;
    projects) project_coverage ;;
    # The corpus tests run one after another and leave room for the
    # independent repository checks.
    gates-corpus-b) side_by_side docs layout tooling_regressions consumer_baseline gates_corpus_b ;;
    gates-shards) coverage_shard -CoveragePart Semantic -TaskGroup GatesShardsCI ;;
    package-[0-3]) coverage_shard -CoveragePart Package -PackagePartitionCount 4 -PackagePartition "${1#package-}" ;;
    self-apply) all_of self_apply_check ;;
    repository)
      local status=0
      repository_checks || status=$?
      if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
        cat artifacts/lint/summary.md >> "$GITHUB_STEP_SUMMARY" 2> /dev/null || true
      fi
      return "$status"
      ;;
    nightly)
      local nightly_status=0
      tooling nightly || nightly_status=$?
      if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
        cat artifacts/perf/summary.md >> "$GITHUB_STEP_SUMMARY" 2> /dev/null || true
        cat artifacts/perf/self-summary.md >> "$GITHUB_STEP_SUMMARY" 2> /dev/null || true
        cat artifacts/perf/library-nodatime/library-nodatime.md >> "$GITHUB_STEP_SUMMARY" 2> /dev/null || true
      fi
      return "$nightly_status"
      ;;
    oss-census) tooling oss-census -Configuration Release ;;
    oss-audit) tooling oss-audit ;;
    fuzz-[0-9]*) fuzz_shard "${1#fuzz-}" ;;
    release-packages) release_packages ;;
    consumer-image) consumer_image ;;
    image) pull_or_build_image ;;
    image-pull) pull_image ;;
    image-key) image_key ;;
    musl-image-key) musl_image_key ;;
    freebsd-image-key) freebsd_image_key ;;
    scan-image) scan_image ;;
    # The floor applies to the merged total only; a single shard never sees it.
    coverage | coverage-merge) tooling coverage-merge -MinimumLinePercent 100 ;;
    *)
      echo "Unknown lane '$1'. Lanes: ${lanes[*]} ci preflight doctor tooling coverage coverage-merge scan-image nightly oss-census oss-audit fuzz-<n> release-packages consumer-image image image-pull image-key" >&2
      return 2
      ;;
  esac
}

while (($#)); do
  case "$1" in
    --ci-parity)
      enable_ci_parity
      shift
      ;;
    --clean-cache)
      enable_clean_cache
      shift
      ;;
    *) break ;;
  esac
done

if [[ "${1:-}" == --list ]]; then
  printf '["%s"' "${lanes[0]}"
  printf ',"%s"' "${lanes[@]:1}"
  printf ']\n'
elif [[ "${1:-}" == ci ]]; then
  shift
  run_ci "$@"
elif [[ "${1:-}" == preflight ]]; then
  shift
  run_preflight "$@"
elif [[ "${1:-}" == doctor ]]; then
  shift
  run_doctor "$@"
elif [[ "${1:-}" == tooling ]]; then
  shift
  tooling "$@"
elif (($#)); then
  for lane in "$@"; do run_lane "$lane"; done
else
  rm -rf artifacts/coverage
  build_image
  for lane in "${lanes[@]}"; do run_lane "$lane"; done
  run_lane coverage
fi
