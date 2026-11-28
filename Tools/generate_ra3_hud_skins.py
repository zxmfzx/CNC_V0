"""
Parametric 2x HiDPI 3-Faction Red Alert 3 Tactical HUD Skin Generator for CNC_V0.
Generates pixel-exact M1/M2/M3/M4 plates, 9-slice buttons, card frames, instrument frames,
and optically centered transparent icons matching CncHudController.cs coordinates to 0.0px,
while importing authentic high-res RA3 logos, MCV deploy/pack icons, and Z/X/C tool cursors.

Usage:
    python Tools/generate_ra3_hud_skins.py
"""

from __future__ import annotations

import math
import os
import shutil
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Dict, List, Optional, Tuple

import numpy as np
from PIL import Image, ImageChops, ImageDraw, ImageFilter

REPO_ROOT = Path(__file__).resolve().parent.parent
UI_ROOT = REPO_ROOT / "ContentPacks" / "00_base" / "ui"
RA3_HUD_SRC = Path(r"D:\Project\RA_StartAnew\RA_StartAnew\Assets\Resources\RA3_UI\HUD")
RA3_CUR_SRC = Path(r"D:\Project\RA_StartAnew\RA_StartAnew\Assets\Resources\RA3_UI\Cursors")
PREVIEW_DIR = Path(r"C:\Users\zhaoxinmeng\.gemini\antigravity\brain\2f36f227-52f1-4fa9-a300-a94e3001c9c4\scratch\hud_previews")


@dataclass(frozen=True)
class FactionPalette:
    key: str
    folder: str
    # Main armor plate tones (RGB)
    plate_base: Tuple[int, int, int]
    plate_hi: Tuple[int, int, int]
    plate_lo: Tuple[int, int, int]
    plate_bevel_light: Tuple[int, int, int]
    plate_bevel_dark: Tuple[int, int, int]
    trim_metal: Tuple[int, int, int]
    trim_accent: Tuple[int, int, int]
    # Recessed cavity tones
    cavity_bg: Tuple[int, int, int]
    cavity_lip: Tuple[int, int, int]
    # Button 4-state tones
    btn_norm_bg: Tuple[int, int, int]
    btn_norm_rim: Tuple[int, int, int]
    btn_avail_bg: Tuple[int, int, int]
    btn_avail_rim: Tuple[int, int, int]
    btn_hover_bg: Tuple[int, int, int]
    btn_hover_rim: Tuple[int, int, int]
    btn_act_bg: Tuple[int, int, int]
    btn_act_rim: Tuple[int, int, int]
    # Card frames
    card_norm_rim: Tuple[int, int, int]
    card_hover_rim: Tuple[int, int, int]
    card_sel_rim: Tuple[int, int, int]
    # Icon colors (normal & active/glow)
    icon_norm: Tuple[int, int, int]
    icon_on: Tuple[int, int, int]
    icon_glow: Tuple[int, int, int]
    # Power bolt & accent
    bolt_color: Tuple[int, int, int]
    # Style flags
    texture_style: str  # "brushed_steel", "riveted_iron", "porcelain_brass"
    empty_slot_style: str  # "perf_mesh", "iron_slats", "lacquer_louvers"
    hazard_stripes: bool
    rivet_style: str  # "hex", "slotted", "brass_pin"
    # Official RA3 reusable files
    logo_src: str
    skill_deploy_src: str
    skill_pack_src: str
    cursor_sell_src: str


PALETTES: Dict[str, FactionPalette] = {
    "allied": FactionPalette(
        key="allied",
        folder="allied_skin",
        plate_base=(46, 66, 86),
        plate_hi=(86, 114, 142),
        plate_lo=(24, 36, 48),
        plate_bevel_light=(154, 192, 224),
        plate_bevel_dark=(12, 20, 28),
        trim_metal=(112, 142, 170),
        trim_accent=(56, 174, 248),
        cavity_bg=(11, 16, 22),
        cavity_lip=(68, 96, 124),
        btn_norm_bg=(26, 36, 48),
        btn_norm_rim=(84, 110, 136),
        btn_avail_bg=(32, 50, 70),
        btn_avail_rim=(116, 158, 198),
        btn_hover_bg=(44, 86, 132),
        btn_hover_rim=(120, 212, 255),
        btn_act_bg=(46, 132, 212),
        btn_act_rim=(182, 238, 255),
        card_norm_rim=(106, 140, 174),
        card_hover_rim=(96, 206, 255),
        card_sel_rim=(255, 224, 112),
        icon_norm=(168, 218, 252),
        icon_on=(242, 252, 255),
        icon_glow=(72, 198, 255),
        bolt_color=(64, 198, 255),
        texture_style="brushed_steel",
        empty_slot_style="perf_mesh",
        hazard_stripes=False,
        rivet_style="hex",
        logo_src="allied_logo.png",
        skill_deploy_src="ability_unpack_mcv.png",
        skill_pack_src="ability_pack_mcv.png",
        cursor_sell_src="RA3SellAllies.png",
    ),
    "soviet": FactionPalette(
        key="soviet",
        folder="soviet_skin",
        plate_base=(66, 72, 54),
        plate_hi=(104, 110, 84),
        plate_lo=(36, 40, 30),
        plate_bevel_light=(154, 158, 126),
        plate_bevel_dark=(18, 20, 15),
        trim_metal=(118, 110, 88),
        trim_accent=(224, 52, 40),
        cavity_bg=(16, 14, 12),
        cavity_lip=(92, 86, 66),
        btn_norm_bg=(34, 32, 28),
        btn_norm_rim=(106, 98, 78),
        btn_avail_bg=(56, 36, 30),
        btn_avail_rim=(156, 98, 76),
        btn_hover_bg=(118, 36, 28),
        btn_hover_rim=(255, 134, 96),
        btn_act_bg=(196, 48, 32),
        btn_act_rim=(255, 216, 102),
        card_norm_rim=(128, 118, 92),
        card_hover_rim=(255, 108, 78),
        card_sel_rim=(255, 210, 74),
        icon_norm=(246, 174, 142),
        icon_on=(255, 240, 190),
        icon_glow=(255, 92, 54),
        bolt_color=(255, 208, 56),
        texture_style="riveted_iron",
        empty_slot_style="iron_slats",
        hazard_stripes=True,
        rivet_style="slotted",
        logo_src="soviet_logo.png",
        skill_deploy_src="ability_unpack_mcv.png",
        skill_pack_src="ability_pack_mcv.png",
        cursor_sell_src="RA3SellSoviets.png",
    ),
    "empire": FactionPalette(
        key="empire",
        folder="empire_skin",
        plate_base=(206, 198, 182),
        plate_hi=(238, 232, 220),
        plate_lo=(156, 146, 128),
        plate_bevel_light=(252, 248, 238),
        plate_bevel_dark=(82, 72, 58),
        trim_metal=(192, 156, 86),
        trim_accent=(218, 52, 42),
        cavity_bg=(18, 20, 24),
        cavity_lip=(146, 134, 114),
        btn_norm_bg=(36, 38, 44),
        btn_norm_rim=(110, 102, 88),
        btn_avail_bg=(48, 46, 42),
        btn_avail_rim=(148, 128, 88),
        btn_hover_bg=(158, 98, 32),
        btn_hover_rim=(255, 226, 126),
        btn_act_bg=(218, 138, 34),
        btn_act_rim=(255, 242, 164),
        card_norm_rim=(196, 184, 158),
        card_hover_rim=(255, 212, 102),
        card_sel_rim=(255, 232, 128),
        icon_norm=(246, 226, 178),
        icon_on=(255, 250, 224),
        icon_glow=(255, 192, 68),
        bolt_color=(232, 58, 44),
        texture_style="porcelain_brass",
        empty_slot_style="lacquer_louvers",
        hazard_stripes=False,
        rivet_style="brass_pin",
        logo_src="empire_logo.png",
        skill_deploy_src="ability_japan_unpack.png",
        skill_pack_src="ability_japan_pack.png",
        cursor_sell_src="RA3SellJapanese.png",
    ),
}


# ---------------------------------------------------------------------------
# Procedural High-Craft Metallic / Porcelain Surface Textures (NumPy)
# ---------------------------------------------------------------------------

