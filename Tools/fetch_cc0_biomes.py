#!/usr/bin/env python3
"""
CNC_V0 — Automated CC0 Terrain PBR Fetcher & RA2 Diorama Calibrator.
Downloads drone-aerial & pure-snow CC0 textures from Poly Haven's public API,
applies subtle RA2 albedo delighting (removing distracting photo-scan dark blotches
while keeping crisp normal/height relief), packs standard ORM (R=AO, G=Rough, B=Metal),
and writes ContentPacks/00_base terrain materials, 4 Biomes, and 4 matching 2.5D Styles.

All assets are CC0 (Public Domain) from https://polyhaven.com.
"""

import argparse
import concurrent.futures
import io
import json
import os
import sys
import urllib.request
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

REPO_ROOT = Path(__file__).resolve().parent.parent
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
TEX_DIR = BASE_PACK / "textures" / "terrain"
MAT_DIR = BASE_PACK / "materials"
BIOME_DIR = BASE_PACK / "biomes"
STYLE_DIR = BASE_PACK / "styles"
CACHE_DIR = REPO_ROOT / "Temp" / "cc0_cache"

USER_AGENT = "CNC_V0_AssetPipeline/1.0 (CC0 PolyHaven Fetcher)"


def fetch_json(url: str) -> dict:
    last_err = None
    for _ in range(4):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            with urllib.request.urlopen(req, timeout=30) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except Exception as ex:
            last_err = ex
    raise last_err


def download_bytes(url: str, cache_name: str) -> bytes:
    CACHE_DIR.mkdir(parents=True, exist_ok=True)
    cached = CACHE_DIR / cache_name
    if cached.exists() and cached.stat().st_size > 1024:
        return cached.read_bytes()
    last_err = None
    for _ in range(4):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            with urllib.request.urlopen(req, timeout=60) as resp:
                data = resp.read()
            cached.write_bytes(data)
            return data
        except Exception as ex:
            last_err = ex
    raise last_err


def pick_channel_url(files_json: dict, channel_candidates: list[str], res: str, prefer_png: bool = False) -> tuple[str, str] | None:
    fmt_order = ["png", "jpg"] if prefer_png else ["jpg", "png"]
    for ch in channel_candidates:
        if ch not in files_json:
            continue
        res_map = files_json[ch]
        for r in [res, "1k", "2k"]:
            if r in res_map:
                fmt_map = res_map[r]
                for fmt in fmt_order:
                    if fmt in fmt_map and "url" in fmt_map[fmt]:
                        return ch, fmt_map[fmt]["url"]
    return None


def load_image_from_url(url: str, cache_name: str, target_size: int, mode: str) -> Image.Image:
    data = download_bytes(url, cache_name)
    img = Image.open(io.BytesIO(data)).convert(mode)
    if img.size != (target_size, target_size):
        img = img.resize((target_size, target_size), Image.Resampling.LANCZOS)
    return img


