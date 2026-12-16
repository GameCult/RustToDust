#!/usr/bin/env python3
"""
Generate client/boot_splash.png (1920x1080 RGBA) matching SplashScreen.cs.

Usage:
    python3 tools/build_boot_splash.py
"""

from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

W, H = 1920, 1080
SS = 2
SW, SH = W * SS, H * SS

BG = (9, 10, 13, 255)             # #090a0d gunmetal
STEEL_DIM = (35, 42, 54, 255)     # #232a36
STEEL_MID = (56, 67, 84, 255)     # #384354
STEEL_BRIGHT = (200, 208, 220, 255)
TEXT_MAIN = (238, 242, 247, 255)  # #eef2f7
TEXT_MUTED = (141, 152, 168, 255) # #8d98a8
TEXT_DIM = (95, 106, 122, 255)
AMBER = (235, 127, 36, 255)       # #eb7f24
AMBER_HOT = (255, 196, 112, 255)


def draw_tracked_centered_text(
    draw: ImageDraw.ImageDraw,
    text: str,
    cx: float,
    cy: float,
    font: ImageFont.FreeTypeFont,
    fill: tuple[int, int, int, int],
    tracking: float,
) -> float:
    widths = [draw.textlength(ch, font=font) for ch in text]
    total_w = sum(widths) + tracking * max(0, len(text) - 1)
    x = cx - total_w * 0.5
    bbox = draw.textbbox((0, 0), text, font=font)
    y = cy - (bbox[1] + bbox[3]) * 0.5
    for i, ch in enumerate(text):
        draw.text((x, y), ch, font=font, fill=fill)
        x += widths[i] + tracking
    return total_w


def main() -> None:
    repo_root = Path(__file__).resolve().parent.parent
    font_path = repo_root / "assets" / "fonts" / "Krypton.ttf"
    out_path = repo_root / "client" / "boot_splash.png"
    if not font_path.is_file():
        raise FileNotFoundError(f"Missing font: {font_path}")

    img = Image.new("RGBA", (SW, SH), BG)
    draw = ImageDraw.Draw(img, "RGBA")

    cx = SW * 0.5
    crest_cy = SH * 0.38

    # Subtle outer corner L-brackets matching industrial HUD framing
    pad_x = 96 * SS
    pad_y = 72 * SS
    arm = 36 * SS
    bw = 3 * SS
    for sx, sy, dx, dy in (
        (pad_x, pad_y, 1, 1),
        (SW - pad_x, pad_y, -1, 1),
        (SW - pad_x, SH - pad_y, -1, -1),
        (pad_x, SH - pad_y, 1, -1),
    ):
        draw.line([(sx, sy), (sx + dx * arm, sy)], fill=STEEL_DIM, width=bw)
        draw.line([(sx, sy), (sx, sy + dy * arm)], fill=STEEL_DIM, width=bw)

    # Concentric orbital reticle rings
    r_outer = 104 * SS
    r_inner = 78 * SS
    draw.ellipse(
        [cx - r_outer, crest_cy - r_outer, cx + r_outer, crest_cy + r_outer],
        outline=STEEL_DIM,
        width=2 * SS,
    )
    draw.ellipse(
        [cx - r_inner, crest_cy - r_inner, cx + r_inner, crest_cy + r_inner],
        outline=STEEL_MID,
        width=2 * SS,
    )
    # Orbital arc accents
    arc_box = [cx - r_outer, crest_cy - r_outer, cx + r_outer, crest_cy + r_outer]
    draw.arc(arc_box, start=-145, end=-35, fill=AMBER, width=4 * SS)
    draw.arc(arc_box, start=35, end=145, fill=STEEL_MID, width=3 * SS)

    # Cardinal reticle ticks
    for angle_deg, tick_col in ((0, STEEL_MID), (90, AMBER), (180, STEEL_MID), (270, AMBER)):
        if angle_deg in (0, 180):
            s = 1 if angle_deg == 0 else -1
            draw.line(
                [(cx + s * (r_outer + 8 * SS), crest_cy), (cx + s * (r_outer + 26 * SS), crest_cy)],
                fill=tick_col,
                width=2 * SS,
            )
        else:
            s = 1 if angle_deg == 90 else -1
            draw.line(
                [(cx, crest_cy + s * (r_outer + 8 * SS)), (cx, crest_cy + s * (r_outer + 22 * SS))],
                fill=tick_col,
                width=2 * SS,
            )

    # Geometric orbital drop-pod hull silhouette + reentry bow-wave chevron
    pod_poly = [
        (cx, crest_cy - 52 * SS),
        (cx + 30 * SS, crest_cy - 18 * SS),
        (cx + 38 * SS, crest_cy + 16 * SS),
        (cx, crest_cy + 34 * SS),
        (cx - 38 * SS, crest_cy + 16 * SS),
        (cx - 30 * SS, crest_cy - 18 * SS),
    ]
    draw.polygon(pod_poly, fill=(24, 29, 38, 255), outline=STEEL_BRIGHT, width=3 * SS)
    # Inner dorsal spine & petal seam lines
    draw.line([(cx, crest_cy - 44 * SS), (cx, crest_cy + 26 * SS)], fill=STEEL_MID, width=2 * SS)
    draw.line([(cx - 26 * SS, crest_cy - 12 * SS), (cx + 26 * SS, crest_cy - 12 * SS)], fill=STEEL_MID, width=2 * SS)

    # Detached bow-shock plasma chevron below heatshield
    shock_outer = [
        (cx - 56 * SS, crest_cy + 16 * SS),
        (cx, crest_cy + 56 * SS),
        (cx + 56 * SS, crest_cy + 16 * SS),
    ]
    draw.line(shock_outer, fill=AMBER, width=5 * SS, joint="curve")
    shock_core = [
        (cx - 36 * SS, crest_cy + 22 * SS),
        (cx, crest_cy + 46 * SS),
        (cx + 36 * SS, crest_cy + 22 * SS),
    ]
    draw.line(shock_core, fill=AMBER_HOT, width=3 * SS, joint="curve")

    # Krypton.ttf title + subtitle
    title_font = ImageFont.truetype(str(font_path), 66 * SS)
    sub_font = ImageFont.truetype(str(font_path), 18 * SS)
    boot_font = ImageFont.truetype(str(font_path), 13 * SS)

    title_y = SH * 0.57
    title_w = draw_tracked_centered_text(draw, "RUST TO DUST", cx, title_y, title_font, TEXT_MAIN, tracking=10 * SS)

    rule_y = title_y + 44 * SS
    rule_half = max(180 * SS, title_w * 0.42)
    draw.line([(cx - rule_half, rule_y), (cx + rule_half, rule_y)], fill=STEEL_DIM, width=2 * SS)
    draw.line([(cx - 42 * SS, rule_y), (cx + 42 * SS, rule_y)], fill=AMBER, width=3 * SS)

    draw_tracked_centered_text(
        draw,
        "IMPERIAL ORBITAL ARENA",
        cx,
        rule_y + 28 * SS,
        sub_font,
        TEXT_MUTED,
        tracking=6 * SS,
    )

    draw_tracked_centered_text(
        draw,
        "INITIALIZING TELEMETRY",
        cx,
        SH * 0.80,
        boot_font,
        TEXT_DIM,
        tracking=4 * SS,
    )

    out_img = img.resize((W, H), Image.Resampling.LANCZOS)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_img.save(out_path, format="PNG")
    print(f"Wrote {out_path} ({out_img.size[0]}x{out_img.size[1]}, {out_img.mode})")


if __name__ == "__main__":
    main()
