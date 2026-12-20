import json
import os
import sys
from PIL import Image, ImageDraw, ImageFont


def build_sheet(dir_path: str, sheet_path: str) -> None:
    with open(os.path.join(dir_path, "telemetry.json"), "r", encoding="utf-8") as f:
        tel = json.load(f)

    frames = sorted(
        f for f in os.listdir(dir_path) if f.startswith("frame_") and f.endswith(".png")
    )
    if not frames:
        raise RuntimeError(f"No frame_*.png found in {dir_path}")

    n = len(frames)
    idxs = (
        [min(n - 1, int(round(i * (n - 1) / 15.0))) for i in range(16)]
        if n > 1
        else [0] * 16
    )

    tile_w, tile_h = 480, 270
    header_h = 46
    sheet = Image.new("RGB", (tile_w * 4, header_h + tile_h * 4), (16, 18, 22))
    draw = ImageDraw.Draw(sheet)
    try:
        font_title = ImageFont.truetype(r"C:\Windows\Fonts\arial.ttf", 18)
        font_lbl = ImageFont.truetype(r"C:\Windows\Fonts\arial.ttf", 15)
    except Exception:
        font_title = ImageFont.load_default()
        font_lbl = ImageFont.load_default()

    title = (
        f"{tel['Scenario']} | {tel['SlowMo']:.2f}x @ {tel['Fps']}fps | "
        f"muzzleErr={tel['MuzzleAnchorErrorPxMax']:.1f}px ({tel['MuzzleAnchorErrorMMax']:.2f}m) | "
        f"f0Diff={tel['Frame0DiffMaxDistM']:.2f}m (dt0Max={tel['ShaderDt0MaxJumpM']:.2f}m) | "
        f"lights={tel['PeakActiveFlashLights']}/{tel['FlashLightPoolSize']} | "
        f"gpu={tel['GpuMsMedian']:.1f}ms | nan={tel['NanPixelCount']}"
    )
    draw.text((12, 12), title, fill=(240, 240, 245), font=font_title)

    step_ms = float(tel["StepDt"]) * 1000.0
    for k, idx in enumerate(idxs):
        im = (
            Image.open(os.path.join(dir_path, frames[idx]))
            .convert("RGB")
            .resize((tile_w, tile_h), Image.Resampling.LANCZOS)
        )
        x = (k % 4) * tile_w
        y = header_h + (k // 4) * tile_h
        sheet.paste(im, (x, y))
        t_ms = idx * step_ms
        lbl = f"f={idx:03d}  t={t_ms:5.1f}ms"
        draw.rectangle([x + 6, y + 6, x + 162, y + 29], fill=(0, 0, 0))
        draw.text((x + 11, y + 9), lbl, fill=(255, 220, 90), font=font_lbl)

    sheet.save(sheet_path)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: make_contact_sheet.py <scenario_dir> <out_png>")
    build_sheet(sys.argv[1], sys.argv[2])
