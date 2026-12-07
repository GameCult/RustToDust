#!/usr/bin/env bash
set -euo pipefail

# Idempotent Yggdrasil bootstrap for headless multi-core ArenaBench league training.
# Usage: ./ygg-bootstrap.sh [--root ~/rtd-arenabench] [--branch nibu/rtd-cut12b1-arenabench] [--skip-probe]

ROOT_DIR="${HOME}/rtd-arenabench"
RTD_BRANCH="nibu/rtd-prototype"
ASSETS_DIR="/srv/rtd-server/assets"
SKIP_PROBE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --root) ROOT_DIR="$2"; shift 2 ;;
    --branch) RTD_BRANCH="$2"; shift 2 ;;
    --assets-dir) ASSETS_DIR="$2"; shift 2 ;;
    --skip-probe) SKIP_PROBE=1; shift ;;
    -h|--help)
      echo "Usage: $0 [--root DIR] [--branch BRANCH] [--assets-dir DIR] [--skip-probe]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

REPOS_DIR="${ROOT_DIR}/repos"
LEAGUE_DIR="${ROOT_DIR}/league"
LOGS_DIR="${ROOT_DIR}/logs"
FORGE_BASE="https://eureka.gamecult.org/forge/GameCult"

mkdir -p "${REPOS_DIR}" "${LEAGUE_DIR}" "${LOGS_DIR}"

clone_or_update() {
  local name="$1"
  local branch="${2:-}"
  local target="${REPOS_DIR}/${name}"
  if [[ ! -d "${target}/.git" ]]; then
    echo "[ygg-bootstrap] Cloning ${name} -> ${target}"
    git clone "${FORGE_BASE}/${name}.git" "${target}"
  else
    echo "[ygg-bootstrap] Updating ${name} in ${target}"
    git -C "${target}" fetch --prune origin
  fi

  if [[ -n "${branch}" ]]; then
    git -C "${target}" checkout "${branch}"
    git -C "${target}" pull --ff-only origin "${branch}"
  else
    git -C "${target}" pull --ff-only
  fi

  if [[ -f "${target}/.gitmodules" ]]; then
    echo "[ygg-bootstrap] Syncing submodules in ${name}..."
    git -C "${target}" submodule update --init --recursive
  fi
}

clone_or_update "CultLib"
clone_or_update "Ymir"
clone_or_update "RustToDust" "${RTD_BRANCH}"

export YMIR_ROOT="${REPOS_DIR}/Ymir"
export CULTLIB_ROOT="${REPOS_DIR}/CultLib"
export RTD_ASSETS_DIR="${ASSETS_DIR}"

BENCH_CSPROJ="${REPOS_DIR}/RustToDust/src/RustToDust.ArenaBench/RustToDust.ArenaBench.csproj"
echo "[ygg-bootstrap] Building RustToDust.ArenaBench (Release, linux-x64)..."
dotnet build "${BENCH_CSPROJ}" -c Release

BENCH_DLL="${REPOS_DIR}/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll"
if [[ ! -f "${LEAGUE_DIR}/champions.json" ]]; then
  echo "[ygg-bootstrap] Initializing league ledger at ${LEAGUE_DIR}..."
  dotnet "${BENCH_DLL}" league init --league-dir "${LEAGUE_DIR}"
else
  echo "[ygg-bootstrap] League already initialized at ${LEAGUE_DIR}; preserving champions.json."
fi

if [[ "${SKIP_PROBE}" -eq 0 ]]; then
  echo "[ygg-bootstrap] Running quick health probe (--suite quick --mirrors 1 --no-json)..."
  dotnet "${BENCH_DLL}" \
    --suite quick \
    --mirrors 1 \
    --threads "$(nproc)" \
    --bots v0_baseline,utility__kite_sniper,goap__flank_ambush,bt__zone_controller \
    --no-json
fi

echo "[ygg-bootstrap] Bootstrap complete. League dir: ${LEAGUE_DIR}"
