#!/usr/bin/env bash
set -euo pipefail

repo_root="${SHARPPROOF_REPO_ROOT:-/workspace/SharpProof}"
command_name="${1:-build}"
if [[ $# -gt 0 ]]; then
  shift
fi

if [[ -n "${NUGET_SCRATCH:-}" ]]; then
  mkdir -p -- "${NUGET_SCRATCH}"
fi
if [[ -n "${DOTNET_CLI_HOME:-}" ]]; then
  mkdir -p -- "${DOTNET_CLI_HOME}"
fi

cd "${repo_root}"
exec pwsh -NoLogo -NoProfile -File \
  ./eng/scripts/Invoke-SharpProofContainer.ps1 \
  -Command "${command_name}" "$@"