def calibrate_ra2_albedo(
    img: Image.Image,
    delight_strength: float = 0.36,
    sat_mul: float = 0.90,
    luma_target_min: float = 0.16,
    luma_target_max: float = 0.88,
    tint_rgb: tuple[float, float, float] = (1.0, 1.0, 1.0),
) -> Image.Image:
    """
    RA2 Crisp Diorama Albedo Calibration:
    Flattens uneven macro photo-lighting blotches (delighting) so large terrain expanses
    look clean and easy on the eyes while keeping fine micro-grain intact.
    """
    arr = np.asarray(img, dtype=np.float32) / 255.0

    # 1. Remove low-frequency photo blotches via blurred luminance ratio
    luma = 0.2126 * arr[:, :, 0] + 0.7152 * arr[:, :, 1] + 0.0722 * arr[:, :, 2]
    mean_luma = float(np.mean(luma))
    blur_img = Image.fromarray(np.clip(luma * 255.0, 0, 255).astype(np.uint8), mode="L")
    small = blur_img.resize((64, 64), Image.Resampling.BILINEAR).filter(ImageFilter.GaussianBlur(radius=4))
    low_freq = np.asarray(small.resize(img.size, Image.Resampling.BICUBIC), dtype=np.float32) / 255.0
    ratio = np.clip(mean_luma / np.maximum(low_freq, 0.05), 0.65, 1.45)
    factor = 1.0 + (ratio - 1.0) * delight_strength
    arr = np.clip(arr * factor[:, :, None], 0.0, 1.0)

    # 2. Controlled saturation & gentle tint
    luma2 = 0.2126 * arr[:, :, 0] + 0.7152 * arr[:, :, 1] + 0.0722 * arr[:, :, 2]
    arr = luma2[:, :, None] + (arr - luma2[:, :, None]) * sat_mul
    arr[:, :, 0] *= tint_rgb[0]
    arr[:, :, 1] *= tint_rgb[1]
    arr[:, :, 2] *= tint_rgb[2]

    # 3. Soft luma guard so ground never clips pitch-black or harsh-white
    luma3 = 0.2126 * arr[:, :, 0] + 0.7152 * arr[:, :, 1] + 0.0722 * arr[:, :, 2]
    clamped = np.clip(luma3, luma_target_min, luma_target_max)
    scale = np.where(luma3 > 1e-4, clamped / np.maximum(luma3, 1e-4), 1.0)
    arr = np.clip(arr * scale[:, :, None], 0.0, 1.0)

    return Image.fromarray((arr * 255.0 + 0.5).astype(np.uint8), mode="RGB")


def process_polyhaven_material(
    asset_id: str,
    prefix: str,
    res: str,
    target_size: int,
    delight: float = 0.36,
    sat_mul: float = 0.90,
    luma_range: tuple[float, float] = (0.16, 0.88),
    tint_rgb: tuple[float, float, float] = (1.0, 1.0, 1.0),
) -> dict[str, Path]:
    print(f"  [PolyHaven] Fetching '{asset_id}' ({res}) -> {prefix}_*.png ...")
    files = fetch_json(f"https://api.polyhaven.com/files/{asset_id}")

    # Albedo
    alb_pick = pick_channel_url(files, ["Diffuse", "albedo", "col"], res)
    if not alb_pick:
        raise RuntimeError(f"No Diffuse channel found for '{asset_id}'")
    alb_img = load_image_from_url(alb_pick[1], f"{asset_id}_{res}_{alb_pick[0]}.img", target_size, "RGB")
    alb_img = calibrate_ra2_albedo(alb_img, delight, sat_mul, luma_range[0], luma_range[1], tint_rgb)

    # Normal (Unity uses OpenGL +Y tangent-space normals: nor_gl)
    nrm_pick = pick_channel_url(files, ["nor_gl", "Normal", "nor_dx"], res)
    if nrm_pick:
        nrm_img = load_image_from_url(nrm_pick[1], f"{asset_id}_{res}_{nrm_pick[0]}.img", target_size, "RGB")
        if nrm_pick[0] == "nor_dx":
            arr = np.asarray(nrm_img, dtype=np.uint8).copy()
            arr[:, :, 1] = 255 - arr[:, :, 1]
            nrm_img = Image.fromarray(arr, mode="RGB")
    else:
        nrm_img = Image.new("RGB", (target_size, target_size), (128, 128, 255))

    # ORM (R=AO, G=Roughness, B=Metallic=0)
    arm_pick = pick_channel_url(files, ["arm"], res)
    if arm_pick:
        arm_img = load_image_from_url(arm_pick[1], f"{asset_id}_{res}_arm.img", target_size, "RGB")
        arm_arr = np.asarray(arm_img, dtype=np.uint8).copy()
        arm_arr[:, :, 2] = 0  # Terrain is dielectric (metallic = 0)
        orm_img = Image.fromarray(arm_arr, mode="RGB")
    else:
        ao_pick = pick_channel_url(files, ["AO", "ao"], res)
        rgh_pick = pick_channel_url(files, ["Rough", "roughness"], res)
        ao_arr = (
            np.asarray(load_image_from_url(ao_pick[1], f"{asset_id}_{res}_ao.img", target_size, "L"), dtype=np.uint8)
            if ao_pick
            else np.full((target_size, target_size), 230, dtype=np.uint8)
        )
        rgh_arr = (
            np.asarray(load_image_from_url(rgh_pick[1], f"{asset_id}_{res}_rgh.img", target_size, "L"), dtype=np.uint8)
            if rgh_pick
            else np.full((target_size, target_size), 195, dtype=np.uint8)
        )
        met_arr = np.zeros((target_size, target_size), dtype=np.uint8)
        orm_img = Image.fromarray(np.stack([ao_arr, rgh_arr, met_arr], axis=-1), mode="RGB")

    # Height / Displacement
    hgt_pick = pick_channel_url(files, ["Displacement", "disp", "bump"], res)
    if hgt_pick:
        hgt_img = load_image_from_url(hgt_pick[1], f"{asset_id}_{res}_{hgt_pick[0]}.img", target_size, "L")
    else:
        hgt_img = Image.new("L", (target_size, target_size), 128)

    TEX_DIR.mkdir(parents=True, exist_ok=True)
    paths = {
        "alb": TEX_DIR / f"{prefix}_alb.png",
        "nrm": TEX_DIR / f"{prefix}_nrm.png",
        "orm": TEX_DIR / f"{prefix}_orm.png",
        "hgt": TEX_DIR / f"{prefix}_hgt.png",
    }
    alb_img.save(paths["alb"], optimize=True)
    nrm_img.save(paths["nrm"], optimize=True)
    orm_img.save(paths["orm"], optimize=True)
    hgt_img.save(paths["hgt"], optimize=True)
    return paths


