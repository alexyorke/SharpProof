#!/usr/bin/env bash
# The whole CI, runnable locally. GitHub Actions runs each lane on its own
# runner by calling this script; nothing else in .github decides what runs.
#
#   ./ci.sh                 build the image, run every lane in order, merge coverage
#   ./ci.sh build projects  run the named lanes
#   ./ci.sh image           build the tooling image (or pull it; see pull_or_build_image)
#   ./ci.sh image-pull      try only the verified cache, before restoring build inputs
#   ./ci.sh coverage        merge artifacts/coverage/**/lines.tsv into summary.md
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

# Extra `-f` Compose files for one compose_run call; lint() sets it locally.
compose_files=()

docker_host_path() {
  if command -v cygpath > /dev/null 2>&1; then
    cygpath -m "$1"
  else
    printf '%s\n' "$1"
  fi
}

compose_run() {
  local common git_directory relative pointer="" status=0 mounts=()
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
  docker compose "${compose_files[@]}" run --rm "${mounts[@]}" "$@" || status=$?
  if [[ -n "$pointer" ]]; then rm -f -- "$pointer"; fi
  return "$status"
}

tooling() {
  compose_run -e GITHUB_RUN_ID -e GITHUB_RUN_ATTEMPT -e GITHUB_SHA tooling "$@"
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
    --load --tag "$image" --build-arg USER_UID=1000 --build-arg USER_GID=1000 \
    "${native_context[@]}" "${musl_context[@]}" "${freebsd_context[@]}" --progress plain .
  local container=""
  if [[ -n "$cache" && ${#native_context[@]} -eq 0 ]]; then
    rm -rf "$cache" && mkdir -p "$cache"
    container="$(docker create "$image")"
    docker cp "$container:/opt/sharpproof/windows-native" "$cache/payload"
  fi
  if [[ -n "$musl_cache" && ${#musl_context[@]} -eq 0 ]]; then
    rm -rf "$musl_cache" && mkdir -p "$musl_cache"
    if [[ -z "$container" ]]; then container="$(docker create "$image")"; fi
    docker cp "$container:/opt/sharpproof/musl-native" "$musl_cache/payload"
  fi
  if [[ -n "$freebsd_cache" && ${#freebsd_context[@]} -eq 0 ]]; then
    rm -rf "$freebsd_cache" && mkdir -p "$freebsd_cache"
    if [[ -z "$container" ]]; then container="$(docker create "$image")"; fi
    docker cp "$container:/opt/sharpproof/freebsd-native" "$freebsd_cache/payload"
  fi
  if [[ -n "$container" ]]; then docker rm "$container" > /dev/null; fi
}

# The tree hash selects a cache candidate. Provenance authorizes its use.
tooling_tag() {
  git ls-files --stage eng/container | sha256sum | cut -c1-64
}

lint_tag() {
  printf 'lint-%s\n' "$(git ls-files --stage eng/container eng/lint | sha256sum | cut -c1-64)"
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

build_lint_image() {
  docker buildx build --platform linux/amd64 --file eng/lint/Dockerfile --load \
    --tag "${project}-lint:local" --build-context "canonical_tooling=docker-image://$image" \
    --progress plain .
}

pull_lint_image() {
  verify_and_pull_image "${SHARPPROOF_LINT_IMAGE_REGISTRY:-}" "$(lint_tag)" "${project}-lint:local"
}

# SHARPPROOF_LINT_IMAGE_PUSH=1 always builds a fresh lint image for attestation.
pull_or_build_lint_image() {
  local registry="${SHARPPROOF_LINT_IMAGE_REGISTRY:-}" remote digest
  if [[ -n "$registry" && "${SHARPPROOF_LINT_IMAGE_PUSH:-}" != 1 ]]; then
    if pull_lint_image; then return; fi
    echo "::notice::No verified lint image cache available. Building from tooling image."
  fi
  build_lint_image
  if [[ -n "$registry" && "${SHARPPROOF_LINT_IMAGE_PUSH:-}" == 1 ]]; then
    remote="$registry:$(lint_tag)"
    docker tag "${project}-lint:local" "$remote"
    docker push --quiet "$remote"
    digest="$(docker buildx imagetools inspect "$remote" --format '{{.Manifest.Digest}}')"
    [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
    printf 'lint-image-name=%s\nlint-image-digest=%s\n' "$registry" "$digest" >> "$GITHUB_OUTPUT"
  fi
}

# Lint runs on the prepared tooling image; `docker compose build lint` would
# rebuild tooling through its service:tooling context. `compose run lint` would
# too, so the run uses an override that drops the lint service's build.
lint() {
  local compose_files=(-f compose.yaml -f eng/ci/compose.prebuilt-lint.yaml)
  pull_or_build_lint_image &&
    compose_run -e GITHUB_TOKEN lint
}

# Projects already runs the API inventory and catalog tests under coverage.
# Require fresh reports from this run even in a reused local checkout.
project_coverage() {
  local report reports=(artifacts/api-coverage/{catalog,intrinsic}-test-evidence.{json,md})
  rm -f -- "${reports[@]}" || return
  coverage_shard -CoveragePart Semantic -TaskGroup Projects || return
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
  mkdir -p artifacts &&
    docker run --rm -v /var/run/docker.sock:/var/run/docker.sock -v "$PWD:/repo" -w /repo \
      anchore/grype:v0.120.1@sha256:e4a44ef45d285b829ce6efe2642980329661bd2d18eab5fc539138d4adaebbbe \
      "docker:$image" --config .grype.yaml --only-fixed --fail-on high \
      --output table --output json=artifacts/toolchain-vulnerabilities.json
}

# The image scan only reads the tooling image, so it runs beside the other
# checks. Its output follows theirs, and its failure fails the lane like theirs.
repository_checks() {
  local status=0 scan_status=0 scan_log scan_pid
  scan_log="$(mktemp)" || return
  scan_image > "$scan_log" 2>&1 &
  scan_pid=$!
  all_of lint gates_corpus_a || status=$?
  wait "$scan_pid" || scan_status=$?
  echo "::group::scan_image"
  cat "$scan_log"
  echo "::endgroup::"
  rm -f -- "$scan_log"
  if ((scan_status)); then
    echo "Failed: scan_image" >&2
    status=1
  fi
  return "$status"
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
gates_corpus_a() { coverage_shard -CoveragePart Semantic -TaskGroup GatesCorpusA; }

run_lane() {
  case "$1" in
    # Dependency audit, the full analyzer build with -warnaserror (which
    # format-check relies on for everything beyond whitespace), the isolated
    # Attributes/Fuzz-console coverage hosts over that build, and format-check.
    build) all_of security_isolated format_check ;;
    # Semantic coverage groups and package partitions, balanced near 5-6 minutes.
    worker-a4) coverage_shard -CoveragePart Semantic -TaskGroup WorkerA4 ;;
    worker-b) coverage_shard -CoveragePart Semantic -TaskGroup WorkerB ;;
    projects) project_coverage ;;
    gates-corpus-b) coverage_shard -CoveragePart Semantic -TaskGroup GatesCorpusB ;;
    gates-shards) coverage_shard -CoveragePart Semantic -TaskGroup GatesShards ;;
    package-[0-3]) coverage_shard -CoveragePart Package -PackagePartitionCount 4 -PackagePartition "${1#package-}" ;;
    self-apply) all_of self_apply_check docs layout tooling_regressions consumer_baseline ;;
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
    lint-image) pull_or_build_lint_image ;;
    lint-image-pull) pull_lint_image ;;
    image-key) image_key ;;
    musl-image-key) musl_image_key ;;
    freebsd-image-key) freebsd_image_key ;;
    # The floor applies to the merged total only; a single shard never sees it.
    coverage) pwsh -NoLogo -NoProfile -File eng/scripts/Invoke-SharpProofCoverage.ps1 -Part Merge -MinimumLinePercent 100 ;;
    *)
      echo "Unknown lane '$1'. Lanes: ${lanes[*]} coverage nightly oss-census oss-audit fuzz-<n> release-packages consumer-image image image-pull lint-image lint-image-pull image-key" >&2
      return 2
      ;;
  esac
}

if [[ "${1:-}" == --list ]]; then
  printf '["%s"' "${lanes[0]}"
  printf ',"%s"' "${lanes[@]:1}"
  printf ']\n'
elif (($#)); then
  for lane in "$@"; do run_lane "$lane"; done
else
  rm -rf artifacts/coverage
  build_image
  for lane in "${lanes[@]}"; do run_lane "$lane"; done
  run_lane coverage
fi
