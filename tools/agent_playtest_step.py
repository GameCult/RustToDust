#!/usr/bin/env python3
"""Drive one chunked pause-step-record-act cycle for `--agent-playtest`."""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
from pathlib import Path


def _next_step_index(session_dir: Path) -> int:
    highest = -1
    for p in session_dir.glob("state_*.json"):
        m = re.fullmatch(r"state_(\d{4})\.json", p.name)
        if m:
            highest = max(highest, int(m.group(1)))
    return max(1, highest + 1)


def _wait_json(path: Path, timeout_s: float) -> dict:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        if path.exists():
            try:
                return json.loads(path.read_text(encoding="utf-8"))
            except (OSError, json.JSONDecodeError):
                pass
        time.sleep(0.05)
    raise TimeoutError(f"Timed out after {timeout_s:.1f}s waiting for {path}")


def _write_json_atomic(path: Path, payload: dict) -> None:
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def main() -> int:
    ap = argparse.ArgumentParser(description="Send one command step to --agent-playtest.")
    ap.add_argument("--session-dir", required=True, help="Session directory passed to --agent-playtest")
    ap.add_argument("--step", type=int, default=None, help="Explicit 1-based step index (default: auto)")
    ap.add_argument("--cmd-json", default=None, help="Raw JSON command object")
    ap.add_argument("--cmd-file", default=None, help="Path to JSON command file")
    ap.add_argument("--duration", type=float, default=None, help="Simulated duration in seconds")
    ap.add_argument("--capture-fps", type=float, default=None, help="Capture FPS (default 10)")
    ap.add_argument("--throttle", type=float, default=None)
    ap.add_argument("--steer", type=float, default=None)
    ap.add_argument("--strafe", type=float, default=None)
    ap.add_argument("--ascend", type=float, default=None)
    ap.add_argument("--look-yaw-deg", type=float, default=None)
    ap.add_argument("--look-pitch-deg", type=float, default=None)
    ap.add_argument("--fire", action="store_true")
    ap.add_argument("--boost", action="store_true")
    ap.add_argument("--heal-quick", action="store_true")
    ap.add_argument("--heal-long", action="store_true")
    ap.add_argument("--swap-hull", default=None)
    ap.add_argument("--teleport", type=float, nargs="+", default=None, help="X Z or X Y Z")
    ap.add_argument("--move-to", type=float, nargs=2, default=None, metavar=("X", "Z"))
    ap.add_argument("--hover-alt", type=float, default=None)
    ap.add_argument("--quit", action="store_true")
    ap.add_argument("--timeout", type=float, default=60.0, help="Wait timeout in seconds")
    args = ap.parse_args()

    session_dir = Path(args.session_dir).resolve()
    session_dir.mkdir(parents=True, exist_ok=True)
    _wait_json(session_dir / "ready.json", args.timeout)

    if args.cmd_file:
        cmd = json.loads(Path(args.cmd_file).read_text(encoding="utf-8"))
    elif args.cmd_json:
        cmd = json.loads(args.cmd_json)
    else:
        cmd = {}

    overrides = {
        "duration_s": 0.0 if (args.quit and args.duration is None) else args.duration,
        "capture_fps": args.capture_fps,
        "throttle": args.throttle,
        "steer": args.steer,
        "strafe": args.strafe,
        "ascend": args.ascend,
        "look_yaw_deg": args.look_yaw_deg,
        "look_pitch_deg": args.look_pitch_deg,
        "swap_hull": args.swap_hull,
        "teleport": args.teleport,
        "move_to": args.move_to,
        "hover_alt": args.hover_alt,
    }
    for k, v in overrides.items():
        if v is not None:
            cmd[k] = v
    for flag in ("fire", "boost", "heal_quick", "heal_long", "quit"):
        if getattr(args, flag):
            cmd[flag] = True

    step = args.step if args.step is not None else _next_step_index(session_dir)
    cmd_path = session_dir / f"cmd_{step:04d}.json"
    state_path = session_dir / f"state_{step:04d}.json"
    _write_json_atomic(cmd_path, cmd)
    state = _wait_json(state_path, args.timeout)

    if state.get("clip_path"):
        print(f"CLIP: {state['clip_path']}")
    if state.get("last_frame_path"):
        print(f"FRAME: {state['last_frame_path']}")
    print(json.dumps(state, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
