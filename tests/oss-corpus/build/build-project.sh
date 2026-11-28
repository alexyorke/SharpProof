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
#   OSS_CORPUS_TARGETS  space-separated solution or project paths, relative to the
#                       repository root, in the order they are restored and built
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

read -r -a targets <<< "${OSS_CORPUS_TARGETS}"

# NuGet audit compares packages with the live advisory database, so the same lock
# files could restore cleanly one day and fail the next. Audit is off for every
# repository; the lock files pin the package contents themselves.
restore_properties=(-p:NuGetAudit=false)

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
            dotnet build "${target}" --configuration Release --no-restore
        done
        log "build succeeded"
        ;;
    *)
        log "unknown mode: ${OSS_CORPUS_MODE}" >&2
        exit 2
        ;;
esac
