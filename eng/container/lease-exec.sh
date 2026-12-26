#!/usr/bin/env bash
# Crash-safe POSIX flock concurrency lease wrapper shared across containers.
# Holds the lock FD in this thin supervisor process and closes it inside the
# child before exec so background daemons (such as VBCSCompiler) never leak
# leases. Kernel closes the FD atomically on normal exit, cancellation, or
# SIGKILL/OOM crash.
set -euo pipefail

kind="job"
lease_dir="${SHARPPROOF_CONCURRENCY_LEASE_DIR:-/run/sharpproof-leases}"
max_slots=""
count_only=0

while (($# > 0)); do
  case "$1" in
    --kind)
      if (($# < 2)); then
        echo "Missing value for --kind." >&2
        exit 2
      fi
      kind="$2"
      shift 2
      ;;
    --lease-dir)
      if (($# < 2)); then
        echo "Missing value for --lease-dir." >&2
        exit 2
      fi
      lease_dir="$2"
      shift 2
      ;;
    --max-slots)
      if (($# < 2)); then
        echo "Missing value for --max-slots." >&2
        exit 2
      fi
      max_slots="$2"
      shift 2
      ;;
    --count)
      count_only=1
      shift
      ;;
    --)
      shift
      break
      ;;
    *)
      break
      ;;
  esac
done

case "${kind}" in
  job)
    default_slots="${SHARPPROOF_CONCURRENCY_MAX_SLOTS:-32}"
    ;;
  restore)
    default_slots="${SHARPPROOF_CONCURRENCY_RESTORE_SLOTS:-2}"
    ;;
  *)
    echo "Unsupported lease kind '${kind}'. Expected 'job' or 'restore'." >&2
    exit 2
    ;;
esac

if [[ -z "${max_slots}" ]]; then
  max_slots="${default_slots}"
fi
if [[ ! "${max_slots}" =~ ^[0-9]+$ ]] || ((max_slots < 1 || max_slots > 256)); then
  echo "Invalid --max-slots value '${max_slots}'." >&2
  exit 2
fi

if ((count_only == 1)); then
  active=0
  if [[ -d "${lease_dir}" ]]; then
    for ((slot = 0; slot < max_slots; slot++)); do
      lock_file="$(printf '%s/%s-%02d.lock' "${lease_dir}" "${kind}" "${slot}")"
      if [[ ! -f "${lock_file}" ]]; then
        continue
      fi
      if ! flock -n "${lock_file}" true 2> /dev/null; then
        active=$((active + 1))
      fi
    done
  fi
  printf '%d\n' "${active}"
  exit 0
fi

if (($# == 0)); then
  echo "Usage: $0 [--kind job|restore] [--lease-dir <dir>] [--max-slots <n>] -- <command> [args...]" >&2
  exit 2
fi

if [[ "${GITHUB_ACTIONS:-}" == "true" || "${SHARPPROOF_CONCURRENCY_LEASE:-1}" == "0" ]]; then
  exec "$@"
fi

if [[ ! -d "${lease_dir}" || ! -w "${lease_dir}" ]]; then
  exec "$@"
fi

child_pid=""
interrupted=0
acquired_slot=-1

# shellcheck disable=SC2329 # Invoked indirectly by signal traps below.
forward_signal() {
  local sig="$1"
  interrupted=1
  if [[ -n "${child_pid}" ]]; then
    kill "-${sig}" "${child_pid}" 2> /dev/null || true
  fi
}

trap 'forward_signal INT' INT
trap 'forward_signal TERM' TERM
trap 'forward_signal HUP' HUP

while ((acquired_slot < 0)); do
  if ((interrupted == 1)); then
    exit 143
  fi
  for ((slot = 0; slot < max_slots; slot++)); do
    lock_file="$(printf '%s/%s-%02d.lock' "${lease_dir}" "${kind}" "${slot}")"
    exec 9>> "${lock_file}"
    if flock -n 9; then
      acquired_slot="${slot}"
      break
    fi
    exec 9>&-
  done
  if ((acquired_slot < 0)); then
    sleep 0.1
  fi
done

export SHARPPROOF_CONCURRENCY_LEASE_HELD=1
export SHARPPROOF_CONCURRENCY_LEASE_SLOT="${acquired_slot}"

# Close FD 9 inside the child before exec so detached children (e.g. Roslyn
# VBCSCompiler) never inherit the lease file descriptor, while preserving stdin.
(
  exec 9>&-
  exec "$@"
) <&0 &
child_pid=$!

set +e
wait "${child_pid}"
child_rc=$?
# If interrupted by a signal, finish waiting for the child to exit cleanly.
while kill -0 "${child_pid}" 2> /dev/null; do
  wait "${child_pid}"
  child_rc=$?
done
set -e

exec 9>&-
exit "${child_rc}"
