#!/bin/bash
# Copies the audit corpus from Windows into a Docker volume, so the audit reads
# it from Linux disk instead of through the Windows share.
set -euo pipefail
# Arguments: the captured compile inputs, and a built tooling image of any worktree.
src="${1:-/c/w/PurelySharp/.claude/worktrees/oss-csharp-submodules/artifacts/oss-audit}"
image="${2:-cover-wt-tooling:local}"
start=$(date +%s)
docker volume rm -f sp-oss-corpus >/dev/null
docker volume create sp-oss-corpus >/dev/null
tar -C "$src" -cf - . | MSYS_NO_PATHCONV=1 docker run -i --rm --user 0 --entrypoint tar -v sp-oss-corpus:/corpus "$image" -C /corpus -xf -
echo "filled in $(( $(date +%s) - start )) s"
MSYS_NO_PATHCONV=1 docker run --rm --entrypoint bash -v sp-oss-corpus:/corpus:ro "$image" -c 'echo "files: $(find /corpus -type f | wc -l)"'
