#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
export SHARPPROOF_HM_SOURCE_COMMIT=${SHARPPROOF_HM_SOURCE_COMMIT:-$(git rev-parse HEAD)}
evidence=${HM_EVIDENCE:-$PWD/artifacts/hm-inference}
mkdir -p "$evidence"
task_root=$(mktemp -d /tmp/hm-solution-performance.XXXXXX)
tar --exclude=bin --exclude=obj -cf - .editorconfig Directory.Build.props Directory.Packages.props global.json \
  SharpProof.HmInference.slnx src/Shared src/SharpProof.HmInference* | tar -C "$task_root" -xf -
cd "$task_root"
dotnet restore SharpProof.HmInference.slnx > restore.log 2>&1 || {
  tail -35 restore.log
  exit 1
}
dotnet build SharpProof.HmInference.slnx --no-restore > build.log 2>&1 || {
  tail -45 build.log
  exit 1
}
output=src/SharpProof.HmInference/bin/Debug/net10.0/SharpProof.HmInference.dll
pwsh -NoLogo -NoProfile -File src/SharpProof.HmInference/benchmark-solution.ps1 -Cli "$output" -SourceCommit "$SHARPPROOF_HM_SOURCE_COMMIT" -Evidence "$evidence" "$@"
