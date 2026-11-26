#!/usr/bin/env python3
"""
CNC_V0 — Hardcore Modern Military Fortifications & Battlefield Scar Generator.
Builds realistic, gritty military obstacles & ground-scar decals matching modern
hardcore tactical RTS visual standards (Czech Hedgehogs, Concrete Dragon's Teeth,
Sandbag Emplacements, Brutalist Concrete Pillboxes, Artillery Shell Craters,
Armored Tank Track Ruts, and Gritty Industrial Mineral Quarry Patches) while
re-calibrating existing Poly Haven scanned props to desaturated military earth tones.
"""

from __future__ import annotations

import json
import math
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "Tools"))

import generate_ra2_props as gp
import fetch_cc0_3d_pack as f3d

BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
PROPS_MESH_DIR = BASE_PACK / "models" / "props"
PROPS_TEX_DIR = BASE_PACK / "textures" / "props"
MODELS_DIR = BASE_PACK / "models"
MATS_DIR = BASE_PACK / "materials"


def mb_to_part(slot: str, mb: gp.MeshBuilder):
    return (
        slot,
        np.array(mb.positions, dtype=np.float32),
        np.array(mb.normals, dtype=np.float32),
        np.array(mb.uvs, dtype=np.float32),
        np.array(mb.indices, dtype=np.uint32),
    )


def build_czech_hedgehog() -> None:
    """Authentic 3-axis crossed steel I-beam anti-tank obstacle (casts razor-sharp cross shadow)."""
    steel = gp.MeshBuilder()
    # 3 orthogonal steel girder beams tilted cleanly on 3 ground legs (classic Czech hedgehog tripod geometry)
    L = 1.05
    r = 0.085
    # Leg vectors meeting at center (0, 0.78, 0)
    c = (0.0, 0.78, 0.0)
    dirs = [
        (0.82, -0.78, 0.35),
        (-0.68, -0.78, 0.56),
        (-0.14, -0.78, -0.88),
    ]
    for dx, dy, dz in dirs:
        p0 = (c[0] - dx * L, max(0.0, c[1] - dy * L), c[2] - dz * L)
        p1 = (c[0] + dx * L, c[1] + dy * L, c[2] + dz * L)
        steel.add_strut(p0, p1, radius=r)
        # Flange cross-plate near ends
        steel.add_strut((p1[0] - 0.12, p1[1] + 0.06, p1[2]), (p1[0] + 0.12, p1[1] + 0.06, p1[2]), radius=0.045)
    # Central welded gusset block
    steel.add_box(0.0, 0.78, 0.0, 0.32, 0.32, 0.32, taper_top=1.0)
    f3d.export_glb_parts(PROPS_MESH_DIR / "prop_czech_hedgehog.glb", [mb_to_part("Steel", steel)])


def build_dragons_teeth() -> None:
    """Cluster of 3 weathered reinforced-concrete pyramidal anti-tank teeth (embedded cleanly without dirt discs)."""
    concrete = gp.MeshBuilder()
    offsets = [(-1.55, 0.0, 0.14, 1.05), (0.0, 0.0, -0.16, 1.15), (1.58, 0.0, 0.12, 1.00)]
    for ox, oy, oz, sc in offsets:
        concrete.add_box(ox, 0.45 * sc, oz, 1.05 * sc, 1.25 * sc, 1.05 * sc, taper_top=0.32)
        concrete.add_box(ox, 0.08 * sc, oz, 1.18 * sc, 0.34 * sc, 1.18 * sc, taper_top=0.88)
    f3d.export_glb_parts(
        PROPS_MESH_DIR / "prop_dragons_teeth.glb",
        [mb_to_part("Concrete", concrete)],
    )