def synthesize_pure_snow_furrows(snow_paths: dict[str, Path], furrow_paths: dict[str, Path]) -> dict[str, Path]:
    """
    Combines 100% pure clean white snow albedo (snow_02) with crisp parallel plowed field
    normal & height relief (farm_furrows) -> Reference Image 1 clean snow-covered farmland!
    """
    print("  [Synthesize] Building pure snow plowed-furrows layer -> snow_furrows_*.png ...")
    snow_alb = np.asarray(Image.open(snow_paths["alb"]).convert("RGB"), dtype=np.float32) / 255.0
    snow_nrm = np.asarray(Image.open(snow_paths["nrm"]).convert("RGB"), dtype=np.float32) / 255.0 * 2.0 - 1.0
    furrow_nrm = np.asarray(Image.open(furrow_paths["nrm"]).convert("RGB"), dtype=np.float32) / 255.0 * 2.0 - 1.0
    furrow_hgt = np.asarray(Image.open(furrow_paths["hgt"]).convert("L"), dtype=np.float32) / 255.0
    snow_orm = np.asarray(Image.open(snow_paths["orm"]).convert("RGB"), dtype=np.float32) / 255.0

    # Blend normals: 65% parallel furrow ridges + 35% soft snow grain
    blended_xy = snow_nrm[:, :, :2] * 0.45 + furrow_nrm[:, :, :2] * 0.65
    blended_z = np.sqrt(np.clip(1.0 - np.sum(blended_xy * blended_xy, axis=-1, keepdims=True), 0.05, 1.0))
    nrm_out = np.concatenate([blended_xy, blended_z], axis=-1)
    nrm_out = np.clip((nrm_out * 0.5 + 0.5) * 255.0, 0, 255).astype(np.uint8)

    # Subtle cool shadow tint strictly inside furrow troughs while staying clean snow white!
    trough = np.clip((0.55 - furrow_hgt) * 0.24, -0.04, 0.11)
    alb_out = snow_alb.copy()
    alb_out[:, :, 0] = np.clip(alb_out[:, :, 0] - trough * 1.10, 0.68, 0.96)
    alb_out[:, :, 1] = np.clip(alb_out[:, :, 1] - trough * 0.92, 0.72, 0.97)
    alb_out[:, :, 2] = np.clip(alb_out[:, :, 2] - trough * 0.65, 0.76, 0.99)
    alb_out = (alb_out * 255.0 + 0.5).astype(np.uint8)

    # Subtle AO in furrow valleys
    orm_out = snow_orm.copy()
    orm_out[:, :, 0] = np.clip(orm_out[:, :, 0] * (0.86 + 0.14 * furrow_hgt), 0.55, 1.0)
    orm_out = (orm_out * 255.0 + 0.5).astype(np.uint8)

    hgt_out = np.clip(furrow_hgt * 255.0, 0, 255).astype(np.uint8)

    paths = {
        "alb": TEX_DIR / "snow_furrows_alb.png",
        "nrm": TEX_DIR / "snow_furrows_nrm.png",
        "orm": TEX_DIR / "snow_furrows_orm.png",
        "hgt": TEX_DIR / "snow_furrows_hgt.png",
    }
    Image.fromarray(alb_out, mode="RGB").save(paths["alb"], optimize=True)
    Image.fromarray(nrm_out, mode="RGB").save(paths["nrm"], optimize=True)
    Image.fromarray(orm_out, mode="RGB").save(paths["orm"], optimize=True)
    Image.fromarray(hgt_out, mode="L").save(paths["hgt"], optimize=True)
    return paths


