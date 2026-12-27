#!/usr/bin/env bash
# Builds one pinned external C# repository inside its pinned SDK image.
#
# Every tests/oss-corpus/builds/<id>/compose.yaml runs this script. The compose
# file supplies the pins: the SDK image digest, the submodule mounted at /source,
# and the lock directory. The script never writes into /source.
#
#   OSS_CORPUS_ID       repository id, as listed in tests/oss-corpus/sources.json
#   OSS_CORPUS_MODE     lock  - restore with --use-lock-file and copy every generated
#                               packages.lock.json to /lock-out (the lock directory)
#                       build - restore with --use-lock-file --locked-mode against the
#                               lock files in /locks, then build without restoring again
#                       audit - as build, with the audit dump hook; copies the compile
#                               inputs and reference assemblies into /audit-out
#   OSS_CORPUS_TARGETS  space-separated solution or project paths, relative to the
#                       repository root, in the order they are restored and built
#   OSS_CORPUS_MSBUILD_PROPERTIES  optional space-separated Name=Value pairs, passed to
#                       every restore and build as -p:Name=Value. Set per repository
#                       from msbuildProperties in sources.json.
#   OSS_CORPUS_PREPARE  optional name of a script in build/prepare, sourced in the build
#                       copy before restore. Set per repository from prepare in sources.json.
set -euo pipefail

: "${OSS_CORPUS_ID:?OSS_CORPUS_ID is required}"
: "${OSS_CORPUS_MODE:?OSS_CORPUS_MODE must be lock or build}"
: "${OSS_CORPUS_TARGETS:?OSS_CORPUS_TARGETS is required}"

log() {
  printf '[oss-corpus:%s:%s] %s\n' "${OSS_CORPUS_ID}" "${OSS_CORPUS_MODE}" "$*"
}

# Build in a private copy so that bin and obj directories never reach the
# submodule checkout. The submodule's .git is a pointer into the parent
# repository, which is not mounted, so the copy leaves it out.
work=/work/src
rm -rf /work
mkdir -p "${work}"
tar -C /source --exclude=./.git -cf - . | tar -C "${work}" -xf -
cd "${work}"

# Optional repository preparation from build/prepare, named by the prepare field in sources.json. It is sourced
# so that any PATH change it makes applies to the restore and build below. It runs in every mode, so the lock
# and build services see the same tools.
if [[ -n "${OSS_CORPUS_PREPARE:-}" ]]; then
  log "prepare ${OSS_CORPUS_PREPARE}"
  # The prepare file is chosen by name from sources.json, so ShellCheck cannot follow this source.
  # shellcheck source=/dev/null
  . "/corpus/prepare/${OSS_CORPUS_PREPARE}.sh"
fi

read -r -a targets <<< "${OSS_CORPUS_TARGETS}"

# NuGet audit compares packages with the live advisory database, so the same lock
# files could restore cleanly one day and fail the next. Audit is off for every
# repository; the lock files pin the package contents themselves.
restore_properties=(-p:NuGetAudit=false)

# .NET Framework targets compile through the reference-assembly rule in
# netfx-reference-assemblies.targets. Restore and build get the same properties, so the
# graph that restore locks is the graph that build compiles.
restore_properties+=(-p:CustomBeforeMicrosoftCommonTargets=/corpus/netfx-reference-assemblies.targets)
read -r -a repository_properties <<< "${OSS_CORPUS_MSBUILD_PROPERTIES:-}"
for property in "${repository_properties[@]+"${repository_properties[@]}"}"; do
  restore_properties+=("-p:${property}")
done

