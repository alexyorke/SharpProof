#!/usr/bin/env bash
# Build the prototype in a private copy and run its checks side by side.
# Usage: verify.sh [shard/count]
#   HM_JOBS                      checks to run at once (default: half the CPUs)
#   HM_EVIDENCE                  where logs and evidence go (default: artifacts/hm-inference)
#   SHARPPROOF_HM_SOURCE_COMMIT  commit to record (default: HEAD)
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
shard=${1:-1/1}
if ! [[ $shard =~ ^([1-9][0-9]*)/([1-9][0-9]*)$ ]] || (( BASH_REMATCH[1] > BASH_REMATCH[2] )); then
  echo "Expected a shard such as 2/3, not '$shard'." >&2
  exit 2
fi
index=${BASH_REMATCH[1]} count=${BASH_REMATCH[2]}
jobs=${HM_JOBS:-$(( $(nproc) > 3 ? $(nproc) / 2 : 1 ))}
export SHARPPROOF_HM_SOURCE_COMMIT=${SHARPPROOF_HM_SOURCE_COMMIT:-$(git rev-parse HEAD)}
export HM_EVIDENCE=${HM_EVIDENCE:-$PWD/artifacts/hm-inference}
logs=$HM_EVIDENCE/logs-$index-of-$count
rm -rf "$logs"
mkdir -p "$logs"
say() { echo "$(date '+%F %T') | $*"; }

work=$(mktemp -d /tmp/hm-inference.XXXXXX)
tar --exclude=bin --exclude=obj -cf - .editorconfig Directory.Build.props Directory.Packages.props global.json \
  SharpProof.HmInference.slnx src/Shared src/SharpProof.HmInference* | tar -C "$work" -xf -
cd "$work"
say "restore, build and pack"
{ dotnet restore SharpProof.HmInference.slnx --locked-mode \
  && dotnet build SharpProof.HmInference.slnx --no-restore -warnaserror \
  && dotnet pack src/SharpProof.HmInference.CodeFixes --no-build -c Debug -p:RepositoryCommit="$SHARPPROOF_HM_SOURCE_COMMIT" -o packages; } > "$logs/build.log" 2>&1 || {
  grep -E ' (error|warning) ' "$logs/build.log" | sort -u | head -45
  exit 1
}
here=src/SharpProof.HmInference
output=$here/bin/Debug/net10.0/SharpProof.HmInference.dll
packages=$PWD/packages
version=$(basename "$packages"/SharpProof.HmInference.*.nupkg .nupkg)
version=${version#SharpProof.HmInference.}

checks=(package samples hm-samples)
self_tests=42
for (( i = 1; i <= self_tests; i++ )); do checks+=("self-test-$i"); done
for script in "$here"/verify-*.sh; do
  name=$(basename "$script" .sh)
  name=${name#verify-}
  [[ $name == package || $name == performance ]] && continue
  checks+=("$name")
  # Scripts that accept a package source also check the packed analyzer.
  if grep -qF '"$#" -eq 3' "$script"; then checks+=("package-$name"); fi
done
run_check() {
  case $1 in
    samples | hm-samples) dotnet "$output" "--$1" ;;
    package) bash "$here/verify-package.sh" "$output" "$packages" ;;
    package-*) bash "$here/verify-${1#package-}.sh" "$output" "$packages" "$version" ;;
    self-test-*) dotnet "$output" --self-test "${1#self-test-}/$self_tests" ;;
    *) bash "$here/verify-$1.sh" "$output" ;;
  esac
}
selected=()
for i in "${!checks[@]}"; do
  (( i % count == index - 1 )) && selected+=("${checks[$i]}")
done
total=${#selected[@]}
# This check compares timing samples, so it runs after the others finish.
(( index == 1 )) && total=$(( total + 1 ))

results=$logs/results.txt
: > "$results"
started=$SECONDS
start_check() {
  local begin=$SECONDS outcome=passed
  ( set -euo pipefail; run_check "$1" ) > "$logs/$1.log" 2>&1 || outcome=FAILED
  echo "$outcome $1 $(( SECONDS - begin ))s" >> "$results"
}
progress() {
  local finished failed elapsed=$(( SECONDS - started )) eta=unknown
  finished=$(wc -l < "$results")
  failed=$(grep -c '^FAILED' "$results" || true)
  (( finished > 0 )) && eta=$(( elapsed * (total - finished) / finished ))s
  say "$finished/$total checks ($(( finished * 100 / total ))%) | elapsed ${elapsed}s | ETA $eta | failed $failed | running $(jobs -rp | wc -l)"
}
wait_below() {
  local ticks=0
  while (( $(jobs -rp | wc -l) >= $1 )); do
    sleep 1
    (( ++ticks % 10 == 0 )) && progress
  done
  return 0
}
say "shard $shard: $total checks, $jobs at once"
for name in "${selected[@]}"; do
  wait_below "$jobs"
  start_check "$name" &
done
wait_below 1
if (( index == 1 )); then
  start_check performance &
  wait_below 1
fi
progress
sort -k3 -rn -t' ' "$results"
if grep -q '^FAILED' "$results"; then
  while read -r _ name _; do
    echo "=== $name failed; end of $logs/$name.log"
    tail -45 "$logs/$name.log"
  done < <(grep '^FAILED' "$results")
  exit 1
fi