def write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def write_terrain_mat(
    mat_id: str,
    tex_prefix: str,
    tile_meters: float,
    normal_scale: float = 1.0,
    rough_remap: tuple[float, float] = (0.45, 0.92),
    ao_strength: float = 0.82,
    wet_smooth: float = 0.80,
    anti_blend: float = 0.38,
    height_sharp: float = 0.18,
    shader_profile: str = "TerrainLayer",
) -> None:
    spec = {
        "schemaVersion": 1,
        "id": mat_id,
        "shaderProfile": shader_profile,
        "workflow": "StandardOrm",
        "textures": {
            "albedo": {"uri": f"pack://textures/terrain/{tex_prefix}_alb.png", "srgb": True},
            "normal": {"uri": f"pack://textures/terrain/{tex_prefix}_nrm.png", "srgb": False},
            "orm": {"uri": f"pack://textures/terrain/{tex_prefix}_orm.png", "srgb": False},
            "height": {"uri": f"pack://textures/terrain/{tex_prefix}_hgt.png", "srgb": False},
        },
        "pbr": {
            "albedoTintHex": "#FFFFFF",
            "normalScale": normal_scale,
            "roughnessRemap": [rough_remap[0], rough_remap[1]],
            "metallicRemap": [0.0, 0.0],
            "aoStrength": ao_strength,
            "wetnessSmoothness": wet_smooth,
        },
        "mapping": {
            "tileMeters": tile_meters,
            "antiTilingRotateDeg": 37.0,
            "antiTilingBlend": anti_blend,
            "heightBlendSharpness": height_sharp,
        },
    }
    write_json(MAT_DIR / f"{mat_id}.mat.json", spec)