def _hash_noise_2d(w: int, h: int, scale: float, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    gw = max(2, int(w / scale) + 2)
    gh = max(2, int(h / scale) + 2)
    grid = rng.random((gh, gw), dtype=np.float32)
    img = Image.fromarray((grid * 255).astype(np.uint8), mode="L").resize((w, h), Image.Resampling.BICUBIC)
    return np.asarray(img, dtype=np.float32) / 255.0


def make_surface_texture(w: int, h: int, pal: FactionPalette, seed: int = 101) -> Image.Image:
    yy = np.linspace(0.0, 1.0, h, dtype=np.float32)[:, None]
    xx = np.linspace(0.0, 1.0, w, dtype=np.float32)[None, :]

    # Directional studio top-left sheen
    grad = np.clip(1.0 - (xx * 0.42 + yy * 0.58), 0.0, 1.0)
    base = np.array(pal.plate_base, dtype=np.float32)
    hi = np.array(pal.plate_hi, dtype=np.float32)
    lo = np.array(pal.plate_lo, dtype=np.float32)

    col = lo[None, None, :] * (1.0 - grad[:, :, None]) + hi[None, None, :] * (grad[:, :, None] * 0.65) + base[None, None, :] * 0.35
    # Normalize blend smoothly around base
    col = base[None, None, :] + (hi - base)[None, None, :] * ((grad - 0.5) * 0.72)[:, :, None]

    n_macro = _hash_noise_2d(w, h, 38.0, seed)
    n_mid = _hash_noise_2d(w, h, 14.0, seed + 17)
    n_fine = _hash_noise_2d(w, h, 4.0, seed + 43)

    if pal.texture_style == "brushed_steel":
        # Fine diagonal brushed grain characteristic of RA3 Allied HUD
        streak_grid = np.random.default_rng(seed + 99).random((max(4, h // 2), max(4, w // 24)), dtype=np.float32)
        streak = np.asarray(Image.fromarray((streak_grid * 255).astype(np.uint8)).resize((w, h), Image.Resampling.BILINEAR), dtype=np.float32) / 255.0
        mod = (streak - 0.5) * 18.0 + (n_macro - 0.5) * 14.0 + (n_fine - 0.5) * 6.0
        col += mod[:, :, None]
        # Subtle cyan-steel micro-tint in upper sheen
        col[:, :, 2] += (grad - 0.5) * 8.0
    elif pal.texture_style == "riveted_iron":
        # Heavy weathered Soviet cast-iron & olive enamel wear + rust patina
        patina = (n_macro - 0.5) * 26.0 + (n_mid - 0.5) * 16.0 + (n_fine - 0.5) * 10.0
        col += patina[:, :, None]
        rust_mask = np.clip((n_mid * 0.6 + n_fine * 0.4 - 0.58) * 3.0, 0.0, 1.0)
        rust_col = np.array([112.0, 62.0, 32.0], dtype=np.float32)
        col = col * (1.0 - rust_mask[:, :, None] * 0.32) + rust_col[None, None, :] * (rust_mask[:, :, None] * 0.32)
    else:
        # Refined Empire warm porcelain ceramic with subtle cloudy alabaster grain
        cloud = (n_macro - 0.5) * 16.0 + (n_mid - 0.5) * 9.0 + (n_fine - 0.5) * 4.0
        col += cloud[:, :, None]

    arr = np.clip(col, 0, 255).astype(np.uint8)
    alpha = np.full((h, w, 1), 255, dtype=np.uint8)
    return Image.fromarray(np.concatenate([arr, alpha], axis=2), mode="RGBA")


def add_drop_shadow(img: Image.Image, offset: Tuple[int, int] = (-4, 6), blur: float = 8.0, opacity: float = 0.58) -> Image.Image:
    alpha = img.split()[3]
    shad = Image.new("RGBA", img.size, (0, 0, 0, 0))
    black = Image.new("RGBA", img.size, (4, 6, 10, int(255 * opacity)))
    shifted_alpha = ImageChops.offset(alpha, offset[0], offset[1])
    # Clear wrap-around edges from ImageChops.offset
    draw_a = ImageDraw.Draw(shifted_alpha)
    if offset[0] < 0:
        draw_a.rectangle([img.width + offset[0], 0, img.width, img.height], fill=0)
    elif offset[0] > 0:
        draw_a.rectangle([0, 0, offset[0], img.height], fill=0)
    if offset[1] < 0:
        draw_a.rectangle([0, img.height + offset[1], img.width, img.height], fill=0)
    elif offset[1] > 0:
        draw_a.rectangle([0, 0, img.width, offset[1]], fill=0)
    blurred_alpha = shifted_alpha.filter(ImageFilter.GaussianBlur(blur))
    shad.paste(black, (0, 0), blurred_alpha)
    return Image.alpha_composite(shad, img)


def apply_bevel_to_mask(surface: Image.Image, mask: Image.Image, pal: FactionPalette, bevel_px: int = 5, outline_px: int = 2) -> Image.Image:
    """Apply crisp 3D studio bevel + dark outer hairline strictly inside an arbitrary silhouette mask."""
    m_arr = np.asarray(mask, dtype=np.float32) / 255.0
    # Compute smooth distance-like gradient via blurred mask derivatives
    blur_m = np.asarray(mask.filter(ImageFilter.GaussianBlur(bevel_px * 0.65)), dtype=np.float32) / 255.0
    gy, gx = np.gradient(blur_m)
    # Light from top-left (-0.7, -0.7)
    shade = np.clip(-(gx * 0.72 + gy * 0.72) * 3.8, -1.0, 1.0)
    edge_band = np.clip((1.0 - np.clip(blur_m * 1.15, 0.0, 1.0)) * 2.2, 0.0, 1.0) * m_arr

    s_arr = np.asarray(surface, dtype=np.float32).copy()
    bl = np.array(pal.plate_bevel_light, dtype=np.float32)
    bd = np.array(pal.plate_bevel_dark, dtype=np.float32)

    hi_w = np.clip(shade, 0.0, 1.0) * edge_band * 0.85
    lo_w = np.clip(-shade, 0.0, 1.0) * edge_band * 0.85

    s_arr[:, :, :3] = s_arr[:, :, :3] * (1.0 - hi_w[:, :, None]) + bl[None, None, :] * hi_w[:, :, None]
    s_arr[:, :, :3] = s_arr[:, :, :3] * (1.0 - lo_w[:, :, None]) + bd[None, None, :] * lo_w[:, :, None]

    # Crisp dark silhouette hairline around perimeter
    eroded = mask.filter(ImageFilter.MinFilter(outline_px * 2 + 1))
    rim_arr = np.clip((m_arr - np.asarray(eroded, dtype=np.float32) / 255.0), 0.0, 1.0)
    s_arr[:, :, :3] = s_arr[:, :, :3] * (1.0 - rim_arr[:, :, None] * 0.82) + bd[None, None, :] * (rim_arr[:, :, None] * 0.82)
    s_arr[:, :, 3] = np.asarray(mask, dtype=np.float32)
    return Image.fromarray(np.clip(s_arr, 0, 255).astype(np.uint8), mode="RGBA")


def draw_recessed_cavity(
    img: Image.Image,
    x: int,
    y: int,
    w: int,
    h: int,
    pal: FactionPalette,
    radius: int = 8,
    fill_override: Optional[Tuple[int, int, int, int]] = None,
) -> None:
    """Carve a crisp 3D recessed dark instrument well with metallic lip bevel & inner drop shadow."""
    draw = ImageDraw.Draw(img)
    x0, y0, x1, y1 = x, y, x + w - 1, y + h - 1
    lip_hi = pal.plate_bevel_light + (235,)
    lip_lo = pal.plate_bevel_dark + (245,)
    cav_col = fill_override if fill_override is not None else (pal.cavity_bg + (255,))

    # Outer recessed bevel (dark top-left, bright bottom-right -> looks inset!)
    draw.rounded_rectangle([x0 - 3, y0 - 3, x1 + 3, y1 + 3], radius=radius + 2, outline=lip_lo, width=2)
    draw.rounded_rectangle([x0 - 2, y0 - 2, x1 + 2, y1 + 2], radius=radius + 1, outline=pal.cavity_lip + (210,), width=2)
    # Bottom-right catch highlight
    draw.line([(x0 + radius, y1 + 3), (x1 - radius, y1 + 3)], fill=lip_hi, width=2)
    draw.line([(x1 + 3, y0 + radius), (x1 + 3, y1 - radius)], fill=lip_hi, width=2)
    # Dark well interior
    draw.rounded_rectangle([x0, y0, x1, y1], radius=radius, fill=cav_col)
    # Subtle top-inner shadow bar
    draw.rounded_rectangle([x0 + 1, y0 + 1, x1 - 1, y1 - 1], radius=max(1, radius - 1), outline=(4, 5, 7, 220), width=2)


def draw_rivet(draw: ImageDraw.ImageDraw, cx: int, cy: int, pal: FactionPalette, r: int = 5) -> None:
    if pal.rivet_style == "slotted":
        # Heavy Soviet slotted screw head
        draw.ellipse([cx - r - 1, cy - r - 1, cx + r + 1, cy + r + 1], fill=pal.plate_bevel_dark + (255,))
        draw.ellipse([cx - r, cy - r, cx + r, cy + r], fill=pal.trim_metal + (255,), outline=pal.plate_bevel_light + (200,), width=1)
        draw.line([(cx - r + 2, cy - r + 2), (cx + r - 2, cy + r - 2)], fill=(20, 22, 18, 255), width=2)
    elif pal.rivet_style == "hex":
        # Precision Allied hex bolt
        pts = [(cx + r * math.cos(math.radians(60 * i + 30)), cy + r * math.sin(math.radians(60 * i + 30))) for i in range(6)]
        draw.polygon(pts, fill=pal.trim_metal + (255,), outline=pal.plate_bevel_dark + (255,))
        draw.ellipse([cx - 2, cy - 2, cx + 2, cy + 2], fill=pal.plate_bevel_light + (220,))
    else:
        # Refined Empire small brass pin
        rr = max(3, r - 1)
        draw.ellipse([cx - rr - 1, cy - rr - 1, cx + rr + 1, cy + rr + 1], fill=pal.plate_bevel_dark + (220,))
        draw.ellipse([cx - rr, cy - rr, cx + rr, cy + rr], fill=pal.trim_metal + (255,))
        draw.ellipse([cx - rr + 1, cy - rr + 1, cx, cy], fill=(255, 244, 198, 220))


def draw_hazard_stripe_strip(img: Image.Image, x0: int, y0: int, x1: int, y1: int, stripe_w: int = 12) -> None:
    """Soviet yellow-black industrial caution stripe strip."""
    w, h = max(1, x1 - x0), max(1, y1 - y0)
    strip = Image.new("RGBA", (w, h), (22, 22, 18, 255))
    d = ImageDraw.Draw(strip)
    for sx in range(-h, w + h, stripe_w * 2):
        d.polygon([(sx, h), (sx + stripe_w, h), (sx + stripe_w + h, 0), (sx + h, 0)], fill=(198, 152, 34, 245))
    d.rectangle([0, 0, w - 1, h - 1], outline=(16, 18, 14, 255), width=1)
    img.alpha_composite(strip, (x0, y0))


def draw_lightning_bolt(draw: ImageDraw.ImageDraw, cx: int, cy: int, color: Tuple[int, int, int], scale: float = 1.0) -> None:
    pts = [
        (cx + 3 * scale, cy - 11 * scale),
        (cx - 5 * scale, cy + 1 * scale),
        (cx + 0.5 * scale, cy + 1 * scale),
        (cx - 3 * scale, cy + 11 * scale),
        (cx + 6 * scale, cy - 1.5 * scale),
        (cx + 0.5 * scale, cy - 1.5 * scale),
    ]
    shadow = [(px + 1.5, py + 1.5) for px, py in pts]
    draw.polygon(shadow, fill=(0, 0, 0, 190))
    draw.polygon(pts, fill=color + (255,))


# ---------------------------------------------------------------------------
# Module Plates (Exact 2x HiDPI Match to CncHudController.cs)
# ---------------------------------------------------------------------------

def build_m1_plate(pal: FactionPalette) -> Image.Image:
    # Logical: 316 x 362 (ShowTopToolBar=false, topShift=30), BleedLeft=36, BleedBottom=16 -> 352x378 -> 2x = 704x756
    W, H = 704, 756
    bx = 72  # 36 * 2
    mask = Image.new("L", (W, H), 0)
    md = ImageDraw.Draw(mask)
    # Main silhouette: upper (72..704, 0..616) + lower tab skirt (72..704, 616..724) with crisp tactical left step bevel
    poly = [
        (bx + 10, 0),
        (W - 1, 0),
        (W - 1, 724),
        (bx + 14, 724),
        (bx, 710),
        (bx, 620),
        (bx - 16, 604),
        (bx - 16, 128),
        (bx - 28, 114),
        (bx - 28, 12),
        (bx - 16, 0),
    ]
    md.polygon(poly, fill=255)

    surf = make_surface_texture(W, H, pal, seed=11)
    plate = apply_bevel_to_mask(surf, mask, pal, bevel_px=6, outline_px=2)
    draw = ImageDraw.Draw(plate)

    # Decorative left armor ridge / vent detail in the overhang flange (strictly outside power bar)
    for vy in (22, 42, 62):
        draw.polygon([(bx - 22, vy), (bx - 10, vy + 10), (bx - 10, vy + 18), (bx - 22, vy + 8)], fill=pal.cavity_bg + (220,))
    if pal.texture_style == "porcelain_brass":
        # Subtle brass seam accent on left flange
        draw.line([(bx - 10, 136), (bx - 10, 594)], fill=pal.trim_metal + (210,), width=3)
    elif pal.texture_style == "brushed_steel":
        draw.line([(bx - 10, 136), (bx - 10, 594)], fill=pal.trim_accent + (180,), width=3)
    else:
        draw_hazard_stripe_strip(plate, bx - 12, 160, bx - 2, 260, stripe_w=8)
        draw_hazard_stripe_strip(plate, bx - 12, 450, bx - 2, 550, stripe_w=8)

    # Subtle horizontal architectural seam separating upper radar module from lower tab band (y = 308 -> 616)
    draw.line([(bx + 4, 614), (W - 4, 614)], fill=pal.plate_bevel_dark + (210,), width=3)
    draw.line([(bx + 4, 617), (W - 4, 617)], fill=pal.plate_bevel_light + (140,), width=2)

    # EXACT CncHudController.cs cavities (2x):
    # 1. Power tube: left=8, top=10, w=20, h=272 -> px=(88, 20, 40, 544)
    draw_recessed_cavity(plate, bx + 16, 20, 40, 544, pal, radius=10)
    draw_lightning_bolt(draw, bx + 36, 590, pal.bolt_color, scale=1.15)

    # 2. Radar square: left=36, top=10, w=272, h=272 -> px=(144, 20, 544, 544)
    draw_recessed_cavity(plate, bx + 72, 20, 544, 544, pal, radius=6)

    # 3. Funds well: left=64, top=285, w=244, h=22 -> px=(200, 570, 488, 44)
    draw_recessed_cavity(plate, bx + 128, 570, 488, 44, pal, radius=6)

    # 4. Collapse button: left=8, top=312, w=48, h=46 -> px=(88, 624, 96, 92)
    draw_recessed_cavity(plate, bx + 16, 624, 96, 92, pal, radius=8)

    # 5. 4 Production tabs: left=64+i*62, top=312, w=58, h=46 -> px=(200+i*124, 624, 116, 92)
    for i in range(4):
        draw_recessed_cavity(plate, bx + 128 + i * 124, 624, 116, 92, pal, radius=8)

    # Rivets / bolts placed strictly on solid frame joints (zero overlap with any cavity!)
    for rx, ry in [(bx + 14, 588), (bx + 62, 588), (bx + 114, 588), (W - 14, 588), (bx + 190, 620), (W - 14, 714)]:
        draw_rivet(draw, rx, ry, pal, r=4)

    return add_drop_shadow(plate, offset=(-10, 8), blur=10.0, opacity=0.52)


def build_m2_plate(pal: FactionPalette) -> Image.Image:
    # Logical: 260 x 348, BleedLeft=36, BleedVert=12 -> 296x372 -> 2x = 592x744
    W, H = 592, 744
    bx, by = 72, 24  # 36*2, 12*2
    mask = Image.new("L", (W, H), 0)
    md = ImageDraw.Draw(mask)
    # Clean bottom-left chamfer matching M1 & M3; flat top so it tucks cleanly under M1's lip!
    poly = [
        (bx, by),
        (W - 1, by),
        (W - 1, H - by),
        (bx + 12, H - by),
        (bx, H - by - 12),
    ]
    md.polygon(poly, fill=255)

    surf = make_surface_texture(W, H, pal, seed=23)
    plate = apply_bevel_to_mask(surf, mask, pal, bevel_px=5, outline_px=2)
    draw = ImageDraw.Draw(plate)

    # Exact 3 vertical card-column wells (CardPadY=6 -> 12px; x=8,91,174 w=78 -> bx+16, bx+182, bx+348, w=156)
    col_xs = [bx + 16, bx + 182, bx + 348]
    well_top = by + 12
    well_h = (H - 2 * by) - 24
    for cx in col_xs:
        draw_recessed_cavity(plate, cx, well_top, 156, well_h, pal, radius=6)

    if pal.hazard_stripes:
        draw_hazard_stripe_strip(plate, bx + 20, H - by - 10, W - 20, H - by - 2, stripe_w=10)

    for rx in (bx + 14, bx + 178, bx + 344, W - 14):
        draw_rivet(draw, rx, H - by - 6, pal, r=4)

    return add_drop_shadow(plate, offset=(-10, 4), blur=9.0, opacity=0.48)


def build_m3_plate(pal: FactionPalette) -> Image.Image:
    # Logical: 260 x 236, BleedLeft=36, BleedTop=16 -> 296x252 -> 2x = 592x504
    W, H = 592, 504
    bx, by = 72, 32  # 36*2, 16*2
    # Extend top & left armor lip slightly into bleed canvas so the title bar & top-left chamfer have a generous, uniform 8px frame border!
    plate_l = bx - 8
    plate_t = by - 12
    mask = Image.new("L", (W, H), 0)
    md = ImageDraw.Draw(mask)
    poly = [
        (plate_l + 12, plate_t),
        (W - 1, plate_t),
        (W - 1, H - 1),
        (plate_l, H - 1),
        (plate_l, plate_t + 12),
    ]
    md.polygon(poly, fill=255)

    surf = make_surface_texture(W, H, pal, seed=37)
    plate = apply_bevel_to_mask(surf, mask, pal, bevel_px=5, outline_px=2)
    draw = ImageDraw.Draw(plate)

    # EXACT CncHudController.cs M3 cavities (2x):
    # 1. Title + HP bar: x=8, y=6, w=244, h=22
    draw_recessed_cavity(plate, bx + 16, by + 12, 488, 44, pal, radius=5)
    # 2. Upper-left count slot: x=8, y=34, w=78, h=60
    draw_recessed_cavity(plate, bx + 16, by + 68, 156, 120, pal, radius=6)
    # 3. Lower-left ability slot: x=8, y=98, w=78, h=76
    draw_recessed_cavity(plate, bx + 16, by + 196, 156, 152, pal, radius=6)
    # 4. Right big portrait: x=91, y=34, w=161, h=140
    draw_recessed_cavity(plate, bx + 182, by + 68, 322, 280, pal, radius=6)
    # 5. Bottom 3 ext slots: x=8+i*83, y=180, w=78, h=50
    for i in range(3):
        draw_recessed_cavity(plate, bx + 16 + i * 166, by + 360, 156, 100, pal, radius=6)

    if pal.hazard_stripes:
        draw_hazard_stripe_strip(plate, plate_l + 18, plate_t + 3, plate_l + 150, plate_t + 9, stripe_w=8)

    for rx, ry in [(plate_l + 8, plate_t + 14), (bx + 176, by + 62), (W - 12, by + 62), (bx + 176, by + 354), (W - 12, by + 354)]:
        draw_rivet(draw, rx, ry, pal, r=4)

    return add_drop_shadow(plate, offset=(-10, -4), blur=9.0, opacity=0.50)


def build_m4_plate(pal: FactionPalette) -> Image.Image:
    # Logical: 484 x 42, BleedRight=32, BleedTop=16 -> 516x58 -> 2x = 1032x116
    W, H = 1032, 116
    by = 32  # 16 * 2
    logic_w = 974  # 484*2 + 6px breathing room on right inside bleed canvas
    plate_t = by - 4
    mask = Image.new("L", (W, H), 0)
    md = ImageDraw.Draw(mask)
    poly = [
        (0, plate_t),
        (logic_w - 14, plate_t),
        (logic_w, plate_t + 14),
        (logic_w, H - 1),
        (0, H - 1),
    ]
    md.polygon(poly, fill=255)

    surf = make_surface_texture(W, H, pal, seed=53)
    plate = apply_bevel_to_mask(surf, mask, pal, bevel_px=5, outline_px=2)
    draw = ImageDraw.Draw(plate)

    # Left 5 commands: x=8+i*50, y=5, w=46, h=32 -> 2x: (16+i*100, by+10, 92, 64)
    for i in range(5):
        draw_recessed_cavity(plate, 16 + i * 100, by + 10, 92, 64, pal, radius=6)

    # Exact center housing around _m4Divider (x=262..264 -> px=524..528, y=7..35 -> by+14..by+70)
    draw.rounded_rectangle([518, by + 10, 534, by + 74], radius=4, fill=pal.trim_metal + (220,), outline=pal.plate_bevel_dark + (240,), width=2)
    draw_rivet(draw, 526, by + 16, pal, r=3)
    draw_rivet(draw, 526, by + 68, pal, r=3)

    # Right 4 stances: x=272+i*52, y=5, w=48, h=32 -> 2x: (544+i*104, by+10, 96, 64)
    for i in range(4):
        draw_recessed_cavity(plate, 544 + i * 104, by + 10, 96, 64, pal, radius=6)

    if pal.hazard_stripes:
        draw_hazard_stripe_strip(plate, logic_w - 38, by + 22, logic_w - 6, H - 10, stripe_w=6)

    draw_rivet(draw, 8, by + 8, pal, r=3)
    draw_rivet(draw, logic_w - 22, by + 8, pal, r=3)

    return add_drop_shadow(plate, offset=(6, -6), blur=8.0, opacity=0.48)


# ---------------------------------------------------------------------------
# Buttons, Card Frames, Empty Slot, Instrument Frames & Windows
# ---------------------------------------------------------------------------

def build_button_state(pal: FactionPalette, bg: Tuple[int, int, int], rim: Tuple[int, int, int], glow: bool = False) -> Image.Image:
    W, H = 128, 128
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)

    # Sleek 2x HiDPI metallic rim (3px rim at 2x = crisp 1.5px logical bevel at sliceScale=0.5, zero chunky border!)
    draw.rounded_rectangle([1, 1, W - 2, H - 2], radius=10, fill=pal.plate_bevel_dark + (255,))
    draw.rounded_rectangle([3, 3, W - 4, H - 4], radius=8, fill=rim + (255,))

    # Subtle vertical gradient interior
    arr = np.zeros((H, W, 4), dtype=np.uint8)
    yy = np.linspace(0.0, 1.0, H, dtype=np.float32)[:, None]
    for c in range(3):
        hi_c = min(255.0, bg[c] * 1.24 + (16.0 if glow else 6.0))
        lo_c = max(0.0, bg[c] * 0.78)
        arr[:, :, c] = np.clip(hi_c * (1.0 - yy) + lo_c * yy, 0, 255).astype(np.uint8)
    arr[:, :, 3] = 255
    grad_img = Image.fromarray(arr, mode="RGBA")

    imask = Image.new("L", (W, H), 0)
    ImageDraw.Draw(imask).rounded_rectangle([6, 6, W - 7, H - 7], radius=6, fill=255)
    img.paste(grad_img, (0, 0), imask)

    # Subtle top specular sheen + bottom shadow line
    draw = ImageDraw.Draw(img)
    draw.line([(12, 7), (W - 13, 7)], fill=(255, 255, 255, 48 if glow else 24), width=1)
    draw.line([(12, H - 8), (W - 13, H - 8)], fill=(0, 0, 0, 130), width=2)
    draw.rounded_rectangle([3, 3, W - 4, H - 4], radius=8, outline=rim + (255,), width=2)

    if glow:
        glow_layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        ImageDraw.Draw(glow_layer).rounded_rectangle([4, 4, W - 5, H - 5], radius=8, outline=rim + (140,), width=3)
        glow_layer = glow_layer.filter(ImageFilter.GaussianBlur(2.5))
        img = Image.alpha_composite(img, glow_layer)

    return img


def build_empty_slot(pal: FactionPalette) -> Image.Image:
    """Pure recessed shutter/mesh slot (156x128) with ZERO redundant outer armor border so it never double-frames."""
    W, H = 156, 128
    img = Image.new("RGBA", (W, H), pal.cavity_bg + (255,))
    draw = ImageDraw.Draw(img)

    # Subtle recessed frame inset
    draw.rounded_rectangle([2, 2, W - 3, H - 3], radius=6, fill=(14, 16, 20, 255), outline=pal.plate_bevel_dark + (255,), width=2)
    draw.rounded_rectangle([5, 5, W - 6, H - 6], radius=4, outline=pal.cavity_lip + (120,), width=1)

    if pal.empty_slot_style == "perf_mesh":
        # Authentic RA3 Allied perforated dark steel mesh
        draw.rectangle([9, 9, W - 10, H - 10], fill=(16, 24, 34, 255))
        step = 10
        for row, py in enumerate(range(14, H - 12, step)):
            x_off = 5 if (row % 2 == 1) else 0
            for px in range(14 + x_off, W - 12, step):
                draw.ellipse([px - 3, py - 3, px + 3, py + 3], fill=(6, 10, 15, 255))
                draw.arc([px - 3, py - 3, px + 3, py + 3], start=20, end=160, fill=(44, 68, 92, 165), width=1)
    elif pal.empty_slot_style == "iron_slats":
        # Authentic RA3 Soviet heavy riveted dark cast-iron louvered shutters
        draw.rectangle([9, 9, W - 10, H - 10], fill=(20, 18, 15, 255))
        slat_h = 18
        for sy in range(12, H - 14, slat_h):
            draw.rectangle([12, sy, W - 13, sy + slat_h - 4], fill=(40, 36, 30, 255))
            draw.line([(12, sy), (W - 13, sy)], fill=(78, 72, 58, 210), width=2)
            draw.line([(12, sy + slat_h - 4), (W - 13, sy + slat_h - 4)], fill=(8, 7, 6, 240), width=2)
    else:
        # Authentic RA3 Empire sleek horizontal lacquer louvers with subtle brass trim notches
        draw.rectangle([9, 9, W - 10, H - 10], fill=(16, 18, 22, 255))
        slat_h = 22
        for sy in range(14, H - 14, slat_h):
            draw.rectangle([14, sy, W - 15, sy + slat_h - 5], fill=(38, 40, 46, 255))
            draw.line([(14, sy), (W - 15, sy)], fill=(68, 72, 80, 190), width=2)
            draw.line([(14, sy + slat_h - 5), (W - 15, sy + slat_h - 5)], fill=(10, 11, 14, 240), width=2)
        draw.rectangle([10, H // 2 - 14, 13, H // 2 + 14], fill=pal.trim_metal + (170,))
        draw.rectangle([W - 14, H // 2 - 14, W - 11, H // 2 + 14], fill=pal.trim_metal + (170,))

    # Inner vignette depth
    draw.rectangle([8, 8, W - 9, H - 9], outline=(0, 0, 0, 175), width=3)
    return img


def build_card_frame(pal: FactionPalette, rim: Tuple[int, int, int], thickness: int = 5, glow: bool = False, subtle: bool = False) -> Image.Image:
    """Exact 156x128 (ratio 1.22) hollow card overlay frame -> zero StretchToFill distortion."""
    W, H = 156, 128
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)

    # Outer dark seam
    draw.rounded_rectangle([0, 0, W - 1, H - 1], radius=6, outline=(10, 12, 16, 255), width=2)
    # Main metallic/luminous frame (resting cards stay dark & understated like authentic RA3; hover/selected illuminate!)
    draw.rounded_rectangle([2, 2, W - 3, H - 3], radius=5, outline=rim + (235 if subtle else 255,), width=thickness)
    if subtle:
        hi = tuple(min(255, int(c * 1.15 + 10)) for c in rim)
        draw.line([(6, 2), (W - 7, 2)], fill=hi + (130,), width=1)
        draw.line([(2, 6), (2, H - 7)], fill=hi + (110,), width=1)
    else:
        hi = tuple(min(255, int(c * 1.22 + 20)) for c in rim)
        draw.line([(8, 3), (W - 9, 3)], fill=hi + (210,), width=2)
        draw.line([(3, 8), (3, H - 9)], fill=hi + (185,), width=2)

    if glow:
        g = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        ImageDraw.Draw(g).rounded_rectangle([3, 3, W - 4, H - 4], radius=6, outline=rim + (190,), width=thickness + 2)
        g = g.filter(ImageFilter.GaussianBlur(3.0))
        img = Image.alpha_composite(g, img)

    # Guarantee crisp transparent interior window so cameo artwork is 100% unobstructed
    inner_clear = Image.new("L", (W, H), 255)
    pad = thickness + 2
    ImageDraw.Draw(inner_clear).rounded_rectangle([pad, pad, W - 1 - pad, H - 1 - pad], radius=3, fill=0)
    a = ImageChops.multiply(img.split()[3], inner_clear)
    img.putalpha(a)
    return img


def build_hollow_instrument_frame(w: int, h: int, pal: FactionPalette, border: int = 8, accent_corners: bool = True) -> Image.Image:
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    draw.rounded_rectangle([0, 0, w - 1, h - 1], radius=8, outline=pal.plate_bevel_dark + (255,), width=2)
    draw.rounded_rectangle([2, 2, w - 3, h - 3], radius=7, outline=pal.trim_metal + (255,), width=border)
    draw.rounded_rectangle([3, 3, w - 4, h - 4], radius=6, outline=pal.plate_bevel_light + (185,), width=2)
    draw.rounded_rectangle([border + 1, border + 1, w - border - 2, h - border - 2], radius=4, outline=pal.plate_bevel_dark + (235,), width=2)

    if accent_corners:
        c = pal.trim_accent + (235,)
        cl = min(22, max(10, min(w, h) // 6))
        for (x0, y0, dx, dy) in [(4, 4, 1, 1), (w - 5, 4, -1, 1), (4, h - 5, 1, -1), (w - 5, h - 5, -1, -1)]:
            draw.line([(x0, y0), (x0 + dx * cl, y0)], fill=c, width=3)
            draw.line([(x0, y0), (x0, y0 + dy * cl)], fill=c, width=3)

    # Punch clean transparent center
    inner = Image.new("L", (w, h), 255)
    p = border + 2
    ImageDraw.Draw(inner).rounded_rectangle([p, p, w - 1 - p, h - 1 - p], radius=3, fill=0)
    img.putalpha(ImageChops.multiply(img.split()[3], inner))
    return img


def build_funds_bg(pal: FactionPalette) -> Image.Image:
    W, H = 488, 44
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    draw.rounded_rectangle([0, 0, W - 1, H - 1], radius=6, fill=(10, 12, 16, 250), outline=pal.trim_metal + (235,), width=2)
    draw.rounded_rectangle([2, 2, W - 3, H - 3], radius=5, outline=pal.plate_bevel_dark + (255,), width=2)
    # Subtle inner LCD glow strip on left for currency badge
    draw.rounded_rectangle([5, 5, 52, H - 6], radius=4, fill=pal.plate_lo + (235,), outline=pal.trim_metal + (160,), width=1)
    # Draw crisp faction currency glyph ($ / ₽ / ¥) inside left badge
    sym_col = pal.trim_accent if pal.key != "soviet" else (255, 208, 66)
    cx, cy = 28, H // 2
    if pal.key == "allied":
        # Stylized $
        draw.line([(cx, cy - 11), (cx, cy + 11)], fill=sym_col + (255,), width=3)
        draw.arc([cx - 7, cy - 9, cx + 7, cy + 1], start=110, end=330, fill=sym_col + (255,), width=3)
        draw.arc([cx - 7, cy - 1, cx + 7, cy + 9], start=290, end=150, fill=sym_col + (255,), width=3)
    elif pal.key == "soviet":
        # Stylized Ruble / Red Star gold credit mark
        draw.line([(cx - 5, cy - 10), (cx - 5, cy + 10)], fill=sym_col + (255,), width=3)
        draw.arc([cx - 7, cy - 10, cx + 7, cy + 2], start=270, end=90, fill=sym_col + (255,), width=3)
        draw.line([(cx - 5, cy - 10), (cx + 1, cy - 10)], fill=sym_col + (255,), width=3)
        draw.line([(cx - 8, cy + 1), (cx + 4, cy + 1)], fill=sym_col + (255,), width=3)
        draw.line([(cx - 8, cy + 6), (cx + 3, cy + 6)], fill=sym_col + (255,), width=2)
    else:
        # Stylized ¥
        draw.line([(cx - 7, cy - 10), (cx, cy - 1)], fill=sym_col + (255,), width=3)
        draw.line([(cx + 7, cy - 10), (cx, cy - 1)], fill=sym_col + (255,), width=3)
        draw.line([(cx, cy - 1), (cx, cy + 10)], fill=sym_col + (255,), width=3)
        draw.line([(cx - 7, cy + 1), (cx + 7, cy + 1)], fill=sym_col + (255,), width=2)
        draw.line([(cx - 7, cy + 6), (cx + 7, cy + 6)], fill=sym_col + (255,), width=2)
    return img


def build_panel_box(w: int, h: int, pal: FactionPalette, dark_interior: bool = True) -> Image.Image:
    surf = make_surface_texture(w, h, pal, seed=w + h)
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, w - 1, h - 1], radius=12, fill=255)
    box = apply_bevel_to_mask(surf, mask, pal, bevel_px=6, outline_px=2)
    draw = ImageDraw.Draw(box)
    if dark_interior:
        draw.rounded_rectangle([10, 10, w - 11, h - 11], radius=7, fill=(10, 13, 18, 240), outline=pal.trim_metal + (200,), width=2)
        draw.line([(16, 12), (w - 17, 12)], fill=pal.trim_accent + (235,), width=3)
    for rx, ry in [(10, 10), (w - 11, 10), (10, h - 11), (w - 11, h - 11)]:
        draw_rivet(draw, rx, ry, pal, r=4)
    return box


def build_radar_bg(pal: FactionPalette) -> Image.Image:
    W, H = 256, 256
    bg_col = (8, 16, 24, 255) if pal.key == "allied" else ((12, 14, 10, 255) if pal.key == "soviet" else (10, 14, 18, 255))
    img = Image.new("RGBA", (W, H), bg_col)
    draw = ImageDraw.Draw(img)
    grid_c = pal.trim_accent + (26,)
    for g in range(32, 256, 32):
        draw.line([(g, 0), (g, H)], fill=grid_c, width=1)
        draw.line([(0, g), (W, g)], fill=grid_c, width=1)
    return img


def build_bar_fill(w: int, h: int) -> Image.Image:
    """Neutral white beveled segment fill (tinted at runtime by PowerMeterElement / CncHudController)."""
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    arr = np.zeros((h, w, 4), dtype=np.uint8)
    yy = np.linspace(0.0, 1.0, h, dtype=np.float32)[:, None]
    lum = np.clip(255.0 - np.abs(yy - 0.35) * 115.0, 150.0, 255.0).astype(np.uint8)
    arr[:, :, 0] = lum
    arr[:, :, 1] = lum
    arr[:, :, 2] = lum
    arr[:, :, 3] = 255
    out = Image.fromarray(arr, mode="RGBA")
    ImageDraw.Draw(out).rectangle([0, 0, w - 1, h - 1], outline=(255, 255, 255, 210), width=1)
    return out


def build_power_slider_collar(pal: FactionPalette) -> Image.Image:
    W, H = 96, 48
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    # Classic RA3 horizontal metallic collar clamping the power bar
    draw.rounded_rectangle([2, 10, W - 3, H - 11], radius=6, fill=pal.trim_metal + (255,), outline=pal.plate_bevel_dark + (255,), width=2)
    draw.rectangle([10, 16, W - 11, H - 17], fill=(14, 16, 20, 235))
    # Bright center indicator needle
    draw.rectangle([14, H // 2 - 3, W - 15, H // 2 + 2], fill=pal.trim_accent + (255,))
    draw.line([(6, 12), (W - 7, 12)], fill=pal.plate_bevel_light + (220,), width=2)
    return img


def build_frosted_veil() -> Image.Image:
    W, H = 128, 128
    arr = np.zeros((H, W, 4), dtype=np.uint8)
    n = _hash_noise_2d(W, H, 10.0, 777)
    val = np.clip(22 + n * 18, 0, 255).astype(np.uint8)
    arr[:, :, 0] = val
    arr[:, :, 1] = val
    arr[:, :, 2] = np.clip(val + 6, 0, 255).astype(np.uint8)
    arr[:, :, 3] = 225
    return Image.fromarray(arr, mode="RGBA")


# ---------------------------------------------------------------------------
# Crisp 4x Supersampled Optically Centered Transparent Icons (128x128)
# ---------------------------------------------------------------------------

def render_icon(
    draw_fn: Callable[[ImageDraw.ImageDraw, Tuple[int, int, int], Tuple[int, int, int]], None],
    color: Tuple[int, int, int],
    accent: Tuple[int, int, int],
    glow_color: Optional[Tuple[int, int, int]] = None,
) -> Image.Image:
    """Render icon at 256x256 (2x supersample), add crisp drop shadow & optional glow, downsample to 128x128."""
    S = 256
    fg = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    draw = ImageDraw.Draw(fg)
    draw_fn(draw, color, accent)

    # Subtle dark outline/shadow for instant readability on any button background
    alpha = fg.split()[3]
    shad = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    black = Image.new("RGBA", (S, S), (0, 0, 0, 200))
    sh_a = ImageChops.offset(alpha, 0, 5).filter(ImageFilter.GaussianBlur(4.0))
    shad.paste(black, (0, 0), sh_a)

    out = Image.alpha_composite(shad, fg)
    if glow_color is not None:
        gl = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        gl_fill = Image.new("RGBA", (S, S), glow_color + (145,))
        gl.paste(gl_fill, (0, 0), alpha.filter(ImageFilter.GaussianBlur(9.0)))
        out = Image.alpha_composite(gl, out)

    return out.resize((128, 128), Image.Resampling.LANCZOS)


# --- Icon Drawing Primitives (all centered cleanly inside [40..216] safe box of 256x256) ---

def _ico_buildings(d: ImageDraw.ImageDraw, c, a):
    # Classic RA3 Construction Yard / Base roof & columns silhouette
    d.polygon([(128, 46), (212, 98), (44, 98)], fill=c + (255,))
    d.rectangle([58, 104, 198, 198], fill=c + (255,))
    # Recessed garage gate
    d.rectangle([98, 134, 158, 198], fill=(18, 22, 28, 255))
    d.rectangle([106, 144, 150, 156], fill=a + (255,))
    d.rectangle([44, 198, 212, 212], fill=a + (255,))


def _ico_defenses(d: ImageDraw.ImageDraw, c, a):
    # Classic RA3 Defensive Turret / Bastion Shield
    shield = [(128, 44), (206, 74), (196, 154), (128, 214), (60, 154), (50, 74)]
    d.polygon(shield, fill=c + (255,))
    inner = [(128, 64), (184, 86), (176, 146), (128, 192), (80, 146), (72, 86)]
    d.polygon(inner, fill=(18, 22, 28, 255))
    # Turret cross inside shield
    d.rectangle([118, 86, 138, 168], fill=a + (255,))
    d.rectangle([94, 114, 162, 134], fill=a + (255,))


def _ico_infantry(d: ImageDraw.ImageDraw, c, a):
    # Classic RA3 Soldier Silhouette
    d.ellipse([104, 44, 152, 92], fill=c + (255,))
    d.rounded_rectangle([82, 98, 174, 162], radius=16, fill=c + (255,))
    d.rectangle([94, 156, 122, 212], fill=c + (255,))
    d.rectangle([134, 156, 162, 212], fill=c + (255,))
    # Chest armor stripe
    d.rectangle([98, 114, 158, 132], fill=a + (255,))


def _ico_vehicles(d: ImageDraw.ImageDraw, c, a):
    # Classic RA3 Tank Silhouette
    d.rounded_rectangle([54, 144, 202, 196], radius=22, fill=c + (255,))
    d.rounded_rectangle([70, 158, 186, 182], radius=10, fill=(18, 22, 28, 255))
    for wx in (86, 114, 142, 170):
        d.ellipse([wx - 8, 162, wx + 8, 178], fill=a + (255,))
    # Turret & cannon barrel
    d.rounded_rectangle([76, 98, 168, 142], radius=14, fill=c + (255,))
    d.rectangle([156, 106, 216, 122], fill=a + (255,))
    d.rectangle([104, 82, 144, 98], fill=a + (255,))


def _ico_collapse(d: ImageDraw.ImageDraw, c, a, up: bool = False):
    if up:
        d.polygon([(128, 66), (200, 146), (170, 146), (128, 100), (86, 146), (56, 146)], fill=c + (255,))
        d.polygon([(128, 122), (186, 186), (158, 186), (128, 152), (98, 186), (70, 186)], fill=a + (255,))
    else:
        d.polygon([(128, 190), (200, 110), (170, 110), (128, 156), (86, 110), (56, 110)], fill=c + (255,))
        d.polygon([(128, 134), (186, 70), (158, 70), (128, 104), (98, 70), (70, 70)], fill=a + (255,))


def _ico_attackmove(d: ImageDraw.ImageDraw, c, a):
    # Tactical crosshair + forward chevrons
    d.ellipse([64, 64, 192, 192], outline=c + (255,), width=14)
    d.ellipse([108, 108, 148, 148], fill=a + (255,))
    for (x0, y0, x1, y1) in [(128, 40, 128, 84), (128, 172, 128, 216), (40, 128, 84, 128), (172, 128, 216, 128)]:
        d.line([(x0, y0), (x1, y1)], fill=c + (255,), width=14)


def _ico_forceattack(d: ImageDraw.ImageDraw, c, a):
    # High-contrast target brackets + diamond impact
    b = 46
    for (x, y, dx, dy) in [(b, b, 1, 1), (256 - b, b, -1, 1), (b, 256 - b, 1, -1), (256 - b, 256 - b, -1, -1)]:
        d.line([(x, y), (x + dx * 42, y)], fill=c + (255,), width=14)
        d.line([(x, y), (x, y + dy * 42)], fill=c + (255,), width=14)
    d.polygon([(128, 76), (174, 128), (128, 180), (82, 128)], fill=a + (255,))
    d.ellipse([114, 114, 142, 142], fill=(18, 22, 28, 255))


def _ico_stop(d: ImageDraw.ImageDraw, c, a):
    # Classic octagonal halt / cancel ring
    d.ellipse([54, 54, 202, 202], outline=c + (255,), width=18)
    d.line([(80, 80), (176, 176)], fill=a + (255,), width=18)


def _ico_deploy(d: ImageDraw.ImageDraw, c, a):
    # Crisp 4-way expand / deploy chevron glyph matching M4 vector set
    d.rectangle([104, 104, 152, 152], fill=a + (255,))
    d.polygon([(128, 42), (160, 82), (96, 82)], fill=c + (255,))
    d.polygon([(128, 214), (160, 174), (96, 174)], fill=c + (255,))
    d.polygon([(42, 128), (82, 96), (82, 160)], fill=c + (255,))
    d.polygon([(214, 128), (174, 96), (174, 160)], fill=c + (255,))


def _ico_formation(d: ImageDraw.ImageDraw, c, a):
    # Classic RA3 4-node squad formation grid
    d.rectangle([76, 76, 180, 180], outline=a + (255,), width=10)
    for cx, cy in [(76, 76), (180, 76), (76, 180), (180, 180)]:
        d.ellipse([cx - 22, cy - 22, cx + 22, cy + 22], fill=c + (255,))


def _ico_stance_aggressive(d: ImageDraw.ImageDraw, c, a):
    # Outward 4-way aggressive starburst arrows
    d.ellipse([104, 104, 152, 152], fill=a + (255,))
    for ang in (45, 135, 225, 315):
        rad = math.radians(ang)
        tx, ty = 128 + math.cos(rad) * 84, 128 + math.sin(rad) * 84
        px, py = -math.sin(rad) * 20, math.cos(rad) * 20
        bx, by = 128 + math.cos(rad) * 44, 128 + math.sin(rad) * 44
        d.polygon([(tx, ty), (bx + px, by + py), (bx - px, by - py)], fill=c + (255,))


def _ico_stance_guard(d: ImageDraw.ImageDraw, c, a):
    # Guard shield with center dot
    pts = [(128, 48), (198, 76), (188, 156), (128, 210), (68, 156), (58, 76)]
    d.polygon(pts, outline=c + (255,), fill=c + (255,))
    inner = [(128, 72), (174, 92), (166, 146), (128, 184), (90, 146), (82, 92)]
    d.polygon(inner, fill=(18, 22, 28, 255))
    d.ellipse([110, 108, 146, 144], fill=a + (255,))


def _ico_stance_hold(d: ImageDraw.ImageDraw, c, a):
    # Hold ground bracket + anchor center
    d.line([(56, 62), (56, 194)], fill=c + (255,), width=16)
    d.line([(56, 62), (96, 62)], fill=c + (255,), width=16)
    d.line([(56, 194), (96, 194)], fill=c + (255,), width=16)
    d.line([(200, 62), (200, 194)], fill=c + (255,), width=16)
    d.line([(160, 62), (200, 62)], fill=c + (255,), width=16)
    d.line([(160, 194), (200, 194)], fill=c + (255,), width=16)
    d.ellipse([104, 104, 152, 152], fill=a + (255,))


def _ico_stance_evade(d: ImageDraw.ImageDraw, c, a):
    # Retreat / hold-fire double chevron left
    d.polygon([(62, 128), (132, 66), (132, 190)], fill=c + (255,))
    d.polygon([(126, 128), (196, 66), (196, 190)], fill=a + (255,))


def _ico_tool_repair(d: ImageDraw.ImageDraw, c, a):
    # Wrench
    d.line([(72, 184), (172, 84)], fill=c + (255,), width=26)
    d.ellipse([142, 46, 210, 114], fill=a + (255,))
    d.polygon([(176, 54), (212, 54), (212, 90), (172, 90)], fill=(0, 0, 0, 0))
    d.ellipse([50, 162, 98, 210], fill=c + (255,))


def _ico_tool_sell(d: ImageDraw.ImageDraw, c, a):
    d.line([(128, 44), (128, 212)], fill=a + (255,), width=18)
    d.arc([74, 62, 182, 134], start=110, end=330, fill=c + (255,), width=20)
    d.arc([74, 122, 182, 194], start=290, end=150, fill=c + (255,), width=20)


def _ico_tool_power(d: ImageDraw.ImageDraw, c, a):
    pts = [(146, 42), (76, 138), (124, 138), (108, 214), (182, 116), (134, 116)]
    d.polygon(pts, fill=a + (255,), outline=c + (255,))


def _ico_tool_menu(d: ImageDraw.ImageDraw, c, a):
    for yy in (76, 128, 180):
        d.rounded_rectangle([58, yy - 12, 198, yy + 12], radius=8, fill=c + (255,))


# ---------------------------------------------------------------------------
# Import Official RA3 Reusable Cursors, Logos & MCV Ability Icons
# ---------------------------------------------------------------------------

def import_ra3_shared_cursors_and_assets() -> None:
    cur_out = UI_ROOT / "ra3_hud" / "cursors"
    cur_out.mkdir(parents=True, exist_ok=True)
    cursor_map = {
        "cursor_sell_allied.png": "RA3SellAllies.png",
        "cursor_sell_soviet.png": "RA3SellSoviets.png",
        "cursor_sell_empire.png": "RA3SellJapanese.png",
        "cursor_repair.png": "RA3Repair.png",
        "cursor_power.png": "RA3SpecialNopower.png",
    }
    for dst_name, src_name in cursor_map.items():
        src = RA3_CUR_SRC / src_name
        if not src.exists():
            print(f"[WARN] Missing RA3 cursor: {src}")
            continue
        im = Image.open(src).convert("RGBA")
        # Cleanly normalize 64x64 RA3 cursor to crisp 44x44 desktop cursor for 1080p readability
        im = im.resize((44, 44), Image.Resampling.LANCZOS)
        im.save(cur_out / dst_name)
    print(f"[HUD] Imported & normalized 5 official RA3 Z/X/C cursors -> {cur_out}")


# ---------------------------------------------------------------------------
# Generate Complete 2x HiDPI Skin Folder for One Faction
# ---------------------------------------------------------------------------

def generate_faction_skin(pal: FactionPalette) -> None:
    out_dir = UI_ROOT / pal.folder
    out_dir.mkdir(parents=True, exist_ok=True)

    # 1. Core Module Plates (exact 2x HiDPI match to CncHudController.cs)
    build_m1_plate(pal).save(out_dir / "m1_panel_bg_compact.png")
    build_m2_plate(pal).save(out_dir / "m2_panel_bg.png")
    build_m3_plate(pal).save(out_dir / "m3_panel_bg.png")
    build_m4_plate(pal).save(out_dir / "m4_panel_bg.png")

    # 2. Windows, Tooltips & Modals
    build_panel_box(256, 256, pal, dark_interior=True).save(out_dir / "window_frame.png")
    build_panel_box(620, 220, pal, dark_interior=True).save(out_dir / "tooltip_frame.png")
    build_panel_box(600, 456, pal, dark_interior=True).save(out_dir / "modal_frame.png")

    # 3. 4-State 9-Slice Buttons (128x128)
    build_button_state(pal, pal.btn_norm_bg, pal.btn_norm_rim, glow=False).save(out_dir / "btn_normal.png")
    build_button_state(pal, pal.btn_avail_bg, pal.btn_avail_rim, glow=False).save(out_dir / "btn_available.png")
    build_button_state(pal, pal.btn_hover_bg, pal.btn_hover_rim, glow=True).save(out_dir / "btn_hover.png")
    build_button_state(pal, pal.btn_act_bg, pal.btn_act_rim, glow=True).save(out_dir / "btn_active.png")

    # 4. Instruments (exact bleed-matched 2x dimensions!)
    # Radar: 272 + 4*2 = 280 -> 2x = 560x560 (never overlaps power tube or clips right edge!)
    build_radar_bg(pal).save(out_dir / "radar_bg.png")
    build_hollow_instrument_frame(560, 560, pal, border=8, accent_corners=True).save(out_dir / "radar_frame.png")
    # Power bar: (20 + 4*2) x (272 + 4*2) = 28x280 -> 2x = 56x560
    build_hollow_instrument_frame(56, 560, pal, border=6, accent_corners=False).save(out_dir / "power_bar_frame.png")
    build_bar_fill(40, 20).save(out_dir / "power_bar_fill.png")
    build_power_slider_collar(pal).save(out_dir / "power_slider_collar.png")
    # Funds well: 244x22 -> 2x = 488x44
    build_funds_bg(pal).save(out_dir / "funds_bg.png")
    # Title bar: (244 + 4*2) x (22 + 4*2) = 252x30 -> 2x = 504x60
    build_hollow_instrument_frame(504, 60, pal, border=6, accent_corners=False).save(out_dir / "title_bar_frame.png")
    build_bar_fill(64, 32).save(out_dir / "hp_bar_fill.png")
    # Portrait frame: (161 + 4*2) x (140 + 4*2) = 169x148 -> 2x = 338x296
    build_hollow_instrument_frame(338, 296, pal, border=7, accent_corners=True).save(out_dir / "portrait_frame.png")

    # 5. Cards & Empty Slots (exact 156x128 ratio 1.22 -> zero stretching!)
    # Resting card frame uses sleek dark recessed gunmetal/bronze rim (zero chalky gray-white halo!)
    dark_card_rim = tuple(max(24, int(c * 0.44)) for c in pal.card_norm_rim)
    build_empty_slot(pal).save(out_dir / "empty_slot.png")
    build_card_frame(pal, dark_card_rim, thickness=3, glow=False, subtle=True).save(out_dir / "card_frame.png")
    build_card_frame(pal, pal.card_hover_rim, thickness=5, glow=True, subtle=False).save(out_dir / "card_hover.png")
    build_card_frame(pal, pal.card_sel_rim, thickness=6, glow=True, subtle=False).save(out_dir / "card_selected.png")
    build_frosted_veil().save(out_dir / "card_frosted_veil.png")

    # 6. Authentic RA3 Emblem & MCV Deploy/Pack Skills copied into skin folder for self-contained clarity
    for dst_name, src_name in [
        ("faction_emblem.png", pal.logo_src),
        ("skill_deploy.png", pal.skill_deploy_src),
        ("skill_pack.png", pal.skill_pack_src),
    ]:
        src = RA3_HUD_SRC / src_name
        if src.exists():
            if pal.key == "soviet" and dst_name.startswith("skill_"):
                # Remap blue Allied background to Soviet crimson while preserving bright golden arrows
                im = Image.open(src).convert("RGBA")
                arr = np.asarray(im, dtype=np.float32).copy()
                r, g, b = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2]
                is_blue_bg = (b > r * 1.15) & (b > 35.0)
                new_r = np.where(is_blue_bg, np.clip(b * 0.96 + 24.0, 0, 255), r)
                new_g = np.where(is_blue_bg, np.clip(g * 0.28 + 10.0, 0, 255), g)
                new_b = np.where(is_blue_bg, np.clip(r * 0.35 + 12.0, 0, 255), b)
                arr[:, :, 0], arr[:, :, 1], arr[:, :, 2] = new_r, new_g, new_b
                Image.fromarray(arr.astype(np.uint8), mode="RGBA").save(out_dir / dst_name)
            else:
                shutil.copy2(src, out_dir / dst_name)

    # 7. Crisp Optically Centered 128x128 Transparent Icons (Normal + Active Glow)
    icons_dual = [
        ("tab_buildings", _ico_buildings),
        ("tab_defenses", _ico_defenses),
        ("tab_infantry", _ico_infantry),
        ("tab_heavy", _ico_vehicles),
    ]
    for stem, fn in icons_dual:
        render_icon(fn, pal.icon_norm, pal.trim_accent, glow_color=None).save(out_dir / f"{stem}.png")
        render_icon(fn, pal.icon_on, pal.icon_glow, glow_color=pal.icon_glow).save(out_dir / f"{stem}_on.png")

    render_icon(lambda d, c, a: _ico_collapse(d, c, a, up=False), pal.icon_norm, pal.trim_accent, None).save(out_dir / "tab_collapse.png")
    render_icon(lambda d, c, a: _ico_collapse(d, c, a, up=True), pal.icon_on, pal.icon_glow, pal.icon_glow).save(out_dir / "tab_collapse_on.png")

    icons_single = [
        ("tool_repair", _ico_tool_repair),
        ("tool_sell", _ico_tool_sell),
        ("tool_power", _ico_tool_power),
        ("tool_menu", _ico_tool_menu),
        ("cmd_attackmove", _ico_attackmove),
        ("cmd_forceattack", _ico_forceattack),
        ("cmd_stop", _ico_stop),
        ("cmd_deploy", _ico_deploy),
        ("cmd_formation", _ico_formation),
        ("stance_aggressive", _ico_stance_aggressive),
        ("stance_guard", _ico_stance_guard),
        ("stance_hold", _ico_stance_hold),
        ("stance_evade", _ico_stance_evade),
    ]
    for stem, fn in icons_single:
        render_icon(fn, pal.icon_on, pal.trim_accent, glow_color=None).save(out_dir / f"{stem}.png")

    print(f"[HUD] Generated complete 2x HiDPI RA3 skin '{pal.folder}' ({len(list(out_dir.glob('*.png')))} PNGs)")


def compose_alignment_preview(pal: FactionPalette) -> Path:
    """Assemble M1 + M2 + M3 + M4 at exact CncHudController coordinates to visually verify 0.0px alignment."""
    PREVIEW_DIR.mkdir(parents=True, exist_ok=True)
    sd = UI_ROOT / pal.folder
    canvas = Image.new("RGBA", (1180, 1080), (26, 36, 46, 255))

    def paste_2x(img_path: Path, x: int, y: int, w: int, h: int):
        im = Image.open(img_path).convert("RGBA").resize((w, h), Image.Resampling.LANCZOS)
        canvas.alpha_composite(im, (x, y))

    # Draw Right Sidebar at x_right = 1180 (1x logical pixels on 1080p!)
    sx = 1180 - 316  # M1 left = 864
    # M2 first (behind M1 lip)
    paste_2x(sd / "m2_panel_bg.png", 1180 - 260 - 36, 362 - 12, 296, 348 + 24)
    for r in range(5):
        for c in range(3):
            cx = (1180 - 260) + 8 + c * 83
            cy = 362 + 6 + r * 68
            paste_2x(sd / "empty_slot.png", cx, cy, 78, 64)
            if r == 0 and c == 0:
                paste_2x(sd / "card_selected.png", cx, cy, 78, 64)
            elif r == 0 and c == 1:
                paste_2x(sd / "card_hover.png", cx, cy, 78, 64)
            else:
                paste_2x(sd / "card_frame.png", cx, cy, 78, 64)

    # M1 on top
    paste_2x(sd / "m1_panel_bg_compact.png", sx - 36, 0, 352, 378)
    paste_2x(sd / "radar_bg.png", sx + 36, 10, 272, 272)
    paste_2x(sd / "radar_frame.png", sx + 32, 6, 280, 280)
    paste_2x(sd / "power_bar_frame.png", sx + 4, 6, 28, 280)
    paste_2x(sd / "power_slider_collar.png", sx + 6, 140, 24, 12)
    paste_2x(sd / "funds_bg.png", sx + 64, 285, 244, 22)
    # Collapse + 4 Tabs
    paste_2x(sd / "btn_active.png", sx + 8, 312, 48, 46)
    paste_2x(sd / "tab_collapse_on.png", sx + 15, 319, 34, 32)
    tab_icons = ["tab_buildings_on.png", "tab_defenses.png", "tab_infantry.png", "tab_heavy.png"]
    for i, ico in enumerate(tab_icons):
        tx = sx + 64 + i * 62
        paste_2x(sd / ("btn_active.png" if i == 0 else "btn_available.png"), tx, 312, 58, 46)
        paste_2x(sd / ico, tx + 11, 318, 36, 34)

    # M3 Bottom-Right
    m3x, m3y = 1180 - 260, 1080 - 236
    paste_2x(sd / "m3_panel_bg.png", m3x - 36, m3y - 16, 296, 252)
    paste_2x(sd / "title_bar_frame.png", m3x + 4, m3y + 2, 252, 30)
    paste_2x(sd / "empty_slot.png", m3x + 8, m3y + 34, 78, 60)
    paste_2x(sd / "btn_active.png", m3x + 8, m3y + 98, 78, 76)
    if (sd / "skill_deploy.png").exists():
        paste_2x(sd / "skill_deploy.png", m3x + 12, m3y + 102, 70, 68)
    if (sd / "faction_emblem.png").exists():
        paste_2x(sd / "faction_emblem.png", m3x + 93, m3y + 36, 157, 136)
    paste_2x(sd / "portrait_frame.png", m3x + 87, m3y + 30, 169, 148)
    for i in range(3):
        paste_2x(sd / "empty_slot.png", m3x + 8 + i * 83, m3y + 180, 78, 50)

    # M4 Bottom-Left
    m4y = 1080 - 42
    paste_2x(sd / "m4_panel_bg.png", 0, m4y - 16, 516, 58)
    left_icons = ["cmd_attackmove.png", "cmd_forceattack.png", "cmd_stop.png", "skill_deploy.png", "cmd_formation.png"]
    for i, ico in enumerate(left_icons):
        bx_i = 8 + i * 50
        paste_2x(sd / ("btn_active.png" if i == 0 else "btn_available.png"), bx_i, m4y + 5, 46, 32)
        if (sd / ico).exists():
            paste_2x(sd / ico, bx_i + 11, m4y + 9, 24, 24)
    # Divider line exactly at x=262
    ImageDraw.Draw(canvas).rectangle([262, m4y + 7, 264, m4y + 35], fill=pal.trim_accent + (255,))
    right_icons = ["stance_aggressive.png", "stance_guard.png", "stance_hold.png", "stance_evade.png"]
    for i, ico in enumerate(right_icons):
        bx_i = 272 + i * 52
        paste_2x(sd / ("btn_active.png" if i == 1 else "btn_available.png"), bx_i, m4y + 5, 48, 32)
        paste_2x(sd / ico, bx_i + 12, m4y + 9, 24, 24)

    out_p = PREVIEW_DIR / f"preview_{pal.key}_hud.png"
    canvas.save(out_p)
    return out_p


def main() -> None:
    import_ra3_shared_cursors_and_assets()
    for pal in PALETTES.values():
        generate_faction_skin(pal)
        p = compose_alignment_preview(pal)
        print(f"[HUD] Wrote 1:1 alignment preview -> {p}")


if __name__ == "__main__":
    main()