def build_sandbag_wall() -> None:
    """Organic 4-course curved canvas sandbag fighting position (sunk cleanly into sand, zero clunky mud box)."""
    bags = gp.MeshBuilder()
    rng = np.random.default_rng(194406)

    for row in range(4):
        n_bags = 7 if row % 2 == 0 else 6
        y_row = 0.06 + row * 0.23
        for i in range(n_bags):
            t = (i + 0.5) / n_bags - 0.5
            bx = t * 4.55 + float(rng.uniform(-0.03, 0.03))
            bz = -0.38 * (t * t * 4.0) + float(rng.uniform(-0.04, 0.04))
            bw = 0.68 + float(rng.uniform(-0.04, 0.04))
            bd = 0.48 + float(rng.uniform(-0.03, 0.04))
            bh = 0.25 + float(rng.uniform(-0.02, 0.02))
            bags.add_box(bx, y_row, bz, bw, bh, bd, taper_top=0.82)
            if row < 2:
                bags.add_box(bx, y_row, bz + 0.44, bw * 0.96, bh, bd * 0.92, taper_top=0.82)

    f3d.export_glb_parts(
        PROPS_MESH_DIR / "prop_sandbag_wall.glb",
        [mb_to_part("Sandbag", bags)],
    )


def build_coastal_pillbox() -> None:
    """Sleek modern RA3-grade beveled reinforced-concrete coastal bunker (sunk cleanly into terrain, zero brown octagon rim!)."""
    concrete = gp.MeshBuilder()
    trim = gp.MeshBuilder()
    steel = gp.MeshBuilder()
    bags = gp.MeshBuilder()

    # Angled blast-resistant reinforced concrete casemate embedded 0.25m into ground
    concrete.add_box(0.0, 0.58, 0.0, 5.4, 1.65, 4.5, taper_top=0.88)
    # Recessed armored gun-slit aperture across seaward face (-Z)
    steel.add_box(0.0, 1.32, -0.08, 4.6, 0.44, 3.9, taper_top=1.0)
    for sx in (-2.05, 2.05):
        for sz in (-1.75, 1.75):
            concrete.add_box(sx, 1.36, sz, 0.85, 0.68, 0.85, taper_top=0.94)
    concrete.add_box(0.0, 1.36, 1.72, 3.5, 0.68, 0.88, taper_top=0.94)
    # Crisp beveled overhanging concrete command roof slab
    trim.add_box(0.0, 1.88, 0.0, 5.75, 0.48, 4.9, taper_top=0.92)
    trim.add_box(0.0, 2.20, 0.15, 3.6, 0.22, 3.0, taper_top=0.88)
    # Armored cupola hatch, vent louvre & modern comms radar mast
    steel.add_cone(-1.15, 2.28, 0.55, 0.62, 0.52, 0.32, sides=8, cap_top=True)
    steel.add_strut((1.45, 2.28, 0.85), (1.45, 3.95, 0.85), radius=0.045)
    steel.add_box(1.45, 3.55, 0.85, 0.68, 0.18, 0.18, taper_top=1.0)
    # Compact rooftop sandbag gun-shield along front edge
    for i in range(5):
        bx = -1.40 + i * 0.70
        bags.add_box(bx, 2.22, -1.98, 0.64, 0.22, 0.42, taper_top=0.82)

    f3d.export_glb_parts(
        PROPS_MESH_DIR / "prop_pillbox.glb",
        [mb_to_part("Concrete", concrete), mb_to_part("ConcreteTrim", trim), mb_to_part("Steel", steel), mb_to_part("Sandbag", bags)],
    )