def generate_styles_and_biomes() -> None:
    # -------------------------------------------------------------------------
    # 1. Terrain Material Specs (replacing coarse placeholders + adding clean CC0 roster)
    # -------------------------------------------------------------------------
    # Existing core IDs (kept clean & upgraded to crisp aerial/pure-snow CC0 textures!)
    write_terrain_mat("terrain_snow_alpine", "snow", tile_meters=14.0, normal_scale=0.95, rough_remap=(0.38, 0.78), ao_strength=0.65, anti_blend=0.35)
    write_terrain_mat("terrain_tundra_grass", "grass", tile_meters=16.0, normal_scale=1.05, rough_remap=(0.55, 0.92), ao_strength=0.80, anti_blend=0.40)
    write_terrain_mat("terrain_gravel_coast", "sand", tile_meters=14.0, normal_scale=1.00, rough_remap=(0.52, 0.90), ao_strength=0.78, wet_smooth=0.86, anti_blend=0.36)
    write_terrain_mat("terrain_mud_road", "dirt", tile_meters=12.0, normal_scale=1.10, rough_remap=(0.48, 0.90), ao_strength=0.84, anti_blend=0.38)
    write_terrain_mat("terrain_cliff_granite", "cliff", tile_meters=14.0, normal_scale=1.20, rough_remap=(0.55, 0.92), ao_strength=0.88, anti_blend=0.30, shader_profile="TerrainCliff")

    # New crisp diorama layers for the 4 Biomes
    write_terrain_mat("terrain_snow_furrows", "snow_furrows", tile_meters=12.0, normal_scale=1.15, rough_remap=(0.40, 0.80), ao_strength=0.70, anti_blend=0.0)
    write_terrain_mat("terrain_snow_path", "snow_path", tile_meters=10.0, normal_scale=1.00, rough_remap=(0.42, 0.82), ao_strength=0.72, anti_blend=0.32)
    write_terrain_mat("terrain_farm_furrows", "farm_furrows", tile_meters=10.0, normal_scale=1.15, rough_remap=(0.60, 0.95), ao_strength=0.85, anti_blend=0.0)
    write_terrain_mat("terrain_beach_wet", "beach_wet", tile_meters=14.0, normal_scale=0.95, rough_remap=(0.24, 0.58), ao_strength=0.80, wet_smooth=0.90, anti_blend=0.35)
    write_terrain_mat("terrain_sand_tracks", "sand_tracks", tile_meters=12.0, normal_scale=1.08, rough_remap=(0.52, 0.90), ao_strength=0.82, anti_blend=0.36)
    write_terrain_mat("terrain_desert_ground", "desert_ground", tile_meters=14.0, normal_scale=1.12, rough_remap=(0.58, 0.94), ao_strength=0.84, anti_blend=0.38)
    write_terrain_mat("terrain_desert_cracked", "desert_cracked", tile_meters=12.0, normal_scale=1.15, rough_remap=(0.56, 0.94), ao_strength=0.85, anti_blend=0.35)

    # -------------------------------------------------------------------------
    # 2. Four 2.5D RA2 Diorama Styles (low-elevation crisp shadows, comfortable eye-friendly tones)
    # -------------------------------------------------------------------------
    write_json(
        STYLE_DIR / "ra2_temperate_crisp.style.json",
        {
            "schemaVersion": 1,
            "id": "ra2_temperate_crisp",
            "extends": "modern_tactical_bright",
            "displayName": "RA2 Temperate Crisp 2.5D",
            "lighting": {
                "sunAzimuthDeg": 42.0,
                "sunElevationDeg": 36.0,
                "sunColorHex": "#FFF4E0",
                "sunIntensity": 2.35,
                "fillLight1": {"azimuthDeg": 222.0, "elevationDeg": 28.0, "colorHex": "#88A8CC", "intensity": 0.34},
                "ambientSkyHex": "#789BC4",
                "ambientEquatorHex": "#9BA5AC",
                "ambientGroundHex": "#42413B",
                "iblIntensity": 0.85,
                "shadowStrength": 0.84,
            },
            "colorGrading": {
                "tonemapper": "ACES",
                "postExposure": 0.08,
                "contrast": 16.0,
                "saturation": 2.0,
                "whiteBalanceTemp": 2.0,
            },
            "readability": {
                "terrainSaturationMul": 0.82,
                "terrainLumaClamp": [0.12, 0.78],
                "propSaturationMul": 0.86,
                "unitSaturationMul": 1.06,
                "houseColorSaturationMul": 0.96,
                "unitRimHighlight": 0.04,
            },
            "atmosphere": {
                "fogStartMeters": 160.0,
                "fogEndMeters": 520.0,
                "fogHeightFalloff": 0.04,
                "fogColorHex": "#B8CADB",
                "cloudShadowScaleMeters": 230.0,
                "cloudShadowStrength": 0.16,
                "cloudShadowVelocity": [0.010, 0.007],
            },
        },
    )

    write_json(
        STYLE_DIR / "ra2_winter_clean.style.json",
        {
            "schemaVersion": 1,
            "id": "ra2_winter_clean",
            "extends": "modern_tactical_bright",
            "displayName": "RA2 Winter Clean Snow 2.5D",
            "lighting": {
                "sunAzimuthDeg": 48.0,
                "sunElevationDeg": 31.0,
                "sunColorHex": "#FFF9F0",
                "sunIntensity": 2.30,
                "fillLight1": {"azimuthDeg": 228.0, "elevationDeg": 24.0, "colorHex": "#7EA0C8", "intensity": 0.32},
                "ambientSkyHex": "#84A6CE",
                "ambientEquatorHex": "#A8B7C7",
                "ambientGroundHex": "#525D6B",
                "iblIntensity": 0.80,
                "shadowStrength": 0.88,
            },
            "colorGrading": {
                "tonemapper": "ACES",
                "postExposure": 0.10,
                "contrast": 20.0,
                "saturation": -8.0,
                "whiteBalanceTemp": -7.0,
            },
            "readability": {
                "terrainSaturationMul": 0.68,
                "terrainLumaClamp": [0.16, 0.90],
                "propSaturationMul": 0.76,
                "unitSaturationMul": 1.02,
                "houseColorSaturationMul": 0.94,
                "unitRimHighlight": 0.03,
            },
            "atmosphere": {
                "fogStartMeters": 170.0,
                "fogEndMeters": 540.0,
                "fogHeightFalloff": 0.035,
                "fogColorHex": "#D4DFEB",
                "cloudShadowScaleMeters": 240.0,
                "cloudShadowStrength": 0.14,
                "cloudShadowVelocity": [0.009, 0.006],
            },
        },
    )

    write_json(
        STYLE_DIR / "ra2_coastal_tactical.style.json",
        {
            "schemaVersion": 1,
            "id": "ra2_coastal_tactical",
            "extends": "modern_military_gritty",
            "displayName": "RA2 Coastal Beachhead 2.5D",
            "lighting": {
                "sunAzimuthDeg": 52.0,
                "sunElevationDeg": 33.0,
                "sunColorHex": "#F8E9D0",
                "sunIntensity": 2.20,
                "fillLight1": {"azimuthDeg": 232.0, "elevationDeg": 26.0, "colorHex": "#6D859C", "intensity": 0.30},
                "ambientSkyHex": "#68829A",
                "ambientEquatorHex": "#879199",
                "ambientGroundHex": "#3A3934",
                "iblIntensity": 0.78,
                "shadowStrength": 0.89,
            },
            "colorGrading": {
                "tonemapper": "ACES",
                "postExposure": 0.02,
                "contrast": 22.0,
                "saturation": -10.0,
                "whiteBalanceTemp": -3.0,
            },
            "readability": {
                "terrainSaturationMul": 0.72,
                "terrainLumaClamp": [0.10, 0.74],
                "propSaturationMul": 0.78,
                "unitSaturationMul": 1.00,
                "houseColorSaturationMul": 0.90,
                "unitRimHighlight": 0.03,
            },
            "atmosphere": {
                "fogStartMeters": 165.0,
                "fogEndMeters": 500.0,
                "fogHeightFalloff": 0.045,
                "fogColorHex": "#9AA8B5",
                "cloudShadowScaleMeters": 210.0,
                "cloudShadowStrength": 0.22,
                "cloudShadowVelocity": [0.014, 0.009],
            },
        },
    )

    write_json(
        STYLE_DIR / "ra2_desert_sun.style.json",
        {
            "schemaVersion": 1,
            "id": "ra2_desert_sun",
            "extends": "modern_tactical_bright",
            "displayName": "RA2 Arid Desert Sun 2.5D",
            "lighting": {
                "sunAzimuthDeg": 44.0,
                "sunElevationDeg": 37.0,
                "sunColorHex": "#FFEED2",
                "sunIntensity": 2.45,
                "fillLight1": {"azimuthDeg": 224.0, "elevationDeg": 26.0, "colorHex": "#8CA2BD", "intensity": 0.30},
                "ambientSkyHex": "#7E9EC2",
                "ambientEquatorHex": "#B8A992",
                "ambientGroundHex": "#5C4E3C",
                "iblIntensity": 0.82,
                "shadowStrength": 0.86,
            },
            "colorGrading": {
                "tonemapper": "ACES",
                "postExposure": 0.04,
                "contrast": 18.0,
                "saturation": -2.0,
                "whiteBalanceTemp": 9.0,
            },
            "readability": {
                "terrainSaturationMul": 0.78,
                "terrainLumaClamp": [0.14, 0.80],
                "propSaturationMul": 0.84,
                "unitSaturationMul": 1.05,
                "houseColorSaturationMul": 0.95,
                "unitRimHighlight": 0.04,
            },
            "atmosphere": {
                "fogStartMeters": 160.0,
                "fogEndMeters": 500.0,
                "fogHeightFalloff": 0.04,
                "fogColorHex": "#D4C7B2",
                "cloudShadowScaleMeters": 260.0,
                "cloudShadowStrength": 0.14,
                "cloudShadowVelocity": [0.011, 0.007],
            },
        },
    )

    # -------------------------------------------------------------------------
    # 3. Four Ready-to-Use Parameterized Biomes
    # -------------------------------------------------------------------------
    write_json(
        BIOME_DIR / "biome_temperate_ra2.biome.json",
        {
            "schemaVersion": 1,
            "id": "biome_temperate_ra2",
            "defaultStyleId": "ra2_temperate_crisp",
            "terrainLayers": [
                {"channel": "R", "materialId": "terrain_tundra_grass"},
                {"channel": "G", "materialId": "terrain_farm_furrows"},
                {"channel": "B", "materialId": "terrain_gravel_coast"},
                {"channel": "A", "materialId": "terrain_mud_road"},
            ],
            "cliff": {"materialId": "terrain_cliff_granite", "slopeStartDeg": 24.0, "slopeFullDeg": 36.0, "triplanarTileMeters": 14.0},
            "water": {
                "shallowColorHex": "#1F6472",
                "deepColorHex": "#082032",
                "absorptionDepthMeters": 5.5,
                "refractionStrength": 0.06,
                "causticsStrength": 0.30,
                "foamIntensity": 1.15,
                "waveHeight": 0.07,
                "waveScale": 0.28,
                "waveSpeed": 0.65,
                "shoreWetHeightMeters": 1.1,
            },
            "scatterPools": [],
        },
    )

    write_json(
        BIOME_DIR / "biome_winter_snow.biome.json",
        {
            "schemaVersion": 1,
            "id": "biome_winter_snow",
            "defaultStyleId": "ra2_winter_clean",
            "terrainLayers": [
                {"channel": "R", "materialId": "terrain_snow_alpine"},
                {"channel": "G", "materialId": "terrain_snow_furrows"},
                {"channel": "B", "materialId": "terrain_snow_path"},
                {"channel": "A", "materialId": "terrain_mud_road"},
            ],
            "cliff": {"materialId": "terrain_cliff_granite", "slopeStartDeg": 25.0, "slopeFullDeg": 37.0, "triplanarTileMeters": 14.0},
            "water": {
                "shallowColorHex": "#1B4152",
                "deepColorHex": "#071520",
                "absorptionDepthMeters": 4.8,
                "refractionStrength": 0.05,
                "causticsStrength": 0.15,
                "foamIntensity": 1.20,
                "waveHeight": 0.06,
                "waveScale": 0.26,
                "waveSpeed": 0.55,
                "shoreWetHeightMeters": 1.0,
            },
            "scatterPools": [],
        },
    )

    write_json(
        BIOME_DIR / "biome_coastal_beach.biome.json",
        {
            "schemaVersion": 1,
            "id": "biome_coastal_beach",
            "defaultStyleId": "ra2_coastal_tactical",
            "terrainLayers": [
                {"channel": "R", "materialId": "terrain_gravel_coast"},
                {"channel": "G", "materialId": "terrain_beach_wet"},
                {"channel": "B", "materialId": "terrain_sand_tracks"},
                {"channel": "A", "materialId": "terrain_tundra_grass"},
            ],
            "cliff": {"materialId": "terrain_cliff_granite", "slopeStartDeg": 24.0, "slopeFullDeg": 36.0, "triplanarTileMeters": 14.0},
            "water": {
                "shallowColorHex": "#12343A",
                "deepColorHex": "#061115",
                "absorptionDepthMeters": 4.0,
                "refractionStrength": 0.04,
                "causticsStrength": 0.14,
                "foamIntensity": 1.45,
                "waveHeight": 0.09,
                "waveScale": 0.30,
                "waveSpeed": 0.78,
                "shoreWetHeightMeters": 1.45,
            },
            "scatterPools": [],
        },
    )

    write_json(
        BIOME_DIR / "biome_arid_desert.biome.json",
        {
            "schemaVersion": 1,
            "id": "biome_arid_desert",
            "defaultStyleId": "ra2_desert_sun",
            "terrainLayers": [
                {"channel": "R", "materialId": "terrain_gravel_coast"},
                {"channel": "G", "materialId": "terrain_desert_ground"},
                {"channel": "B", "materialId": "terrain_desert_cracked"},
                {"channel": "A", "materialId": "terrain_sand_tracks"},
            ],
            "cliff": {"materialId": "terrain_cliff_granite", "slopeStartDeg": 23.0, "slopeFullDeg": 35.0, "triplanarTileMeters": 14.0},
            "water": {
                "shallowColorHex": "#206870",
                "deepColorHex": "#0B2C38",
                "absorptionDepthMeters": 5.5,
                "refractionStrength": 0.06,
                "causticsStrength": 0.32,
                "foamIntensity": 1.05,
                "waveHeight": 0.06,
                "waveScale": 0.25,
                "waveSpeed": 0.60,
                "shoreWetHeightMeters": 1.0,
            },
            "scatterPools": [],
        },
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="Fetch & RA2-calibrate CC0 Poly Haven terrain textures.")
    parser.add_argument("--res", default="1k", choices=["1k", "2k"], help="Texture resolution (1k=1024, 2k=2048).")
    args = parser.parse_args()
    target_size = 1024 if args.res == "1k" else 2048

    print(f"=== CNC_V0 CC0 Terrain Material Pipeline (res={args.res} / {target_size}px) ===", flush=True)

    # 1. Fetch & RA2-calibrate all base CC0 drone-aerial & pure-snow textures in parallel
    jobs = [
        ("snow_02", "snow", 0.45, 0.55, (0.76, 0.96), (0.98, 0.99, 1.02)),
        ("snow_01", "snow_path", 0.42, 0.55, (0.70, 0.93), (0.95, 0.97, 1.01)),
        ("farm_furrows", "farm_furrows", 0.38, 0.82, (0.18, 0.56), (1.0, 1.0, 1.0)),
        ("aerial_grass_rock", "grass", 0.42, 0.92, (0.22, 0.62), (0.94, 1.04, 0.88)),
        ("aerial_beach_01", "sand", 0.42, 0.84, (0.34, 0.72), (1.02, 0.98, 0.90)),
        ("aerial_beach_02", "beach_wet", 0.36, 0.80, (0.20, 0.52), (0.96, 0.94, 0.88)),
        ("aerial_sand", "sand_tracks", 0.40, 0.84, (0.30, 0.68), (1.00, 0.96, 0.88)),
        ("dirt_aerial_02", "dirt", 0.40, 0.80, (0.20, 0.54), (1.0, 1.0, 1.0)),
        ("dry_ground_01", "desert_ground", 0.40, 0.86, (0.32, 0.68), (1.05, 0.97, 0.85)),
        ("mud_cracked_dry_03", "desert_cracked", 0.38, 0.82, (0.34, 0.70), (1.03, 0.96, 0.86)),
        ("aerial_rocks_02", "cliff", 0.35, 0.72, (0.22, 0.62), (1.0, 1.0, 1.0)),
    ]

    results = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
        future_map = {
            pool.submit(process_polyhaven_material, aid, pfx, args.res, target_size, dl, sat, lr, tint): pfx
            for (aid, pfx, dl, sat, lr, tint) in jobs
        }
        for fut in concurrent.futures.as_completed(future_map):
            pfx = future_map[fut]
            results[pfx] = fut.result()
            print(f"  [OK] Packed {pfx}_*.png", flush=True)

    synthesize_pure_snow_furrows(results["snow"], results["farm_furrows"])

    # 2. Write all .mat.json, .style.json, .biome.json definitions
    generate_styles_and_biomes()
    print("=== Done! All CC0 textures, materials, 4 biomes, and 4 styles generated cleanly. ===", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
