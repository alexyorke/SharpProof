#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
assembly_path=""
include_sha256=0
timeout_ms="${SHARPPROOF_MVID_TIMEOUT_MS:-30000}"
executable="pwsh"
mvid_script="${script_dir}/Get-SharpProofModuleVersionId.ps1"
diagnostics_file=""

usage() {
  echo "Usage: $0 --path <assembly-path> [--include-sha256] [--timeout-ms <ms>] [--executable <cmd>] [--script <ps1>] [--diagnostics-file <path>]" >&2
}

while (($# > 0)); do
  case "$1" in
    --path)
      if (($# < 2)); then
        echo "Missing value for --path." >&2
        exit 2
      fi
      assembly_path="$2"
      shift 2
      ;;
    --include-sha256)
      include_sha256=1
      shift
      ;;
    --timeout-ms)
      if (($# < 2)); then
        echo "Missing value for --timeout-ms." >&2
        exit 2
      fi
      timeout_ms="$2"
      shift 2
      ;;
    --executable)
      if (($# < 2)); then
        echo "Missing value for --executable." >&2
        exit 2
      fi
      executable="$2"
      shift 2
      ;;
    --script)
      if (($# < 2)); then
        echo "Missing value for --script." >&2
        exit 2
      fi
      mvid_script="$2"
      shift 2
      ;;
    --diagnostics-file)
      if (($# < 2)); then
        echo "Missing value for --diagnostics-file." >&2
        exit 2
      fi
      diagnostics_file="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage
      exit 2
      ;;
  esac
done

if [[ -z "${assembly_path}" ]]; then
  echo "The --path argument is required." >&2
  usage
  exit 2
fi

if [[ ! "${timeout_ms}" =~ ^[0-9]+$ ]] || ((timeout_ms <= 0)); then
  echo "The --timeout-ms value must be a positive integer (got '${timeout_ms}')." >&2
  exit 2
fi

now_ms() {
  if [[ -r /proc/uptime ]]; then
    local up _rest sec frac
    read -r up _rest < /proc/uptime
    sec="${up%%.*}"
    frac="${up#*.}"
    frac="${frac}000"
    frac="${frac:0:3}"
    echo $((10#${sec} * 1000 + 10#${frac}))
  else
    date +%s%3N
  fi
}

json_escape() {
  local s="$1"
  s="${s//\\/\\\\}"
  s="${s//\"/\\\"}"
  s="${s//$'\r'/\\r}"
  s="${s//$'\n'/\\n}"
  s="${s//$'\t'/\\t}"
  printf '%s' "${s}"
}

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/sharpproof-mvid.XXXXXX")"
stdout_file="${work_dir}/stdout.txt"
stderr_file="${work_dir}/stderr.txt"
child_pid=""
start_ms="$(now_ms)"
cleaned_up=0

group_has_processes() {
  local pgid="$1"
  local pids
  pids="$(ps -o pid= -g "${pgid}" 2> /dev/null | tr -d '[:space:]' || true)"
  [[ -n "${pids}" ]]
}

snapshot_process_tree() {
  local pgid="$1"
  if [[ -z "${pgid}" ]]; then
    return 0
  fi
  ps -o pid=,ppid=,pgid=,stat=,etimes=,comm= -g "${pgid}" 2> /dev/null | head -n 40 || true
}

read_tail_safe() {
  local file_path="$1"
  if [[ -f "${file_path}" ]]; then
    tail -c 2048 "${file_path}" 2> /dev/null | sed -E 's/\x1b\[[0-9;]*[[:alpha:]]//g' | tr -cd '\11\12\15\40-\176' || true
  fi
}

terminate_process_group() {
  local pgid="$1"
  if [[ -z "${pgid}" ]]; then
    return 0
  fi
  kill -TERM -- "-${pgid}" 2> /dev/null || true
  local deadline_ms=$(($(now_ms) + 500))
  while group_has_processes "${pgid}"; do
    if (($(now_ms) >= deadline_ms)); then
      break
    fi
    sleep 0.05
  done
  kill -KILL -- "-${pgid}" 2> /dev/null || true
  if [[ -n "${child_pid}" ]]; then
    wait "${child_pid}" 2> /dev/null || true
  fi
}

write_diagnostics() {
  local status="$1"
  local exit_code="$2"
  local process_tree="$3"
  local elapsed_ms=$(($(now_ms) - start_ms))
  if [[ -z "${diagnostics_file}" ]]; then
    return 0
  fi
  local diag_dir
  diag_dir="$(dirname -- "${diagnostics_file}")"
  mkdir -p -- "${diag_dir}"
  local target_exists="false"
  local target_size=-1
  if [[ -e "${assembly_path}" ]]; then
    target_exists="true"
    target_size="$(stat -c %s -- "${assembly_path}" 2> /dev/null || echo -1)"
  fi
  local include_sha_json="false"
  if ((include_sha256 == 1)); then
    include_sha_json="true"
  fi
  local stdout_tail stderr_tail
  stdout_tail="$(read_tail_safe "${stdout_file}")"
  stderr_tail="$(read_tail_safe "${stderr_file}")"
  cat << EOF > "${diagnostics_file}"
{
  "status": "$(json_escape "${status}")",
  "exitCode": ${exit_code},
  "elapsedMs": ${elapsed_ms},
  "timeoutMs": ${timeout_ms},
  "childPgid": "${child_pid:-0}",
  "targetPath": "$(json_escape "${assembly_path}")",
  "targetExists": ${target_exists},
  "targetSizeBytes": ${target_size},
  "includeSha256": ${include_sha_json},
  "processTree": "$(json_escape "${process_tree}")",
  "stdoutTail": "$(json_escape "${stdout_tail}")",
  "stderrTail": "$(json_escape "${stderr_tail}")"
}
EOF
}

cleanup_workdir() {
  if ((cleaned_up == 0)); then
    cleaned_up=1
    rm -rf -- "${work_dir}"
  fi
}

handle_signal() {
  local sig_name="$1"
  local sig_exit="$2"
  trap - INT TERM HUP
  local tree=""
  if [[ -n "${child_pid}" ]]; then
    tree="$(snapshot_process_tree "${child_pid}")"
    terminate_process_group "${child_pid}"
  fi
  local elapsed_ms=$(($(now_ms) - start_ms))
  write_diagnostics "cancelled_${sig_name}" "${sig_exit}" "${tree}"
  echo "SharpProof module version ID check cancelled by ${sig_name} after ${elapsed_ms} ms for '${assembly_path}'; terminated invocation process group ${child_pid:-none}." >&2
  cleanup_workdir
  exit "${sig_exit}"
}

trap 'handle_signal INT 130' INT
trap 'handle_signal TERM 143' TERM
trap 'handle_signal HUP 129' HUP
trap cleanup_workdir EXIT

cmd=(
  "${executable}"
  -NoLogo
  -NoProfile
  -NonInteractive
  -File
  "${mvid_script}"
  -Path
  "${assembly_path}"
)
if ((include_sha256 == 1)); then
  cmd+=(-IncludeSha256)
fi

# Launch the child as its own session/process-group leader so timeout and
# cancellation cleanup terminates only this invocation's process tree.
setsid "${cmd[@]}" > "${stdout_file}" 2> "${stderr_file}" < /dev/null &
child_pid=$!

timed_out=0
deadline_ms=$((start_ms + timeout_ms))
while kill -0 "${child_pid}" 2> /dev/null; do
  if (($(now_ms) >= deadline_ms)); then
    timed_out=1
    break
  fi
  sleep 0.05
done

if ((timed_out == 1)); then
  tree="$(snapshot_process_tree "${child_pid}")"
  elapsed_ms=$(($(now_ms) - start_ms))
  terminate_process_group "${child_pid}"
  write_diagnostics "timeout" 124 "${tree}"
  stderr_tail="$(read_tail_safe "${stderr_file}")"
  echo "SharpProof module version ID check timed out after ${elapsed_ms} ms (limit ${timeout_ms} ms) for '${assembly_path}'; terminated invocation process group ${child_pid}." >&2
  if [[ -n "${tree}" ]]; then
    echo "Process tree snapshot (pid ppid pgid stat etimes comm):" >&2
    printf '%s\n' "${tree}" >&2
  fi
  if [[ -n "${stderr_tail}" ]]; then
    echo "Child stderr tail:" >&2
    printf '%s\n' "${stderr_tail}" >&2
  fi
  exit 124
fi

set +e
wait "${child_pid}"
child_rc=$?
set -e

# Reap/terminate any lingering background grandchildren left in this invocation's group.
if group_has_processes "${child_pid}"; then
  terminate_process_group "${child_pid}"
fi

if ((child_rc != 0)); then
  write_diagnostics "child_error" "${child_rc}" ""
  stderr_tail="$(read_tail_safe "${stderr_file}")"
  if [[ -n "${stderr_tail}" ]]; then
    printf '%s\n' "${stderr_tail}" >&2
  fi
  echo "SharpProof module version ID check failed with exit code ${child_rc} for '${assembly_path}'." >&2
  exit "${child_rc}"
fi

output_value="$(tr -d '\r' < "${stdout_file}" | sed -e '/^[[:space:]]*$/d')"
if [[ -z "${output_value}" ]]; then
  write_diagnostics "empty_output" 1 ""
  echo "SharpProof module version ID check returned empty output for '${assembly_path}'." >&2
  exit 1
fi

write_diagnostics "ok" 0 ""
printf '%s\n' "${output_value}"