def build_battlefield_decals() -> None:
    """Generates soft-feathered RGBA Shell Crater, Tank Track Ruts, and Gritty Industrial Ore Quarry decals."""
    PROPS_TEX_DIR.mkdir(parents=True, exist_ok=True)
    size = 512
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    u = (xx / (size - 1)) * 2.0 - 1.0
    v = (yy / (size - 1)) * 2.0 - 1.0
    r = np.hypot(u, v)
    ang = np.arctan2(v, u)
    rng = np.random.default_rng(194505)

    def make_fbm(res: int, seed_off: int) -> np.ndarray:
        r_loc = np.random.default_rng(seed_off)
        acc = np.zeros((res, res), dtype=np.float32)
        amp = 0.5
        for freq in (6, 14, 32, 64):
            g = (r_loc.random((freq, freq)) * 255).astype(np.uint8)
            up = np.asarray(Image.fromarray(g, mode="L").resize((res, res), Image.Resampling.BICUBIC), dtype=np.float32) / 255.0
            acc += up * amp
            amp *= 0.5
        return acc / 0.9375

    def height_to_normal(h: np.ndarray, strength: float = 4.0) -> Image.Image:
        dhdx = np.gradient(h, axis=1) * strength
        dhdy = np.gradient(h, axis=0) * strength
        nx, ny, nz = -dhdx, -dhdy, np.ones_like(h)
        inv_l = 1.0 / np.hypot(np.hypot(nx, ny), nz)
        arr = np.dstack([(nx * inv_l * 0.5 + 0.5) * 255, (ny * inv_l * 0.5 + 0.5) * 255, (nz * inv_l * 0.5 + 0.5) * 255])
        return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGB")

    def export_decal_quad(glb_name: str, slot_name: str, half_w: float, half_l: float, y_lift: float = 0.045) -> None:
        pos = np.array([[-half_w, y_lift, -half_l], [half_w, y_lift, -half_l], [half_w, y_lift, half_l], [-half_w, y_lift, half_l]], dtype=np.float32)
        nrm = np.tile(np.array([[0.0, 1.0, 0.0]], dtype=np.float32), (4, 1))
        uv = np.array([[0.0, 0.0], [1.0, 0.0], [1.0, 1.0], [0.0, 1.0]], dtype=np.float32)
        ind = np.array([0, 2, 1, 0, 3, 2], dtype=np.uint32)
        f3d.export_glb_parts(PROPS_MESH_DIR / glb_name, [(slot_name, pos, nrm, uv, ind)])

    # 1. Subtle Realistic Artillery Shell Crater Decal (soft scorched depression without black ink blotch)
    n_crat = make_fbm(size, 401)
    rays = 0.5 + 0.5 * np.sin(ang * 11.0 + n_crat * 5.0) * np.cos(ang * 7.0 - n_crat * 3.0)
    eff_r = r + (n_crat - 0.5) * 0.24 - rays * 0.12
    pit = np.clip((0.50 - eff_r) / 0.28, 0.0, 1.0)
    rim = np.exp(-((eff_r - 0.48) ** 2) / 0.025)
    scorch = np.clip((0.90 - eff_r) / 0.48, 0.0, 1.0)
    alpha_c = np.clip((scorch ** 1.45) * (0.58 + 0.28 * rays) * (0.72 + 0.28 * n_crat), 0.0, 0.68)
    alpha_c[r > 0.96] = 0.0

    cr_r = np.clip(64.0 + rim * 88.0 + n_crat * 32.0 - pit * 22.0, 34, 172)
    cr_g = np.clip(60.0 + rim * 80.0 + n_crat * 28.0 - pit * 20.0, 32, 160)
    cr_b = np.clip(52.0 + rim * 68.0 + n_crat * 24.0 - pit * 18.0, 28, 138)
    Image.fromarray(np.dstack([cr_r, cr_g, cr_b, alpha_c * 255.0]).astype(np.uint8), mode="RGBA").save(PROPS_TEX_DIR / "decal_crater_alb.png", optimize=True)
    h_crater = (rim * 0.85 - pit * 0.95 + n_crat * 0.25) * np.clip(alpha_c * 1.4, 0.0, 1.0)
    height_to_normal(h_crater, strength=6.0).save(PROPS_TEX_DIR / "decal_crater_nrm.png", optimize=True)
    export_decal_quad("prop_shell_crater.glb", "CraterDecal", 3.4, 3.4, y_lift=0.05)

    # 2. Subtle Sandy-Earth Tank Track Ruts (soft blended tread impressions, NOT harsh black railroad ties!)
    n_rut = make_fbm(size, 502)
    d_left = np.abs(u + 0.40 + (n_rut - 0.5) * 0.05)
    d_right = np.abs(u - 0.40 + (n_rut - 0.5) * 0.05)
    tread_band = np.maximum(np.clip((0.18 - d_left) / 0.07, 0.0, 1.0), np.clip((0.18 - d_right) / 0.07, 0.0, 1.0))
    v_fade = np.clip((0.92 - np.abs(v)) / 0.30, 0.0, 1.0)
    cleats = 0.72 + 0.28 * np.sin(v * 64.0 + np.abs(u) * 8.0)
    alpha_r = np.clip(tread_band * v_fade * (0.34 + 0.20 * n_rut) * cleats, 0.0, 0.44)
    alpha_r[np.abs(v) > 0.95] = 0.0
    rut_r = np.clip(108.0 + n_rut * 36.0 - cleats * 12.0, 62, 155)
    rut_g = np.clip(98.0 + n_rut * 32.0 - cleats * 11.0, 56, 144)
    rut_b = np.clip(82.0 + n_rut * 26.0 - cleats * 9.0, 48, 124)
    Image.fromarray(np.dstack([rut_r, rut_g, rut_b, alpha_r * 255.0]).astype(np.uint8), mode="RGBA").save(PROPS_TEX_DIR / "decal_track_ruts_alb.png", optimize=True)
    h_rut = -tread_band * cleats * v_fade * 0.65 + n_rut * 0.2
    height_to_normal(h_rut, strength=4.5).save(PROPS_TEX_DIR / "decal_track_ruts_nrm.png", optimize=True)
    export_decal_quad("prop_track_ruts.glb", "TrackDecal", 2.0, 5.8, y_lift=0.045)

    # 3. Overhaul Gold Ore Ground Decal from "bright yellow polka dots" -> Gritty Industrial Mineral Extraction Quarry Bed!
    n_ore = make_fbm(size, 603)
    eff_o = r + (n_ore - 0.5) * 0.32 + 0.07 * np.sin(ang * 5.0)
    a_ore = np.clip((0.86 - eff_o) / 0.38, 0.0, 1.0)
    a_ore = a_ore * a_ore * (3.0 - 2.0 * a_ore) * (0.68 + 0.32 * n_ore)
    a_ore[r > 0.96] = 0.0
    # Dark disturbed gravel earth with subtle bronze-amber metallic mineral veins (ZERO cartoon lemon yellow!)
    vein = np.clip((n_ore - 0.52) / 0.26, 0.0, 1.0)
    or_r = np.clip(74.0 + vein * 108.0 + (rng.random((size, size)) - 0.5) * 26.0, 35, 205)
    or_g = np.clip(66.0 + vein * 76.0 + (rng.random((size, size)) - 0.5) * 22.0, 32, 162)
    or_b = np.clip(54.0 + vein * 22.0 + (rng.random((size, size)) - 0.5) * 16.0, 26, 95)
    Image.fromarray(np.dstack([or_r, or_g, or_b, a_ore * 255.0]).astype(np.uint8), mode="RGBA").save(PROPS_TEX_DIR / "ra2_gold_decal_alb.png", optimize=True)
    height_to_normal((vein * 0.8 + n_ore * 0.4) * a_ore, strength=5.0).save(PROPS_TEX_DIR / "ra2_gold_decal_nrm.png", optimize=True)