# The SDK image bundles FSharp.Core. A repository's own feeds can serve a different
# build of the same version, and whichever source answers first wins, so a cold package
# cache could disagree with the lock files. Install the bundled copy first.
seed_bundled_packages() {
  local nupkg version seed
  for nupkg in /usr/share/dotnet/sdk/*/FSharp/library-packs/FSharp.Core.*.nupkg; do
    [[ -e "${nupkg}" ]] || continue
    version=$(basename "${nupkg}" .nupkg)
    version=${version#FSharp.Core.}
    seed=$(mktemp -d)
    log "install the bundled FSharp.Core ${version}"
    # Run in the seed directory, away from the repository's global.json. The SDK's own
    # framework needs no package from a feed.
    (
      cd "${seed}"
      printf '%s\n' \
        '<Project Sdk="Microsoft.NET.Sdk">' \
        "  <PropertyGroup><TargetFramework>net$(dotnet --version | cut -d. -f1).0</TargetFramework></PropertyGroup>" \
        "  <ItemGroup><PackageReference Include=\"FSharp.Core\" Version=\"[${version}]\" /></ItemGroup>" \
        '</Project>' > seed.csproj
      dotnet restore seed.csproj --source "$(dirname "${nupkg}")" -p:NuGetAudit=false
    )
    rm -rf "${seed}"
  done
}
seed_bundled_packages

# Copies every packages.lock.json below $1 into $2, keeping the relative layout.
copy_lock_files() {
  local from=$1
  local to=$2
  (cd "${from}" && find . -name packages.lock.json -type f -print0) |
    while IFS= read -r -d '' lock; do
      mkdir -p "${to}/$(dirname "${lock}")"
      cp "${from}/${lock}" "${to}/${lock}"
    done
}

case "${OSS_CORPUS_MODE}" in
  lock)
    for target in "${targets[@]}"; do
      log "restore --use-lock-file ${target}"
      dotnet restore "${target}" --use-lock-file "${restore_properties[@]}"
    done
    # Replace the stored lock set with exactly the files this run produced.
    find /lock-out -mindepth 1 -delete
    copy_lock_files "${work}" /lock-out
    log "wrote $(find /lock-out -name packages.lock.json | wc -l) lock files"
    ;;
  build)
    if [[ ! -d /locks ]] || [[ -z "$(find /locks -name packages.lock.json -print -quit)" ]]; then
      log "no lock files in /locks; run the lock service first" >&2
      exit 2
    fi
    copy_lock_files /locks "${work}"
    for target in "${targets[@]}"; do
      log "restore --locked-mode ${target}"
      dotnet restore "${target}" --use-lock-file --locked-mode "${restore_properties[@]}"
    done
    for target in "${targets[@]}"; do
      log "build ${target}"
      dotnet build "${target}" --configuration Release --no-restore "${restore_properties[@]}"
    done
    log "build succeeded"
    ;;
  audit)
    # Builds each target with the audit dump hook, then copies every compile
    # input, reference assembly and strong-name key the dumps name. Files are keyed
    # by the SHA-256 of their path as written in the dump, so the gate can find them.
    if [[ ! -d /locks ]] || [[ -z "$(find /locks -name packages.lock.json -print -quit)" ]]; then
      log "no lock files in /locks; run the lock service first" >&2
      exit 2
    fi
    copy_lock_files /locks "${work}"
    find /audit-out -mindepth 1 -delete
    mkdir -p /audit-out/projects /audit-out/files /audit-out/refs
    : > /audit-out/build-status.txt
    # The first target builds in a clean copy. Forcing a rebuild here can
    # remove NuGet-generated sources such as CommandDotNet's LibLog files.
    # Later targets can share projects and need fresh compiler inputs.
    rebuild=()
    for target in "${targets[@]}"; do
      # A rebuild can clean a shared project's assets before the next target
      # uses it. Restore the graph immediately before each build.
      log "restore --locked-mode ${target}"
      dotnet restore "${target}" --use-lock-file --locked-mode "${restore_properties[@]}"
      log "build ${target} with the audit dump"
      # Source generators write their output to disk only when asked; the audit
      # needs that output as compile inputs.
      status=0
      dotnet build "${target}" --configuration Release --no-restore "${rebuild[@]}" "${restore_properties[@]}" \
        -p:EmitCompilerGeneratedFiles=true \
        -p:CustomAfterMicrosoftCommonTargets=/corpus/audit-dump.targets \
        -p:AuditOutDir=/audit-out/projects > "/audit-out/build-${target//\//_}.log" 2>&1 || status=$?
      printf '%s\t%s\n' "${target}" "${status}" >> /audit-out/build-status.txt
      rebuild=(--no-incremental)
    done
    # Files are keyed by the hash of the path as the dump wrote it. The content comes from
    # $2, which is the snapshot the dump hook took when the project compiled, when there is one.
    copy_by_hash() {
      local path=$1
      local source=$2
      local destination=$3
      local hash
      hash=$(printf '%s' "${path}" | sha256sum | cut -d' ' -f1)
      if [[ -f "${source}" ]]; then
        cp -n "${source}" "${destination}/${hash}"
      else
        printf '%s\n' "${path}" >> /audit-out/missing.txt
      fi
    }
    for dump in /audit-out/projects/*.txt; do
      [[ -e "${dump}" ]] || continue
      while IFS= read -r line; do
        case "${line}" in
          COMPILE=* | CONFIG=*)
            compile="${line#*=}"
            snapshot="/audit-out/compile-inputs${compile}"
            if [[ -f "${snapshot}" ]]; then source="${snapshot}"; else source="${compile}"; fi
            copy_by_hash "${compile}" "${source}" /audit-out/files
            ;;
          KEYFILE=?*)
            key="${line#KEYFILE=}"
            copy_by_hash "${key}" "${key}" /audit-out/files
            ;;
          REF=*)
            ref="${line#REF=}"
            copy_by_hash "${ref}" "${ref}" /audit-out/refs
            ;;
        esac
      done < "${dump}"
    done
    log "dumped $(find /audit-out/projects -name '*.txt' | wc -l) projects, $(find /audit-out/files -type f | wc -l) source files, $(find /audit-out/refs -type f | wc -l) references"
    ;;
  *)
    log "unknown mode: ${OSS_CORPUS_MODE}" >&2
    exit 2
    ;;
esac
