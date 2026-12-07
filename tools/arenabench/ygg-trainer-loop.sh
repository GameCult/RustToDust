#!/usr/bin/env bash
set -euo pipefail

# Continuous headless ArenaBench trainer loop for Yggdrasil.
# Watches a candidates directory for <bot_id>.json candidate specs, evaluates on Dev first,
# and invokes held-out Eval promotion under flock so concurrent trainer agents never collide.

AGENT_ID="trainer_01"
ARCH_FILTER=""
STRATEGY_FILTER=""
ROOT_DIR="${HOME}/rtd-arenabench"
CANDIDATES_DIR=""
LEAGUE_DIR=""
THREADS="8"
MIN_LIFT="0.5"
POLL_SEC="15"
RUN_ONCE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --agent-id) AGENT_ID="$2"; shift 2 ;;
    --arch) ARCH_FILTER="$2"; shift 2 ;;
    --strategy) STRATEGY_FILTER="$2"; shift 2 ;;
    --root) ROOT_DIR="$2"; shift 2 ;;
    --candidates-dir) CANDIDATES_DIR="$2"; shift 2 ;;
    --league-dir) LEAGUE_DIR="$2"; shift 2 ;;
    --threads) THREADS="$2"; shift 2 ;;
    --min-lift) MIN_LIFT="$2"; shift 2 ;;
    --poll-sec) POLL_SEC="$2"; shift 2 ;;
    --once) RUN_ONCE=1; shift ;;
    -h|--help)
      echo "Usage: $0 --agent-id ID [--arch ARCH] [--strategy STRAT] [--root DIR] [--candidates-dir DIR] [--league-dir DIR] [--threads N] [--min-lift F] [--once]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

LEAGUE_DIR="${LEAGUE_DIR:-${ROOT_DIR}/league}"
CANDIDATES_DIR="${CANDIDATES_DIR:-${ROOT_DIR}/queue/${AGENT_ID}}"
PROCESSED_DIR="${CANDIDATES_DIR}/processed"
STATE_DIR="${ROOT_DIR}/state/${AGENT_ID}"
LOGS_DIR="${ROOT_DIR}/logs"
PID_FILE="${STATE_DIR}/trainer.pid"
STATUS_FILE="${STATE_DIR}/status.json"
LOG_FILE="${LOGS_DIR}/${AGENT_ID}.log"
FLOCK_FILE="${LEAGUE_DIR}/.eval-promote.flock"

export YMIR_ROOT="${YMIR_ROOT:-${ROOT_DIR}/repos/Ymir}"
export CULTLIB_ROOT="${CULTLIB_ROOT:-${ROOT_DIR}/repos/CultLib}"
export RTD_ASSETS_DIR="${RTD_ASSETS_DIR:-/srv/rtd-server/assets}"

BENCH_DLL="${ROOT_DIR}/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll"
if [[ ! -f "${BENCH_DLL}" ]]; then
  echo "[${AGENT_ID}] Missing ArenaBench binary at ${BENCH_DLL}. Run ygg-bootstrap.sh first." >&2
  exit 1
fi

mkdir -p "${CANDIDATES_DIR}" "${PROCESSED_DIR}" "${STATE_DIR}" "${LOGS_DIR}" "${LEAGUE_DIR}"
echo "$$" > "${PID_FILE}"

COMPLETED_DEV=0
COMPLETED_EVAL=0
CURRENT_CANDIDATE=""

write_status() {
  local state="$1"
  local now_utc
  now_utc="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  local tmp="${STATUS_FILE}.tmp.$$"
  cat > "${tmp}" <<EOF
{
  "agentId": "${AGENT_ID}",
  "pid": $$,
  "archFilter": "${ARCH_FILTER}",
  "strategyFilter": "${STRATEGY_FILTER}",
  "state": "${state}",
  "currentCandidate": "${CURRENT_CANDIDATE}",
  "completedDevRuns": ${COMPLETED_DEV},
  "completedEvalRuns": ${COMPLETED_EVAL},
  "threads": ${THREADS},
  "lastCheckpointUtc": "${now_utc}",
  "logFile": "${LOG_FILE}"
}
EOF
  mv -f "${tmp}" "${STATUS_FILE}"
}

log_msg() {
  local ts
  ts="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "[${ts}] [${AGENT_ID}] $*" | tee -a "${LOG_FILE}"
}

cleanup() {
  write_status "stopped"
}
trap cleanup EXIT INT TERM

write_status "idle"
log_msg "Trainer loop started (pid=$$, threads=${THREADS}, queue=${CANDIDATES_DIR}, league=${LEAGUE_DIR})"

while true; do
  shopt -s nullglob
  CANDIDATE_FILES=("${CANDIDATES_DIR}"/*.json)
  shopt -u nullglob

  if [[ ${#CANDIDATE_FILES[@]} -eq 0 ]]; then
    CURRENT_CANDIDATE=""
    write_status "idle"
    if [[ "${RUN_ONCE}" -eq 1 ]]; then
      log_msg "Queue empty and --once set; exiting."
      break
    fi
    sleep "${POLL_SEC}"
    continue
  fi

  for cand_file in "${CANDIDATE_FILES[@]}"; do
    base_name="$(basename "${cand_file}")"
    CURRENT_CANDIDATE="${base_name}"

    if [[ -n "${ARCH_FILTER}" ]] && ! grep -q "\"architectureId\"[[:space:]]*:[[:space:]]*\"${ARCH_FILTER}\"" "${cand_file}"; then
      log_msg "Skipping ${base_name} (does not match --arch ${ARCH_FILTER})."
      continue
    fi
    if [[ -n "${STRATEGY_FILTER}" ]] && ! grep -q "\"strategyId\"[[:space:]]*:[[:space:]]*\"${STRATEGY_FILTER}\"" "${cand_file}"; then
      log_msg "Skipping ${base_name} (does not match --strategy ${STRATEGY_FILTER})."
      continue
    fi

    write_status "dev_eval"
    log_msg "Running Dev evaluation for ${base_name}..."
    if dotnet "${BENCH_DLL}" eval-candidate \
      --candidate "${cand_file}" \
      --league-dir "${LEAGUE_DIR}" \
      --suite dev \
      --mirrors 2 \
      --threads "${THREADS}" >> "${LOG_FILE}" 2>&1; then
      COMPLETED_DEV=$((COMPLETED_DEV + 1))
      log_msg "Dev run finished for ${base_name} (completedDev=${COMPLETED_DEV}). Proceeding to held-out Eval gate under flock..."

      write_status "heldout_eval_promote"
      if flock -x "${FLOCK_FILE}" dotnet "${BENCH_DLL}" eval-candidate \
        --candidate "${cand_file}" \
        --league-dir "${LEAGUE_DIR}" \
        --suite eval \
        --promote \
        --min-lift "${MIN_LIFT}" \
        --mirrors 2 \
        --threads "${THREADS}" >> "${LOG_FILE}" 2>&1; then
        COMPLETED_EVAL=$((COMPLETED_EVAL + 1))
        log_msg "Eval promotion gate complete for ${base_name} (completedEval=${COMPLETED_EVAL})."
      else
        log_msg "ERROR: Eval promotion gate failed for ${base_name}."
      fi
    else
      log_msg "ERROR: Dev evaluation failed for ${base_name}."
    fi

    mv -f "${cand_file}" "${PROCESSED_DIR}/${base_name}"
    CURRENT_CANDIDATE=""
    write_status "idle"
  done

  if [[ "${RUN_ONCE}" -eq 1 ]]; then
    log_msg "--once pass finished; exiting."
    break
  fi
done