def recalibrate_hardcore_military_materials_and_models() -> None:
    """Calibrates ALL prop materials to realistic desaturated modern military tones (zero cartoon white/red/yellow/lime)."""
    # Crisp Sunlit RA3-Readable Military Fortification & Decal MaterialSpecs
    f3d.register_mat(
        "mat_mil_gunmetal",
        {"albedo": "pack://textures/props/ph_barrier_02_alb.png", "normal": "pack://textures/props/ph_barrier_02_nrm.png", "orm": "pack://textures/props/ph_barrier_02_orm.png"},
        tint_hex="#848E99", rough_remap=(0.30, 0.58), metal_remap=(0.52, 0.65), ao_strength=0.68,
    )
    f3d.register_mat(
        "mat_mil_sandbag",
        {"albedo": "pack://textures/terrain/sand_alb.png", "normal": "pack://textures/terrain/sand_nrm.png", "orm": "pack://textures/terrain/sand_orm.png"},
        tint_hex="#CFC4A8", rough_remap=(0.68, 0.92), metal_remap=(0.0, 0.0), ao_strength=0.70,
    )
    f3d.register_mat(
        "mat_decal_shell_crater",
        {"albedo": "pack://textures/props/decal_crater_alb.png", "normal": "pack://textures/props/decal_crater_nrm.png"},
        tint_hex="#DCD6CC", rough_remap=(0.74, 0.92), alpha_cutoff=0.05, shader_profile="Decal",
    )
    f3d.register_mat(
        "mat_decal_track_ruts",
        {"albedo": "pack://textures/props/decal_track_ruts_alb.png", "normal": "pack://textures/props/decal_track_ruts_nrm.png"},
        tint_hex="#D2C8B6", rough_remap=(0.66, 0.90), alpha_cutoff=0.05, shader_profile="Decal",
    )

    # Re-calibrate ALL prop materials for bright, crisp, RA3 sunlit visual clarity (never gloomy black!)
    recal_tints = {
        "mat_prop_concrete_wall": ("#D4D1C9", (0.52, 0.86), (0.0, 0.0)),
        "mat_prop_concrete_trim": ("#E0DDD5", (0.48, 0.82), (0.0, 0.0)),
        "mat_prop_dark_steel": ("#8C96A2", (0.28, 0.56), (0.48, 0.60)),
        "mat_ph_barrel": ("#8E9684", (0.38, 0.72), (0.28, 0.45)),
        "mat_ph_mil_crate": ("#B2B89C", (0.52, 0.86), (0.0, 0.0)),
        "mat_ph_street_lamp": ("#A4AEB8", (0.28, 0.62), (0.38, 0.55)),
        "mat_ph_shrub": ("#8BB86E", (0.54, 0.86), (0.0, 0.0)),
        "mat_ph_cliff_rock": ("#C2BDB4", (0.56, 0.90), (0.0, 0.0)),
        "mat_ph_cliff_terrace": ("#BEB7AA", (0.56, 0.90), (0.0, 0.0)),
        "mat_ph_boulder": ("#C4BFB6", (0.54, 0.90), (0.0, 0.0)),
        "mat_decal_gold_ore": ("#E6CFA0", (0.48, 0.80), (0.22, 0.34)),
        "mat_prop_gold_ore": ("#F2C24C", (0.24, 0.46), (0.42, 0.56)),
    }
    for mat_id, (tint, rough, metal) in recal_tints.items():
        p = MATS_DIR / f"{mat_id}.mat.json"
        if p.exists():
            doc = json.loads(p.read_text(encoding="utf-8"))
            doc["pbr"]["albedoTintHex"] = tint
            doc["pbr"]["roughnessRemap"] = [rough[0], rough[1]]
            doc["pbr"]["metallicRemap"] = [metal[0], metal[1]]
            f3d.write_json(p, doc)

    wall_m = MODELS_DIR / "model_prop_concrete_wall.model.json"
    if wall_m.exists():
        doc = json.loads(wall_m.read_text(encoding="utf-8"))
        doc["transform"]["uniformScale"] = 1.22
        f3d.write_json(wall_m, doc)

    f3d.register_model("model_prop_czech_hedgehog", "prop_czech_hedgehog.glb", {"Steel": "mat_mil_gunmetal"}, scale=1.05)
    f3d.register_model("model_prop_dragons_teeth", "prop_dragons_teeth.glb", {"Concrete": "mat_prop_concrete_wall"}, scale=1.0)
    f3d.register_model("model_prop_sandbag_wall", "prop_sandbag_wall.glb", {"Sandbag": "mat_mil_sandbag"}, scale=1.05, cast_shadows=False)
    f3d.register_model("model_prop_pillbox", "prop_pillbox.glb", {"Concrete": "mat_prop_concrete_wall", "ConcreteTrim": "mat_prop_concrete_trim", "Steel": "mat_mil_gunmetal", "Sandbag": "mat_mil_sandbag"}, scale=1.0)
    f3d.register_model("model_prop_shell_crater", "prop_shell_crater.glb", {"CraterDecal": "mat_decal_shell_crater"}, scale=1.0, cast_shadows=False)
    f3d.register_model("model_prop_track_ruts", "prop_track_ruts.glb", {"TrackDecal": "mat_decal_track_ruts"}, scale=1.0, cast_shadows=False)


def main() -> int:
    print("=== Building Hardcore Modern Military Fortifications & Battlefield Scar Decals ===", flush=True)
    build_czech_hedgehog()
    build_dragons_teeth()
    build_sandbag_wall()
    build_coastal_pillbox()
    build_battlefield_decals()
    recalibrate_hardcore_military_materials_and_models()
    print("=== Done! 6 hardcore military props/decals created & all prop materials re-calibrated. ===", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
