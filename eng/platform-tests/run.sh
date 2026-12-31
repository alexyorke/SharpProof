#!/usr/bin/env bash
# Runs the tests natively on this platform, against the packed SharpProof packages.
# Usage: run.sh <package folder> <runtime identifier> [group]
# Group is core (13 projects), worker (Worker only), or layout (Gates and
# Package integration, which read other projects' build output). The nightly
# workflow runs the groups as parallel legs; the default is all groups.
# Every project runs even if an earlier one fails; check-results.py decides the result.
set -uo pipefail
cd "$(dirname "$0")/../.."

rid="$2"
python="$(command -v python3 || command -v python)"
work="$PWD/artifacts/platform-tests"
if command -v cygpath > /dev/null; then work="$(cygpath -m "$work")"; fi
rm -rf "$work"
mkdir -p "$work/results" "$work/package"
"$python" -m zipfile -e "$1"/SharpProof.Verifier.*.nupkg "$work/package"
export SHARPPROOF_PACKAGE_SOURCE="$1"
export SHARPPROOF_REPO_ROOT="$PWD"
# Deeply nested code overflows small stacks, which ends the whole test process. 4 MB
# is only sometimes enough on Windows, and .NET does not start with 8 MB on Alpine,
# so use 6 MB (here in hex). Linux threads get 8 MB, but Windows and Alpine give
# 1.5 MB and macOS 512 KB, so SharpProof itself can still crash there.
export DOTNET_DefaultStackSize=600000
# 32-bit processes need less stack and have little address space.
if [[ "$rid" = win-x86 ]]; then export DOTNET_DefaultStackSize=400000; fi
if [[ "$(uname)" = Darwin ]]; then
  # The default temporary folder is behind a link, which SharpProof rejects.
  TMPDIR="$(cd "${TMPDIR:-/tmp}" && pwd -P)"
  export TMPDIR
fi

say() { echo "$(date '+%F %T') | $* | elapsed ${SECONDS}s"; }

build() {
  dotnet build "$1" -c Release > "$work/$(basename "$1").build.log" 2>&1 && return
  say "$(basename "$1") did not build"
  grep -E 'error ' "$work/$(basename "$1").build.log" | sort -u | head -20
  echo "$(basename "$1")" >> "$work/not-built.txt"
  return 1
}

run() {
  local name="$1" target="$2" settings=(RunConfiguration.TreatNoTestsAsError=true)
  shift 2
  # A 32-bit process has 2 GB for everything, and several of these tests at once need more.
  case "$rid $name" in
    "win-x86 SharpProof.Compiler.Semantics.Tests" | "win-x86 SharpProof.Worker.Tests" | "win-x86 SharpProof.Gates.Tests")
      settings+=(NUnit.NumberOfTestWorkers=1) ;;
  esac
  dotnet test "$target" --blame-hang-timeout 10m --results-directory "$work/results/$name" \
    --logger "trx;LogFilePrefix=results" "$@" -- "${settings[@]}" \
    > "$work/$name.log" 2>&1
  say "$name"
  grep -E '^(Passed|Failed)!' "$work/$name.log"
}

# These tests load Z3, which SharpProof only accepts from its package layout.
run_from_package_layout() {
  local project="$1" name tools
  name="$(basename "$project")"
  shift
  build "$project" || return
  tools="$work/$name/tools"
  mkdir -p "$tools"
  cp -R "$project/bin/Release/net10.0" "$tools/net10"
  cp -R "$work/package/tools/native" "$work/package/tools/shared" "$tools/"
  cp "$tools/shared/worker/Microsoft.Z3.dll" "$tools/net10/"
  run "$name" "$tools/net10/$name.dll" "$@"
}

group="${3:-all}"
case "$group" in core | worker | layout | all) ;; *) echo "unknown group: $group" >&2; exit 2 ;; esac

if [[ "$group" = all || "$group" = core ]]; then
  for project in \
    src/SharpProof.{Attributes,Dataflow,CodeFixes,Compiler.Semantics,Ir,Specs,Analyzer,Frontend,DeveloperExperience,Tool}.Tests \
    tests/SharpProof.Testing.Tests; do
    if build "$project"; then run "$(basename "$project")" "$project" -c Release --no-build; fi
  done
  run_from_package_layout src/SharpProof.Smt.Tests
  run_from_package_layout tests/SharpProof.Fuzz.Tests --filter "FullyQualifiedName!~FuzzConsoleCancellationTests"
fi

if [[ "$group" = all || "$group" = worker ]]; then
  run_from_package_layout src/SharpProof.Worker.Tests
fi

if [[ "$group" = layout ]]; then
  # This leg runs alone, so build (without running) everything the copies below
  # need, in the same projects the other groups build and run.
  for project in \
    src/SharpProof.{Attributes,Dataflow,CodeFixes,Compiler.Semantics,Ir,Specs,Analyzer,Frontend,DeveloperExperience,Tool,Worker}.Tests \
    src/SharpProof.Smt.Tests tests/SharpProof.{Fuzz,Testing}.Tests; do
    build "$project"
  done
fi

# These read other projects' build output from bin/<folder above net10>, which
# is bin/tools when they run from the package layout.
if [[ "$group" = all || "$group" = layout ]]; then
for project in src/SharpProof.{Attributes,Verifier}/*.csproj tests/SharpProof.Gates.Tests src/SharpProof.Package.IntegrationTests; do
  build "$project"
done
for folder in src/*/bin tests/*/bin; do
  case "$folder" in *.Tests/bin | *.IntegrationTests/bin) continue ;; esac
  [[ -d "$folder/Release" ]] || continue
  rm -rf "$folder/tools"
  cp -R "$folder/Release" "$folder/tools"
  # Child processes load Z3 as well, so give them the package layout too.
  if [[ -f "$folder/tools/net10.0/SharpProof.Worker.dll" ]]; then
    # Windows accepts the folder name as it is, and SharpProof rejects links there.
    if [[ -z "$(command -v cygpath)" ]]; then
      mv "$folder/tools/net10.0" "$folder/tools/net10"
      ln -s net10 "$folder/tools/net10.0"
    fi
    cp -R "$work/package/tools/native" "$work/package/tools/shared" "$folder/tools/"
    cp "$folder/tools/shared/worker/Microsoft.Z3.dll" "$folder/tools/net10.0/"
  fi
done
run_from_package_layout tests/SharpProof.Gates.Tests
run_from_package_layout src/SharpProof.Package.IntegrationTests
fi

case "$group" in
  core) expected="SharpProof.Attributes.Tests,SharpProof.Dataflow.Tests,SharpProof.CodeFixes.Tests,SharpProof.Compiler.Semantics.Tests,SharpProof.Ir.Tests,SharpProof.Specs.Tests,SharpProof.Analyzer.Tests,SharpProof.Frontend.Tests,SharpProof.DeveloperExperience.Tests,SharpProof.Tool.Tests,SharpProof.Testing.Tests,SharpProof.Smt.Tests,SharpProof.Fuzz.Tests" ;;
  worker) expected="SharpProof.Worker.Tests" ;;
  layout) expected="SharpProof.Gates.Tests,SharpProof.Package.IntegrationTests" ;;
  all) expected="" ;;
esac
"$python" eng/platform-tests/check-results.py "$work" "$rid" "$expected"
