#!/usr/bin/env python3
"""
CNC_V0 — Mature Hybrid RTS Map Generator (Scanned Heightmap Stamps + 3D Cliff/Prop Kits).
Combines real scanned eroded landscape stamps (ambientCG CC0 Terrain001) with structured
RTS stepped high-ground plateaus, smooth passable tactical ramps, feathered splatmaps,
and photogrammetry 3D cliffs, trees, shrubs, concrete barriers, streetlamps, and ore decals.
Zero Unity Editor / .meta dependency.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path

import numpy as np
from PIL import Image

REPO_ROOT = Path(__file__).resolve().parent.parent
MAPS_ROOT = REPO_ROOT / "ContentPacks" / "00_base" / "maps"
STAMP_PATH = REPO_ROOT / "Temp" / "cc0_3d_cache" / "terrain001_disp_1k.png"


def smoothstep(edge0: float, edge1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - edge0) / max(1e-5, edge1 - edge0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def value_noise_2d(w: int, h: int, freq: int, rng: np.random.Generator) -> np.ndarray:
    grid = rng.random((freq + 1, freq + 1), dtype=np.float32)
    ys = np.linspace(0, freq, h, endpoint=False)
    xs = np.linspace(0, freq, w, endpoint=False)
    x0 = np.floor(xs).astype(np.int32)
    y0 = np.floor(ys).astype(np.int32)
    fx = xs - x0
    fy = ys - y0
    fx = fx * fx * (3.0 - 2.0 * fx)
    fy = fy * fy * (3.0 - 2.0 * fy)

    v00 = grid[y0[:, None], x0[None, :]]
    v10 = grid[y0[:, None], (x0 + 1)[None, :]]
    v01 = grid[(y0 + 1)[:, None], x0[None, :]]
    v11 = grid[(y0 + 1)[:, None], (x0 + 1)[None, :]]
    top = v00 * (1.0 - fx[None, :]) + v10 * fx[None, :]
    bot = v01 * (1.0 - fx[None, :]) + v11 * fx[None, :]
    return top * (1.0 - fy[:, None]) + bot * fy[:, None]


def fbm_2d(w: int, h: int, seed: int, octaves: int = 4, base_freq: int = 4) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((h, w), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for o in range(octaves):
        acc += amp * value_noise_2d(w, h, base_freq * (2**o), rng)
        norm += amp
        amp *= 0.5
    return acc / max(1e-5, norm)


def load_scanned_terrain_stamp(grid_n: int, seed: int) -> np.ndarray:
    """Loads real scanned erosion heightmap (ambientCG Terrain001) with 180-deg RTS balance symmetry."""
    if STAMP_PATH.exists():
        img = Image.open(STAMP_PATH).convert("L")
        if seed % 2 == 1:
            img = img.transpose(Image.Transpose.ROTATE_90)
        arr = np.asarray(img.resize((grid_n, grid_n), Image.Resampling.BICUBIC), dtype=np.float32) / 255.0
        # 180-deg rotational symmetry for fair 1v1 RTS terrain
        sym = 0.5 * (arr + arr[::-1, ::-1])
        sym = (sym - sym.min()) / max(1e-4, float(sym.max() - sym.min()))
        return sym
    return fbm_2d(grid_n, grid_n, seed, octaves=5, base_freq=4)


def dist_to_segment(px: np.ndarray, pz: np.ndarray, x0: float, z0: float, x1: float, z1: float) -> np.ndarray:
    dx, dz = x1 - x0, z1 - z0
    len_sq = dx * dx + dz * dz
    if len_sq < 1e-6:
        return np.hypot(px - x0, pz - z0)
    t = np.clip(((px - x0) * dx + (pz - z0) * dz) / len_sq, 0.0, 1.0)
    qx = x0 + t * dx
    qz = z0 + t * dz
    return np.hypot(px - qx, pz - qz)


def flatten_plateau(height: np.ndarray, wx: np.ndarray, wz: np.ndarray, cx: float, cz: float, inner_r: float, outer_r: float, target_h: float) -> np.ndarray:
    d = np.hypot(wx - cx, wz - cz)
    blend = 1.0 - smoothstep(inner_r, outer_r, d)
    return height * (1.0 - blend) + target_h * blend


def carve_ramp(height: np.ndarray, wx: np.ndarray, wz: np.ndarray, x0: float, z0: float, h0: float, x1: float, z1: float, h1: float, half_width: float, feather: float = 4.5) -> np.ndarray:
    """Carves a smooth, guaranteed-passable RTS tactical ramp between two elevation tiers."""
    dx, dz = x1 - x0, z1 - z0
    len_sq = max(1e-5, dx * dx + dz * dz)
    t = np.clip(((wx - x0) * dx + (wz - z0) * dz) / len_sq, 0.0, 1.0)
    proj_x = x0 + t * dx
    proj_z = z0 + t * dz
    perp_d = np.hypot(wx - proj_x, wz - proj_z)
    ramp_h = h0 + (h1 - h0) * (t * t * (3.0 - 2.0 * t))
    w = 1.0 - smoothstep(half_width, half_width + feather, perp_d)
    # Taper ramp influence cleanly past endpoints
    raw_t = ((wx - x0) * dx + (wz - z0) * dz) / len_sq
    end_w = (1.0 - smoothstep(1.0, 1.18, raw_t)) * smoothstep(-0.18, 0.0, raw_t)
    blend = w * end_w
    return height * (1.0 - blend) + ramp_h * blend


def bake_nav_bytes(
    heights: np.ndarray,
    cell_size: float,
    width_m: float,
    height_m: float,
    border_m: float,
    has_water: bool,
    water_level: float,
    ford_depth: float,
    naval_depth: float,
    blocked_mask: np.ndarray | None = None,
) -> bytes:
    gh, gw = heights.shape
    out = bytearray(gw * gh * 2)
    half_w = width_m * 0.5
    half_h = height_m * 0.5
    for z in range(gh):
        wz = -half_h + (z + 0.5) * cell_size
        for x in range(gw):
            wx = -half_w + (x + 0.5) * cell_size
            idx = z * gw + x
            if wx < -half_w + border_m or wx > half_w - border_m or wz < -half_h + border_m or wz > half_h - border_m:
                flags = 0
            elif blocked_mask is not None and bool(blocked_mask[z, x]):
                flags = (1 << 5) | (1 << 6)
            else:
                xm = max(0, x - 1)
                xp = min(gw - 1, x + 1)
                zm = max(0, z - 1)
                zp = min(gh - 1, z + 1)
                dhdx = (float(heights[z, xp]) - float(heights[z, xm])) / max(cell_size, (xp - xm) * cell_size)
                dhdz = (float(heights[zp, x]) - float(heights[zm, x])) / max(cell_size, (zp - zm) * cell_size)
                slope_deg = math.degrees(math.atan(math.hypot(dhdx, dhdz)))
                h_val = float(heights[z, x])
                depth = (water_level - h_val) if has_water else -999.0

                if slope_deg > 26.0:
                    flags = (1 << 5) | (1 << 6)
                elif depth <= 0.0:
                    flags = (1 << 0) | (1 << 2)
                    flags |= (1 << 3) if slope_deg <= 12.0 else (1 << 7)
                elif depth <= ford_depth:
                    flags = (1 << 0) | (1 << 2)
                elif depth < naval_depth:
                    flags = 1 << 2
                else:
                    flags = (1 << 1) | (1 << 2) | (1 << 4)
            out[idx * 2] = flags & 0xFF
            out[idx * 2 + 1] = 0
    return bytes(out)


def generate_map(
    map_id: str,
    display_name: str,
    biome_id: str,
    archetype: str,
    seed: int = 101,
    size_m: float = 256.0,
    cell_size_m: float = 4.0,
    water_level: float = 4.0,
    min_elev: float = 0.0,
    max_elev: float = 24.0,
) -> Path:
    if archetype in ("ra2_diamond_arena", "coastal_beachhead", "winter_village_pass"):
        cell_size_m = 2.0
    if archetype in ("coastal_beachhead", "ra2_diamond_arena"):
        max_elev = 28.0
    grid_n = max(16, int(round(size_m / cell_size_m)))
    splat_n = 512 if archetype in ("ra2_diamond_arena", "coastal_beachhead", "winter_village_pass") else 256
    chunk_size_m = 32.0 if archetype in ("ra2_diamond_arena", "coastal_beachhead", "winter_village_pass") else 64.0
    half = size_m * 0.5

    xs = np.linspace(-half + cell_size_m * 0.5, half - cell_size_m * 0.5, grid_n, dtype=np.float32)
    zs = np.linspace(-half + cell_size_m * 0.5, half - cell_size_m * 0.5, grid_n, dtype=np.float32)
    wx, wz = np.meshgrid(xs, zs)

    scan_stamp = load_scanned_terrain_stamp(grid_n, seed)
    noise_lo = fbm_2d(grid_n, grid_n, seed, octaves=4, base_freq=3)
    noise_hi = fbm_2d(grid_n, grid_n, seed + 77, octaves=3, base_freq=8)
    sym_lo = 0.5 * (noise_lo + noise_lo[::-1, ::-1])
    sym_hi = 0.5 * (noise_hi + noise_hi[::-1, ::-1])

    has_water = True
    roads = []
    extra_ore_nodes = []
    placed_props = []
    blocked_mask = None

    def add_prop(model_id: str, x: float, z: float, yaw: float = 0.0, scale: float = 1.0) -> None:
        placed_props.append({
            "modelId": model_id,
            "position": [round(float(x), 2), 0.0, round(float(z), 2)],
            "yawDeg": round(float(yaw), 1),
            "scale": round(float(scale), 2),
        })

    def add_wall_span(x0: float, z0: float, x1: float, z1: float, seg_len: float = 11.4, scale: float = 1.0) -> None:
        dx, dz = x1 - x0, z1 - z0
        dist = math.hypot(dx, dz)
        if dist < 2.0:
            return
        yaw = 0.0 if abs(dx) >= abs(dz) else 90.0
        n = max(1, int(round(dist / (seg_len * scale))))
        for i in range(n):
            t = (i + 0.5) / n
            add_prop("model_prop_concrete_wall", x0 + dx * t, z0 + dz * t, yaw=yaw, scale=scale)

    if archetype == "ra2_diamond_arena":
        # =====================================================================
        # Mature RA2 Classic 4-Corner High-Ground & Rich-Ore Citadel Battlefield:
        # 1. Valley tactical floor (~7.6m) with real scanned erosion detail
        # 2. Four elevated flat Corner Base Plateaus (11.2m high ground, +3.6m cliff step!)
        #    rimmed by real photogrammetry 3D rock cliffs + wide passable tactical ramps!
        # 3. Raised Central Rich-Ore Citadel (8.6m) with scanned concrete defense barriers,
        #    industrial streetlamps, military crates/barrels, twin Oil Derricks, and
        #    soft-feathered golden Ore Ground Decals!
        # 4. Real scanned eroded mountain foothills around the outer perimeter (>104m)
        #    clothed in alpha-cutout pine trees, shrubs, and mossy boulders!
        # =====================================================================
        has_water = False
        water_level = -2.0
        ax = np.abs(wx)
        az = np.abs(wz)
        cheb = np.maximum(ax, az)

        # Base valley floor with subtle scanned erosion texture
        heights = 7.6 + (scan_stamp - 0.45) * 0.95 + (sym_hi - 0.5) * 0.18

        # 4 Stepped High-Ground Corner Base Plateaus (|x| in [56..102], |z| in [56..102] -> 13.5m crisp +6m cliff step!)
        plat_x = smoothstep(54.0, 58.5, ax) * (1.0 - smoothstep(101.0, 106.0, ax))
        plat_z = smoothstep(54.0, 58.5, az) * (1.0 - smoothstep(101.0, 106.0, az))
        corner_mesa = plat_x * plat_z
        heights = heights * (1.0 - corner_mesa) + (13.5 + (sym_lo - 0.5) * 0.16) * corner_mesa

        # Side expansion terraces (4 side yards along X/Z mid-wings: flat at 8.2m)
        side_wing = (
            smoothstep(60.0, 65.0, cheb) * (1.0 - smoothstep(99.0, 104.0, cheb))
            * (1.0 - smoothstep(38.0, 44.0, np.minimum(ax, az)))
            * smoothstep(13.0, 17.5, np.minimum(ax, az))
        )
        heights = heights * (1.0 - side_wing * 0.85) + 8.1 * (side_wing * 0.85)

        # Central Rich-Ore Citadel gently raised platform (8.5m razor-flat)
        center_plat = 1.0 - smoothstep(42.0, 48.0, cheb)
        heights = heights * (1.0 - center_plat) + 8.5 * center_plat

        # Outer Perimeter Eroded Mountain Foothills from real scanned ambientCG Terrain001!
        outer_rim = smoothstep(103.5, 122.0, cheb)
        heights += outer_rim * (2.4 + scan_stamp * 8.8)

        # Carve 8 wide, smooth tactical Ramps (2 per corner plateau!) so tanks & harvesters roll smoothly up/down!
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                heights = carve_ramp(heights, wx, wz, sx * 65.0, sz * 65.0, 13.5, sx * 48.0, sz * 48.0, 7.8, half_width=8.5, feather=4.5)
                heights = carve_ramp(heights, wx, wz, sx * 80.0, sz * 62.0, 13.5, sx * 80.0, sz * 46.0, 7.9, half_width=7.5, feather=4.0)
                heights = carve_ramp(heights, wx, wz, sx * 62.0, sz * 80.0, 13.5, sx * 46.0, sz * 80.0, 7.9, half_width=7.5, feather=4.0)

        # Navigation blockers strictly under scanned concrete walls & central derricks
        inner_gate = (ax <= 13.5) | (az <= 13.5)
        inner_wall_nav = (cheb >= 44.5) & (cheb <= 47.5) & (~inner_gate)
        derrick_nav = (ax <= 3.5) & ((np.abs(wz + 6.0) <= 3.5) | (np.abs(wz - 6.0) <= 3.5))
        blocked_mask = inner_wall_nav | derrick_nav

        # --- Place Photogrammetry 3D Cliffs along the 4 High-Ground Plateau Ledges (avoiding ramps!) ---
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                # Cliff ledges along |z| = 55.5 for |x| in [68..72] & [90..98], and mirrored on |x| = 55.5
                for pos_along in (69.5, 91.5, 98.0):
                    yaw_z = 0.0 if sz < 0 else 180.0
                    yaw_x = 90.0 if sx < 0 else 270.0
                    add_prop("model_prop_cliff_face", sx * pos_along, sz * 55.2, yaw=yaw_z, scale=1.08)
                    add_prop("model_prop_cliff_face", sx * 55.2, sz * pos_along, yaw=yaw_x, scale=1.08)
                # Outer dramatic terraced rock cliff behind each corner base
                add_prop("model_prop_cliff_terrace", sx * 107.0, sz * 82.0, yaw=(90.0 if sx > 0 else 270.0), scale=1.15)
                add_prop("model_prop_cliff_terrace", sx * 82.0, sz * 107.0, yaw=(180.0 if sz > 0 else 0.0), scale=1.15)

        # --- Replace Warcraft-style white towers with Hardcore Pillboxes, Weathered Barriers, Hedgehogs & Sandbags ---
        for sx in (-46.0, 46.0):
            for sz in (-46.0, 46.0):
                add_prop("model_prop_pillbox", sx, sz, yaw=(45.0 if sx * sz > 0 else 135.0), scale=1.0)
        for s in (-46.0, 46.0):
            for g in (-14.0, 14.0):
                add_prop("model_prop_wall_bastion", g, s, scale=0.72)
                add_prop("model_prop_wall_bastion", s, g, scale=0.72)
                sgn = 1.0 if s > 0 else -1.0
                add_prop("model_prop_sandbag_wall", g * 0.85, s + sgn * 3.8, yaw=(0.0 if s > 0 else 180.0), scale=1.0)
                add_prop("model_prop_czech_hedgehog", g * 0.58, s + sgn * 5.2, yaw=25.0, scale=1.0)
                add_prop("model_prop_street_lamp", g * 1.05, s + sgn * 2.5, yaw=(0.0 if s > 0 else 180.0), scale=1.05)
            add_wall_span(-42.0, s, -17.0, s, seg_len=7.4)
            add_wall_span(17.0, s, 42.0, s, seg_len=7.4)
            add_wall_span(s, -42.0, s, -17.0, seg_len=7.4)
            add_wall_span(s, 17.0, s, 42.0, seg_len=7.4)

        # Battlefield scars: Shell Craters & Armored Tank Track Ruts along convoy routes & approaches!
        for cx_cr, cz_cr, sc_cr in [
            (-32.0, -56.0, 1.0), (28.0, -50.0, 0.9), (-52.0, 24.0, 1.1), (54.0, -28.0, 0.95),
            (-18.0, 56.0, 1.05), (36.0, 52.0, 0.85), (0.0, -34.0, 1.0), (0.0, 34.0, 1.0),
            (-36.0, 0.0, 0.9), (36.0, 0.0, 0.9), (-62.0, -44.0, 1.1), (62.0, 44.0, 1.1),
        ]:
            add_prop("model_prop_shell_crater", cx_cr, cz_cr, yaw=(cx_cr * 7.0) % 360.0, scale=sc_cr)
        for rx, rz, ry in [
            (-64.0, -64.0, 45.0), (-56.0, -56.0, 45.0), (64.0, 64.0, 45.0), (56.0, 56.0, 45.0),
            (-64.0, 64.0, 135.0), (64.0, -64.0, 135.0), (0.0, -48.0, 0.0), (0.0, 48.0, 0.0),
            (-48.0, 0.0, 90.0), (48.0, 0.0, 90.0),
        ]:
            add_prop("model_prop_track_ruts", rx, rz, yaw=ry, scale=1.15)
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                add_prop("model_prop_dragons_teeth", sx * 48.0, sz * 32.0, yaw=90.0, scale=1.0)
                add_prop("model_prop_dragons_teeth", sx * 32.0, sz * 48.0, yaw=0.0, scale=1.0)

        # --- Central Tech Oil Derricks + Scanned Military Supply Props ---
        add_prop("model_prop_tech_derrick", 0.0, -6.2, yaw=0.0, scale=1.05)
        add_prop("model_prop_tech_derrick", 0.0, 6.2, yaw=180.0, scale=1.05)
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                add_prop("model_prop_mil_crate", sx * 8.5, sz * 8.5, yaw=35.0 * sx, scale=1.5)
                add_prop("model_prop_fuel_barrel", sx * 9.8, sz * 7.4, yaw=0.0, scale=1.25)
                add_prop("model_prop_street_lamp", sx * 12.5, sz * 12.5, yaw=45.0, scale=1.15)
                # Base entrance streetlamp & supply crates on the 4 corner high-ground plateaus
                add_prop("model_prop_street_lamp", sx * 66.0, sz * 60.0, yaw=45.0, scale=1.15)
                add_prop("model_prop_mil_crate", sx * 68.2, sz * 59.5, yaw=15.0, scale=1.45)
                add_prop("model_prop_fuel_barrel", sx * 69.4, sz * 60.4, yaw=0.0, scale=1.2)

        # --- Feathered Gold Ore Decals + Rich-Ore Drill Spires (Zero brown mud-pies!) ---
        drill_coords = [
            (-68.0, -90.0), (68.0, 90.0), (-68.0, 90.0), (68.0, -90.0),
            (-23.0, 0.0), (23.0, 0.0), (0.0, -23.0), (0.0, 23.0),
        ]
        for idx_d, (dx_o, dz_o) in enumerate(drill_coords):
            add_prop("model_prop_ore_drill", dx_o, dz_o, yaw=(idx_d * 45.0) % 360.0, scale=1.0)

        center_ore_coords = [
            (-23.0, -22.0), (23.0, -22.0), (-23.0, 22.0), (23.0, 22.0),
            (-23.0, -11.0), (-23.0, 11.0), (23.0, -11.0), (23.0, 11.0),
            (-11.0, -23.0), (11.0, -23.0), (-11.0, 23.0), (11.0, 23.0),
        ]
        for idx_o, (ox, oz) in enumerate(center_ore_coords):
            add_prop("model_prop_gold_ore", ox, oz, yaw=(idx_o * 37.0) % 360.0, scale=1.12)

        base_ore_offsets = [(-59.0, -92.0), (-78.0, -93.0), (-92.0, -70.0), (-92.0, -59.0)]
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                for idx_b, (ox, oz) in enumerate(base_ore_offsets):
                    add_prop("model_prop_gold_ore", sx * ox, sz * oz, yaw=(idx_b * 53.0 + sx * 20.0) % 360.0, scale=1.05)

        # --- Photoreal Alpha-Cutout Pine Groves, Botanical Shrubs & Scanned Boulders ---
        pine_rng = np.random.default_rng(seed + 909)
        grove_centers = [
            (-112.0, -112.0), (112.0, 112.0), (-112.0, 112.0), (112.0, -112.0),
            (-114.0, -40.0), (-114.0, 40.0), (114.0, -40.0), (114.0, 40.0),
            (-40.0, -114.0), (40.0, -114.0), (-40.0, 114.0), (40.0, 114.0),
            (-114.0, 0.0), (114.0, 0.0), (0.0, -114.0), (0.0, 114.0),
            (-36.0, -78.0), (36.0, 78.0), (-78.0, 36.0), (78.0, -36.0),
            (36.0, -78.0), (-36.0, 78.0), (78.0, 36.0), (-78.0, -36.0),
        ]
        for g_idx, (gcx, gcz) in enumerate(grove_centers):
            # Companion botanical shrub & scanned boulder in each grove (trees are authored via B2 native Unity Terrain!).
            add_prop("model_prop_shrub", gcx + float(pine_rng.uniform(-2.5, 2.5)), gcz + float(pine_rng.uniform(-2.5, 2.5)), yaw=float(pine_rng.uniform(0, 360)), scale=float(pine_rng.uniform(0.95, 1.45)))
            if g_idx % 2 == 0:
                add_prop("model_prop_boulder", gcx + float(pine_rng.uniform(-3.5, 3.5)), gcz + float(pine_rng.uniform(-3.5, 3.5)), yaw=float(pine_rng.uniform(0, 360)), scale=float(pine_rng.uniform(0.9, 1.5)))

        # Spawn in SW & NE elevated high-ground corner plateaus!
        sp1 = (-80.0, -80.0)
        sp2 = (80.0, 80.0)
        ore1 = (-68.0, -90.0)
        ore2 = (68.0, 90.0)
        extra_ore_nodes = [
            {"id": "ore_nw", "entityId": "ore_node", "positionXZ": [-68.0, 90.0]},
            {"id": "ore_se", "entityId": "ore_node", "positionXZ": [68.0, -90.0]},
            {"id": "ore_center_w", "entityId": "ore_node", "positionXZ": [-23.0, 0.0]},
            {"id": "ore_center_e", "entityId": "ore_node", "positionXZ": [23.0, 0.0]},
            {"id": "ore_center_n", "entityId": "ore_node", "positionXZ": [0.0, 23.0]},
            {"id": "ore_center_s", "entityId": "ore_node", "positionXZ": [0.0, -23.0]},
        ]
        roads = [
            {"id": "ring_road_south", "fxId": "decal_asphalt_road", "widthMeters": 6.8, "pointsXZ": [[-52.0, -52.0], [52.0, -52.0]]},
            {"id": "ring_road_north", "fxId": "decal_asphalt_road", "widthMeters": 6.8, "pointsXZ": [[-52.0, 52.0], [52.0, 52.0]]},
            {"id": "ring_road_west", "fxId": "decal_asphalt_road", "widthMeters": 6.8, "pointsXZ": [[-52.0, -52.0], [-52.0, 52.0]]},
            {"id": "ring_road_east", "fxId": "decal_asphalt_road", "widthMeters": 6.8, "pointsXZ": [[52.0, -52.0], [52.0, 52.0]]},
            {"id": "ramp_sw", "fxId": "decal_asphalt_road", "widthMeters": 6.2, "pointsXZ": [[-72.0, -72.0], [-52.0, -52.0]]},
            {"id": "ramp_ne", "fxId": "decal_asphalt_road", "widthMeters": 6.2, "pointsXZ": [[72.0, 72.0], [52.0, 52.0]]},
            {"id": "ramp_nw", "fxId": "decal_asphalt_road", "widthMeters": 6.2, "pointsXZ": [[-72.0, 72.0], [-52.0, 52.0]]},
            {"id": "ramp_se", "fxId": "decal_asphalt_road", "widthMeters": 6.2, "pointsXZ": [[72.0, -72.0], [52.0, -52.0]]},
        ]
        zones = [
            {"id": "base_sw", "label": "西南高地主基地", "centerXZ": list(sp1), "radius": 28.0, "elevationTag": "HighGround"},
            {"id": "base_nw", "label": "西北高地副基地", "centerXZ": [-80.0, 80.0], "radius": 28.0, "elevationTag": "HighGround"},
            {"id": "center_plaza", "label": "中央富矿油井广场", "centerXZ": [0.0, 0.0], "radius": 36.0, "elevationTag": "Chokepoint"},
            {"id": "base_se", "label": "东南高地副基地", "centerXZ": [80.0, -80.0], "radius": 28.0, "elevationTag": "HighGround"},
            {"id": "base_ne", "label": "东北高地主基地", "centerXZ": list(sp2), "radius": 28.0, "elevationTag": "HighGround"},
        ]

    elif archetype == "coastal_beachhead":
        # =====================================================================
        # Red Alert 3 Grand-View 3-Tier Stepped Cliff Coastal Battlefield:
        #   Tier 1 (0.4m .. 5.2m): Crystal Sapphire-Teal Sea + White Surf + Landing Beach
        #   CLIFF WALL 1 (+7.2m steep ~48° rocky sea bluff!) with 3 wide tactical Ramps
        #   Tier 2 (12.5m flat): Wide Elevated Command Plateau (NW Base, SE Base, Oil Ridge, Highway)
        #   CLIFF WALL 2 (+8.5m steep ~50° mountain scarp!) reinforced with embedded 3D cliffs
        #   Tier 3 (21.0m .. 25.5m): Sunlit Evergreen Pine Forest Highland Ridge!
        # =====================================================================
        inv_s2 = 0.70710678
        along_axis = (wx - wz) * inv_s2
        shore_curve = np.sin(along_axis * 0.036) * 7.5 + (sym_lo - 0.5) * 9.0
        shore_axis = (wx + wz) * inv_s2 + shore_curve

        # Tier 1: Sea bed -> gentle surf slope -> flat sunlit landing beach (4.8m..5.3m)
        sea_rise = smoothstep(-52.0, -14.0, shore_axis)
        beach_base = 0.4 + sea_rise * 4.8 + smoothstep(-14.0, 8.0, shore_axis) * 0.45

        # CLIFF WALL 1 (+7.2m crisp steep rock bluff from shore_axis +8 to +15 -> ~48 deg slope!)
        tier2_step = smoothstep(7.5, 14.8, shore_axis)
        heights = beach_base + tier2_step * 7.2 + (sym_lo - 0.5) * 0.35 * tier2_step

        # CLIFF WALL 2 (+8.5m steep mountain scarp from shore_axis +66 to +74 -> ~50 deg slope!)
        tier3_step = smoothstep(66.0, 74.5, shore_axis)
        heights += tier3_step * (8.5 + scan_stamp * 4.2)

        def coast_pt(along: float, inland: float) -> tuple[float, float]:
            return (along * inv_s2 + inland * inv_s2, -along * inv_s2 + inland * inv_s2)

        # Carve 3 wide, unmistakable, smooth ~11° tactical Ramps right through Cliff Wall 1!
        for ramp_along in (-48.0, 0.0, 48.0):
            rx0, rz0 = coast_pt(ramp_along, -4.0)
            rx1, rz1 = coast_pt(ramp_along, 24.0)
            heights = carve_ramp(heights, wx, wz, rx0, rz0, 5.1, rx1, rz1, 12.5, half_width=7.8, feather=3.5)

        # Carve 2 mountain pass notches partially into Cliff Wall 2 for scenic flanking overlooks
        for pass_along in (-30.0, 30.0):
            px0, pz0 = coast_pt(pass_along, 56.0)
            px1, pz1 = coast_pt(pass_along, 82.0)
            heights = carve_ramp(heights, wx, wz, px0, pz0, 12.5, px1, pz1, 21.2, half_width=7.0, feather=3.5)

        # Flat buildable command bases on Tier-2 Plateau overlooking the entire sea & beachhead!
        sp1 = coast_pt(-46.0, 38.0)   # NW Elevated Base Plateau (~-6, 59 -> wait: along=-46, inland=38 -> x=-5.6, z=59.4)
        sp2 = coast_pt(46.0, 38.0)    # SE Elevated Base Plateau (x=59.4, z=-5.6)
        ore1 = coast_pt(-68.0, 46.0)
        ore2 = coast_pt(68.0, 46.0)
        oil_center = coast_pt(0.0, 42.0)

        heights = flatten_plateau(heights, wx, wz, sp1[0], sp1[1], 16.0, 25.0, 12.5)
        heights = flatten_plateau(heights, wx, wz, sp2[0], sp2[1], 16.0, 25.0, 12.5)
        heights = flatten_plateau(heights, wx, wz, oil_center[0], oil_center[1], 14.0, 22.0, 12.5)

        def sample_h(px: float, pz: float) -> float:
            ix = int(np.clip((px + half) / cell_size_m, 0, grid_n - 1))
            iz = int(np.clip((pz + half) / cell_size_m, 0, grid_n - 1))
            return float(heights[iz, ix])

        rng_c = np.random.default_rng(seed + 4406)

        # 1. Tier-1 Beach Fortifications: Czech Hedgehogs & Dragon's Teeth along the surf & landing coves
        for along in np.linspace(-88.0, 88.0, 20):
            for offset_inland in (-14.5, -7.5):
                px, pz = coast_pt(along + float(rng_c.uniform(-2.0, 2.0)), offset_inland + float(rng_c.uniform(-1.6, 1.6)))
                h_loc = sample_h(px, pz)
                if 3.8 <= h_loc <= 5.6 and abs(px) < 114.0 and abs(pz) < 114.0:
                    add_prop("model_prop_czech_hedgehog", px, pz, yaw=float(rng_c.uniform(0, 360)), scale=float(rng_c.uniform(0.95, 1.18)))

        for along in np.linspace(-80.0, 80.0, 14):
            if abs(along) < 10.0 or abs(along + 48.0) < 10.0 or abs(along - 48.0) < 10.0:
                continue  # Leave the 3 ramp approaches cleanly open!
            px, pz = coast_pt(along, -0.5 + float(rng_c.uniform(-1.5, 1.5)))
            if 4.4 <= sample_h(px, pz) <= 6.2 and abs(px) < 110.0 and abs(pz) < 110.0:
                add_prop("model_prop_dragons_teeth", px, pz, yaw=45.0 + float(rng_c.uniform(-8, 8)), scale=1.05)

        # 2. Tier-2 Cliff-Rim Concrete Pillboxes & Curved Sandbag Nests commanding the 3 Beach Ramps!
        rim_forts = [
            (-64.0, 19.5, 215.0, 1.04),
            (-22.0, 18.5, 228.0, 1.02),
            (22.0, 18.5, 220.0, 1.02),
            (64.0, 19.5, 232.0, 1.04),
        ]
        for along, inland_b, yaw_b, sc_b in rim_forts:
            px, pz = coast_pt(along, inland_b)
            if abs(px) < 108.0 and abs(pz) < 108.0:
                add_prop("model_prop_pillbox", px, pz, yaw=yaw_b, scale=sc_b)
                sx1, sz1 = coast_pt(along - 6.0, inland_b - 1.5)
                sx2, sz2 = coast_pt(along + 6.0, inland_b - 1.5)
                add_prop("model_prop_sandbag_wall", sx1, sz1, yaw=yaw_b + 14.0, scale=1.0)
                add_prop("model_prop_sandbag_wall", sx2, sz2, yaw=yaw_b - 14.0, scale=1.0)
                cx_s, cz_s = coast_pt(along + 3.6, inland_b + 3.6)
                add_prop("model_prop_mil_crate", cx_s, cz_s, yaw=float(rng_c.uniform(0, 90)), scale=1.45)
                bx_s, bz_s = coast_pt(along - 3.4, inland_b + 3.6)
                add_prop("model_prop_fuel_barrel", bx_s, bz_s, yaw=0.0, scale=1.2)

        # 3. Subtle Artillery Craters on beach + light tank tracks ascending the 3 carved ramps
        for along, inland, sc_cr in [
            (-52.0, -3.0, 0.95), (-28.0, 2.0, 1.05), (-6.0, -4.0, 0.92),
            (18.0, 2.5, 1.02), (44.0, -3.5, 0.95), (4.0, 28.0, 0.92),
        ]:
            px, pz = coast_pt(along, inland)
            if sample_h(px, pz) >= 4.4:
                add_prop("model_prop_shell_crater", px, pz, yaw=float(rng_c.uniform(0, 360)), scale=sc_cr)

        for ramp_along in (-48.0, 0.0, 48.0):
            for inland in (-3.0, 8.0):
                px, pz = coast_pt(ramp_along, inland)
                add_prop("model_prop_track_ruts", px, pz, yaw=45.0, scale=1.05)

        # 4. Tier-2 Tech Oil Derrick Depot, Ore Drills, Concrete Barriers & Streetlamps
        add_prop("model_prop_tech_derrick", oil_center[0], oil_center[1], yaw=225.0, scale=1.12)
        add_prop("model_prop_ore_drill", ore1[0], ore1[1], yaw=45.0, scale=1.05)
        add_prop("model_prop_ore_drill", ore2[0], ore2[1], yaw=225.0, scale=1.05)
        for ox, oz in [
            coast_pt(-74.0, 50.0), coast_pt(-62.0, 52.0),
            coast_pt(74.0, 50.0), coast_pt(62.0, 52.0),
            coast_pt(-8.0, 48.0), coast_pt(8.0, 48.0),
        ]:
            add_prop("model_prop_gold_ore", ox, oz, yaw=float(rng_c.uniform(0, 360)), scale=1.05)
        for along_w, inland_w in [(-14.0, 34.0), (14.0, 34.0)]:
            bx, bz = coast_pt(along_w, inland_w)
            add_prop("model_prop_concrete_wall", bx, bz, yaw=135.0, scale=1.0)
            add_prop("model_prop_street_lamp", bx + 2.8, bz + 2.8, yaw=135.0, scale=1.12)

        # 5. Scanned Photogrammetry 3D Rock Cliffs EMBEDDED RIGHT INTO Cliff Wall 1 & Cliff Wall 2 (Zero loose potatoes on flat grass!)
        for along_c in (-84.0, -32.0, -16.0, 16.0, 32.0, 84.0):
            px, pz = coast_pt(along_c, 10.5)
            if abs(px) < 116.0 and abs(pz) < 116.0:
                add_prop("model_prop_cliff_face", px, pz, yaw=225.0 + float(rng_c.uniform(-12, 12)), scale=1.22)
        for along_c in (-76.0, -52.0, -10.0, 10.0, 52.0, 76.0):
            px, pz = coast_pt(along_c, 70.0)
            if abs(px) < 116.0 and abs(pz) < 116.0:
                add_prop("model_prop_cliff_terrace", px, pz, yaw=225.0 + float(rng_c.uniform(-14, 14)), scale=1.35)

        # 6. Highland shrubs & coastal boulders framing Tier-3 flanks (trees are painted natively in Unity Terrain B2 mode!)
        for along in np.linspace(-92.0, 92.0, 10):
            gcx, gcz = coast_pt(along + float(rng_c.uniform(-4, 4)), 88.0 + float(rng_c.uniform(-4, 4)))
            if abs(gcx) < 118.0 and abs(gcz) < 118.0:
                add_prop("model_prop_shrub", gcx, gcz, yaw=float(rng_c.uniform(0, 360)), scale=float(rng_c.uniform(1.1, 1.5)))

        extra_ore_nodes = [
            {"id": "ore_center_depot", "entityId": "ore_node", "positionXZ": [round(oil_center[0], 1), round(oil_center[1], 1)]},
        ]
        # Continuous Tier-2 plateau highway cleanly connecting NW Base <-> Central Oil Ridge <-> SE Base + 3 ramp spurs!
        r_nw = coast_pt(-46.0, 34.0)
        r_c = coast_pt(0.0, 32.0)
        r_se = coast_pt(46.0, 34.0)
        b_c = coast_pt(0.0, 2.0)
        roads = [
            {
                "id": "plateau_main_highway",
                "fxId": "decal_asphalt_road",
                "widthMeters": 6.4,
                "pointsXZ": [
                    [round(sp1[0], 1), round(sp1[1], 1)],
                    [round(r_nw[0], 1), round(r_nw[1], 1)],
                    [round(r_c[0], 1), round(r_c[1], 1)],
                    [round(r_se[0], 1), round(r_se[1], 1)],
                    [round(sp2[0], 1), round(sp2[1], 1)],
                ],
            },
            {
                "id": "center_ramp_road",
                "fxId": "decal_asphalt_road",
                "widthMeters": 6.0,
                "pointsXZ": [
                    [round(r_c[0], 1), round(r_c[1], 1)],
                    [round(b_c[0], 1), round(b_c[1], 1)],
                ],
            },
        ]
        zones = [
            {"id": "base_nw", "label": "西北二级高台基地", "centerXZ": [round(sp1[0], 1), round(sp1[1], 1)], "radius": 28.0, "elevationTag": "HighGround"},
            {"id": "beach_center", "label": "一级抢滩低地", "centerXZ": [0.0, 0.0], "radius": 30.0, "elevationTag": "LowGround"},
            {"id": "oil_ridge", "label": "中央高台油井阵地", "centerXZ": [round(oil_center[0], 1), round(oil_center[1], 1)], "radius": 24.0, "elevationTag": "Chokepoint"},
            {"id": "base_se", "label": "东南二级高台基地", "centerXZ": [round(sp2[0], 1), round(sp2[1], 1)], "radius": 28.0, "elevationTag": "HighGround"},
        ]

    elif archetype == "winter_village_pass":
        heights = 7.6 + (scan_stamp - 0.48) * 5.2 + (sym_hi - 0.5) * 0.8
        river_dist = np.abs((wx + wz) * 0.7071 + np.sin((wx - wz) * 0.025) * 18.0)
        center_bridge = 1.0 - smoothstep(14.0, 32.0, np.hypot(wx, wz))
        river_carve = (1.0 - smoothstep(6.0, 22.0, river_dist)) * (1.0 - center_bridge) * 5.8
        heights -= river_carve
        sp1 = (-74.0, -70.0)
        sp2 = (74.0, 70.0)
        ore1 = (-90.0, -44.0)
        ore2 = (90.0, 44.0)
        heights = flatten_plateau(heights, wx, wz, sp1[0], sp1[1], 26.0, 44.0, 10.4)
        heights = flatten_plateau(heights, wx, wz, sp2[0], sp2[1], 26.0, 44.0, 10.4)
        heights = flatten_plateau(heights, wx, wz, 0.0, 0.0, 20.0, 36.0, 7.8)
        add_prop("model_prop_ore_drill", ore1[0], ore1[1], yaw=30.0, scale=1.0)
        add_prop("model_prop_ore_drill", ore2[0], ore2[1], yaw=210.0, scale=1.0)
        # Hardcore Eastern European winter frontline defenses: trenches, hedgehogs, craters, tank ruts in snow!
        for px, pz, yaw_f in [(-18.0, -14.0, 225.0), (18.0, 14.0, 45.0)]:
            add_prop("model_prop_pillbox", px, pz, yaw=yaw_f, scale=1.0)
            add_prop("model_prop_sandbag_wall", px - 5.5, pz + 4.5, yaw=yaw_f, scale=1.05)
            add_prop("model_prop_czech_hedgehog", px + 5.0, pz - 4.5, yaw=30.0, scale=1.05)
        for rx, rz in [(-48.0, -44.0), (-34.0, -30.0), (-12.0, -10.0), (12.0, 10.0), (34.0, 30.0), (48.0, 44.0)]:
            add_prop("model_prop_track_ruts", rx, rz, yaw=45.0, scale=1.2)
        for cx_w, cz_w in [(-24.0, -28.0), (24.0, 28.0), (-8.0, 16.0), (8.0, -16.0), (-42.0, -24.0), (42.0, 24.0)]:
            add_prop("model_prop_shell_crater", cx_w, cz_w, yaw=cx_w * 5.0, scale=1.1)
        roads = [
            {"id": "winter_village_road", "fxId": "decal_asphalt_road", "widthMeters": 6.5, "pointsXZ": [[-74.0, -70.0], [-22.0, -18.0], [22.0, 18.0], [74.0, 70.0]]}
        ]
        zones = [
            {"id": "base_sw", "label": "西南雪原高地", "centerXZ": list(sp1), "radius": 30.0, "elevationTag": "HighGround"},
            {"id": "center_crossing", "label": "中央冰河渡口", "centerXZ": [0.0, 0.0], "radius": 24.0, "elevationTag": "Chokepoint"},
            {"id": "base_ne", "label": "东北雪原高地", "centerXZ": list(sp2), "radius": 30.0, "elevationTag": "HighGround"},
        ]

    elif archetype == "desert_basin":
        has_water = False
        water_level = -2.0
        heights = 7.2 + (scan_stamp - 0.45) * 6.8 + (sym_hi - 0.5) * 0.9
        heights = flatten_plateau(heights, wx, wz, 0.0, 0.0, 26.0, 52.0, 4.4)
        sp1 = (-76.0, -72.0)
        sp2 = (76.0, 72.0)
        ore1 = (-52.0, -88.0)
        ore2 = (52.0, 88.0)
        heights = flatten_plateau(heights, wx, wz, sp1[0], sp1[1], 28.0, 46.0, 11.2)
        heights = flatten_plateau(heights, wx, wz, sp2[0], sp2[1], 28.0, 46.0, 11.2)
        add_prop("model_prop_ore_drill", ore1[0], ore1[1], yaw=0.0, scale=1.0)
        add_prop("model_prop_ore_drill", ore2[0], ore2[1], yaw=180.0, scale=1.0)
        add_prop("model_prop_tech_derrick", 0.0, 0.0, yaw=45.0, scale=1.05)
        for cx_c, cz_c in [(-42.0, 48.0), (42.0, -48.0), (-88.0, 30.0), (88.0, -30.0)]:
            add_prop("model_prop_cliff_terrace", cx_c, cz_c, yaw=45.0, scale=1.2)
        roads = [
            {"id": "desert_convoy_track", "fxId": "decal_asphalt_road", "widthMeters": 7.5, "pointsXZ": [[-76.0, -72.0], [-24.0, -20.0], [24.0, 20.0], [76.0, 72.0]]}
        ]
        zones = [
            {"id": "base_sw", "label": "西南砂岩台地", "centerXZ": list(sp1), "radius": 30.0, "elevationTag": "HighGround"},
            {"id": "salt_basin", "label": "中央干涸盐湖", "centerXZ": [0.0, 0.0], "radius": 30.0, "elevationTag": "LowGround"},
            {"id": "base_ne", "label": "东北砂岩台地", "centerXZ": list(sp2), "radius": 30.0, "elevationTag": "HighGround"},
        ]

    else:  # temperate_steppe
        heights = 7.8 + (scan_stamp - 0.46) * 5.8 + (sym_hi - 0.5) * 0.8
        lake_nw = 1.0 - smoothstep(18.0, 46.0, np.hypot(wx + 66.0, wz - 66.0))
        lake_se = 1.0 - smoothstep(18.0, 46.0, np.hypot(wx - 66.0, wz + 66.0))
        heights -= (lake_nw + lake_se) * 6.0
        sp1 = (-76.0, -72.0)
        sp2 = (76.0, 72.0)
        ore1 = (-92.0, -46.0)
        ore2 = (92.0, 46.0)
        heights = flatten_plateau(heights, wx, wz, sp1[0], sp1[1], 28.0, 46.0, 10.8)
        heights = flatten_plateau(heights, wx, wz, sp2[0], sp2[1], 28.0, 46.0, 10.8)
        heights = flatten_plateau(heights, wx, wz, 0.0, 0.0, 22.0, 38.0, 7.8)
        add_prop("model_prop_ore_drill", ore1[0], ore1[1], yaw=0.0, scale=1.0)
        add_prop("model_prop_ore_drill", ore2[0], ore2[1], yaw=180.0, scale=1.0)
        for ox, oz in [(-84.0, -40.0), (-96.0, -56.0), (84.0, 40.0), (96.0, 56.0)]:
            add_prop("model_prop_gold_ore", ox, oz, scale=1.05)
        for px, pz in [(-35.0, 40.0), (-30.0, 46.0), (35.0, -40.0), (30.0, -46.0), (-102.0, -95.0), (102.0, 95.0)]:
            add_prop("model_prop_shrub", px + 3.0, pz - 2.0, yaw=80.0, scale=1.1)
        roads = [
            {"id": "central_highway", "fxId": "decal_asphalt_road", "widthMeters": 8.0, "pointsXZ": [[-76.0, -72.0], [-24.0, -18.0], [24.0, 18.0], [76.0, 72.0]]}
        ]
        zones = [
            {"id": "base_sw", "label": "西南河谷高地", "centerXZ": list(sp1), "radius": 30.0, "elevationTag": "HighGround"},
            {"id": "center_pass", "label": "中央河谷要道", "centerXZ": [0.0, 0.0], "radius": 26.0, "elevationTag": "Chokepoint"},
            {"id": "base_ne", "label": "东北河谷高地", "centerXZ": list(sp2), "radius": 30.0, "elevationTag": "HighGround"},
        ]

    heights = np.clip(heights, min_elev, max_elev).astype(np.float32)

    # 1. Encode heightmap.bytes (uint16 little-endian)
    norm_h = (heights - min_elev) / max(1e-4, max_elev - min_elev)
    u16 = np.clip(np.round(norm_h * 65535.0), 0, 65535).astype("<u2")

    # 2. Synthesize high-res RGBA splat_biomes.png
    h_hi = np.asarray(
        Image.fromarray(norm_h, mode="F").resize((splat_n, splat_n), Image.Resampling.BILINEAR),
        dtype=np.float32,
    ) * (max_elev - min_elev) + min_elev
    sxs = np.linspace(-half, half, splat_n, dtype=np.float32)
    szs = np.linspace(-half, half, splat_n, dtype=np.float32)
    swx, swz = np.meshgrid(sxs, szs)
    snoise = fbm_2d(splat_n, splat_n, seed + 303, octaves=3, base_freq=5)

    road_d = np.full_like(swx, 999.0)
    for r in roads:
        pts = r["pointsXZ"]
        for i in range(len(pts) - 1):
            road_d = np.minimum(road_d, dist_to_segment(swx, swz, pts[i][0], pts[i][1], pts[i + 1][0], pts[i + 1][1]))

    r_w = np.ones((splat_n, splat_n), dtype=np.float32)
    g_w = np.zeros((splat_n, splat_n), dtype=np.float32)
    b_w = np.zeros((splat_n, splat_n), dtype=np.float32)
    a_w = np.zeros((splat_n, splat_n), dtype=np.float32)

    if archetype == "ra2_diamond_arena":
        # Clean, natural RA2 biome splatting:
        #   R = lush green temperate grass (outer foothills, valley meadows, avenues — 100% pure R at map border so outer apron has ZERO furrow stripes!)
        #   G = neat rectangular cultivated farm plots strictly inside valley flanks (zero bleed to border!)
        #   B = bright warm golden sand/gravel on the 4 elevated base plateaus + central rich-ore square
        #   A = clean stone/dirt on central derrick plaza + road shoulders + cliff rims
        snoise_fine = fbm_2d(splat_n, splat_n, seed + 509, octaves=4, base_freq=14)
        warp = (snoise - 0.5) * 3.0 + (snoise_fine - 0.5) * 1.4

        sax = np.abs(swx)
        saz = np.abs(swz)
        scheb = np.maximum(sax, saz)

        # 4 High-Ground Corner Base Yards -> warm sunlit sand/gravel (B)
        corner_sand = (
            smoothstep(57.5, 62.5, sax + warp * 0.45)
            * (1.0 - smoothstep(97.5, 102.0, sax + warp * 0.35))
            * smoothstep(57.5, 62.5, saz + warp * 0.45)
            * (1.0 - smoothstep(97.5, 102.0, saz + warp * 0.35))
        )
        # Central Rich-Ore Ring -> warm golden sand (B)
        center_gold = smoothstep(13.0, 16.2, scheb + warp * 0.4) * (1.0 - smoothstep(29.5, 34.0, scheb + warp * 0.6))
        gold_mask = np.clip(np.maximum(corner_sand, center_gold), 0.0, 1.0)

        # Central Derrick Plaza + Road Shoulders -> clean weathered stone/earth (A)
        center_pad = 1.0 - smoothstep(12.0, 15.2, scheb + warp * 0.3)
        road_shoulder = (1.0 - smoothstep(3.2, 8.2, road_d + warp * 0.35)) * 0.88
        wall_shoulder = (1.0 - smoothstep(1.0, 4.0, np.abs(scheb - 46.0) + np.abs(warp) * 0.2)) * smoothstep(11.5, 15.0, np.minimum(sax, saz)) * 0.70
        paved_mask = np.clip(np.maximum(np.maximum(center_pad, road_shoulder), wall_shoulder), 0.0, 1.0)

        # Eliminate floating Warcraft-style rectangular farm blocks — keep authentic military mud/gravel & steppe!
        b_w = gold_mask * (0.86 + 0.14 * snoise_fine)
        a_w = paved_mask * 0.92 * (1.0 - center_gold * 0.55)
        g_w = np.zeros_like(r_w)
        r_w = np.maximum(0.05, 1.0 - np.clip(b_w + a_w, 0.0, 0.95))

        # Guarantee outer map border (scheb > 118) is 100% pure R grass so outer apron never stretches stripes!
        border_pure_grass = smoothstep(116.0, 124.0, scheb)
        b_w *= (1.0 - border_pure_grass)
        a_w *= (1.0 - border_pure_grass)
        g_w *= (1.0 - border_pure_grass)
        r_w = np.maximum(r_w, border_pure_grass)

    elif archetype == "coastal_beachhead":
        # Distinct 3-Tier Red Alert 3 color-value hierarchy (cliffs automatically show dark triplanar rock!):
        #   Tier 1 (h < 6.0): wet tide shingle (G) + bright warm sunlit landing sand (R)
        #   Tier 2 (h ~ 12.5): crisp sunlit meadow grass (A) + clean sand/gravel base staging pads & road shoulders (B)
        #   Tier 3 (h > 19.5): lush highland mountain meadow (A) crowned by evergreen pine ridges
        snoise_fine = fbm_2d(splat_n, splat_n, seed + 511, octaves=4, base_freq=14)
        g_w = (1.0 - smoothstep(water_level + 0.1, water_level + 1.5, h_hi + (snoise_fine - 0.5) * 0.5)) * 1.45
        a_w = smoothstep(8.2, 11.4, h_hi + (snoise - 0.5) * 1.0) * (0.86 + 0.20 * snoise_fine)
        base_pad_nw = 1.0 - smoothstep(14.0, 22.0, np.hypot(swx - sp1[0], swz - sp1[1]) + (snoise_fine - 0.5) * 4.5)
        base_pad_se = 1.0 - smoothstep(14.0, 22.0, np.hypot(swx - sp2[0], swz - sp2[1]) + (snoise_fine - 0.5) * 4.5)
        b_w = np.clip(
            (1.0 - smoothstep(3.2, 8.2, road_d + (snoise_fine - 0.5) * 2.5)) * 0.72
            + np.maximum(base_pad_nw, base_pad_se) * 0.72,
            0.0, 0.85,
        )
        a_w *= (1.0 - b_w * 0.65)
        r_w = np.maximum(0.08, 1.0 - np.clip(g_w + a_w + b_w, 0.0, 0.94))
    elif archetype == "winter_village_pass":
        u_rot = swx * 0.866 + swz * 0.5
        v_rot = -swx * 0.5 + swz * 0.866
        plot_mask = ((np.abs(u_rot) < 82.0) & (np.abs(v_rot) < 52.0) & (np.abs(u_rot) > 12.0)).astype(np.float32)
        g_w = plot_mask * smoothstep(water_level + 1.5, water_level + 3.0, h_hi) * 0.82
        b_w = (1.0 - smoothstep(5.0, 16.0, road_d)) * 0.85 + smoothstep(0.62, 0.82, snoise) * 0.35
        a_w = (1.0 - smoothstep(2.5, 6.5, road_d)) * 0.55
        r_w = np.maximum(0.20, 1.0 - np.clip(g_w + b_w + a_w, 0.0, 0.92))
    elif archetype == "desert_basin":
        b_w = (1.0 - smoothstep(4.8, 7.2, h_hi)) * 1.2
        g_w = smoothstep(8.2, 11.2, h_hi) * (0.75 + 0.25 * snoise)
        a_w = (1.0 - smoothstep(4.5, 13.0, road_d)) * 0.95
        r_w = np.maximum(0.15, 1.0 - np.clip(g_w + b_w + a_w, 0.0, 0.92))
    else:  # temperate_steppe
        u_rot = swx * 0.92 + swz * 0.38
        v_rot = -swx * 0.38 + swz * 0.92
        farm_mask = ((np.abs(u_rot) < 72.0) & (np.abs(v_rot) < 40.0) & (np.abs(v_rot) > 12.0)).astype(np.float32)
        g_w = farm_mask * smoothstep(water_level + 2.0, water_level + 3.6, h_hi) * 0.78
        b_w = (1.0 - smoothstep(water_level + 0.4, water_level + 2.6, h_hi)) * 1.25
        a_w = (1.0 - smoothstep(4.5, 12.5, road_d)) * 0.85
        r_w = np.maximum(0.20, 1.0 - np.clip(g_w + b_w + a_w, 0.0, 0.92))

    w_sum = np.maximum(1e-4, r_w + g_w + b_w + a_w)
    rgba = np.stack([r_w / w_sum, g_w / w_sum, b_w / w_sum, a_w / w_sum], axis=-1)
    rgba_u8 = np.clip(np.round(rgba * 255.0), 0, 255).astype(np.uint8)
    splat_img = Image.fromarray(rgba_u8[::-1, :, :], mode="RGBA")

    # 3. Bake static nav grid
    nav_bytes = bake_nav_bytes(
        heights, cell_size_m, size_m, size_m, border_m=16.0,
        has_water=has_water, water_level=water_level, ford_depth=0.6, naval_depth=2.0,
        blocked_mask=blocked_mask,
    )

    # 4. Write map package directory
    out_dir = MAPS_ROOT / map_id
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "heightmap.bytes").write_bytes(u16.tobytes())
    splat_img.save(out_dir / "splat_biomes.png", optimize=True)
    (out_dir / "nav_static.bytes").write_bytes(nav_bytes)

    map_spec = {
        "schemaVersion": 1,
        "id": map_id,
        "displayName": display_name,
        "biomeId": biome_id,
        "bounds": {
            "widthMeters": size_m,
            "heightMeters": size_m,
            "borderMarginMeters": 16.0,
            "cellSizeMeters": cell_size_m,
            "minElevationMeters": min_elev,
            "maxElevationMeters": max_elev,
            "waterLevelMeters": water_level,
            "hasWater": has_water,
            "fordMaxDepthMeters": 0.6,
            "minNavalDraftMeters": 2.0,
            "chunkSizeMeters": chunk_size_m,
        },
        "dataFiles": {
            "heightmap": "heightmap.bytes",
            "splatMask": "splat_biomes.png",
            "navGrid": "nav_static.bytes",
        },
        "roads": roads,
        "placedProps": placed_props,
        "gameplayAnchors": {
            "spawnPoints": [
                {"id": "spawn_1", "entityId": "unit_empire_tsunami_tank", "positionXZ": [sp1[0], sp1[1]], "yawDeg": 45.0, "seatIndex": 1},
                {"id": "spawn_2", "entityId": "unit_soviet_hammer_tank", "positionXZ": [sp2[0], sp2[1]], "yawDeg": 225.0, "seatIndex": 2},
            ],
            "resourceNodes": [
                {"id": "ore_1", "entityId": "ore_node", "positionXZ": [ore1[0], ore1[1]]},
                {"id": "ore_2", "entityId": "ore_node", "positionXZ": [ore2[0], ore2[1]]},
            ] + extra_ore_nodes,
        },
        "tacticalTopology": {
            "sectorGrid": "8x8",
            "namedZones": zones,
            "lanes": [
                {"id": "lane_main", "nodes": [z["id"] for z in zones], "domain": "Land"}
            ],
        },
    }
    (out_dir / "map.json").write_text(json.dumps(map_spec, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"  [MapGen] Generated '{map_id}' (biome={biome_id}, archetype={archetype}, props={len(placed_props)}) -> {out_dir}")
    return out_dir


def main() -> int:
    parser = argparse.ArgumentParser(description="CNC_V0 Mature Hybrid RTS Map Generator")
    parser.add_argument("--generate-showcase", action="store_true", help="Generate all 5 showcase maps.")
    parser.add_argument("--id", default="custom_skirmish", help="Map ID")
    parser.add_argument("--name", default="", help="Display name")
    parser.add_argument("--biome", default="biome_temperate_ra2", help="Biome ID")
    parser.add_argument("--archetype", default="temperate_steppe", choices=["temperate_steppe", "winter_village_pass", "coastal_beachhead", "desert_basin", "ra2_diamond_arena"])
    parser.add_argument("--seed", type=int, default=101)
    parser.add_argument("--size", type=float, default=256.0)
    parser.add_argument("--water-level", type=float, default=4.0)
    args = parser.parse_args()

    if args.generate_showcase:
        print("=== Generating Mature Hybrid 2.5D Showcase Maps ===")
        generate_map("ra2_classic_arena", "红警2经典四方富矿图", "biome_temperate_ra2", "ra2_diamond_arena", seed=2000)
        generate_map("winter_front", "雪原农田前线", "biome_winter_snow", "winter_village_pass", seed=101)
        generate_map("coastal_beachhead", "海岸抢滩防线", "biome_coastal_beach", "coastal_beachhead", seed=202)
        generate_map("temperate_valley", "温带平原河谷", "biome_temperate_ra2", "temperate_steppe", seed=303)
        generate_map("arid_basin", "荒漠盐湖盆地", "biome_arid_desert", "desert_basin", seed=404)
        print("=== Showcase maps generated! ===")
        return 0

    generate_map(
        args.id,
        args.name or args.id,
        args.biome,
        args.archetype,
        seed=args.seed,
        size_m=args.size,
        water_level=args.water_level,
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
