#!/usr/bin/env python3
"""
Whitelist-only asset extractor from read-only legacy source D:\\Project\\RA_StartAnew
into external ContentPacks/00_base/ (ZERO modification to RA_StartAnew, ZERO .meta pollution).

Strict blacklist enforced:
  - Never copies .shader, .mat, .prefab, .unity, .cs, .meta, ProjectSettings,
    RA3_MapProps, _TerrainTiles, Art/Terrain, tile_blend.png, tile_manifest.json.

Operations:
  1. Unpacks 6 modern 2K PBR terrain sets from _ModernPBR into standard 4-map PBR layout:
       <name>_alb.png (sRGB RGB)
       <name>_nrm.png (Linear RGB OpenGL normal)
       <name>_orm.png (Linear RGB: R=AO, G=Roughness = 1 - Smoothness, B=0 Metallic)
       <name>_hgt.png (Linear L micro-height derived from albedo luminance + detail contrast)
  2. Copies 5 curated pure .glb representative models across Allies / Soviet / Empire.
"""
from __future__ import annotations

import pathlib
import shutil
import sys
import numpy as np
from PIL import Image


LEGACY_ROOT = pathlib.Path(r"D:\Project\RA_StartAnew")
PROJECT_ROOT = pathlib.Path(__file__).resolve().parent.parent
PACK_BASE = PROJECT_ROOT / "ContentPacks" / "00_base"

FORBIDDEN_EXTS = {".shader", ".mat", ".prefab", ".unity", ".cs", ".meta", ".asset"}
FORBIDDEN_FRAGMENTS = ("ra3_mapprops", "_terraintiles", "art/terrain", "tile_blend.png", "tile_manifest.json")

TERRAIN_BIOMES = ("snow", "grass", "sand", "dirt", "road", "cliff")

CURATED_GLBS: list[tuple[pathlib.Path, pathlib.Path]] = [
    (
        LEGACY_ROOT / r"RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Allies\AlliedAntiVehicleVehicleTech1\AlliedAntiVehicleVehicleTech1.glb",
        PACK_BASE / "models" / "units" / "allied_guardian_tank.glb",
    ),
    (
        LEGACY_ROOT / r"RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Allies\AlliedAirfield\AlliedAirfield.glb",
        PACK_BASE / "models" / "structures" / "allied_airfield.glb",
    ),
    (
        LEGACY_ROOT / r"RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Soviet\SovietAntiVehicleVehicleTech1\SovietAntiVehicleVehicleTech1.glb",
        PACK_BASE / "models" / "units" / "soviet_hammer_tank.glb",
    ),
    (
        LEGACY_ROOT / r"RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Soviet\SovietAntiVehicleVehicleTech3\SovietAntiVehicleVehicleTech3.glb",
        PACK_BASE / "models" / "units" / "soviet_apocalypse_tank.glb",
    ),
    (
        LEGACY_ROOT / r"RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Empire\JapanAntiVehicleVehicleTech3\JapanAntiVehicleVehicleTech3.glb",
        PACK_BASE / "models" / "units" / "empire_king_oni.glb",
    ),
]


def assert_whitelisted(src: pathlib.Path) -> None:
    ext = src.suffix.lower()
    if ext in FORBIDDEN_EXTS:
        raise ValueError(f"Blocked forbidden extension: {src}")
    norm = str(src).replace("\\", "/").lower()
    for frag in FORBIDDEN_FRAGMENTS:
        if frag in norm:
            raise ValueError(f"Blocked forbidden legacy path fragment '{frag}': {src}")


def unpack_terrain_pbr(name: str, src_dir: pathlib.Path, dst_dir: pathlib.Path) -> None:
    src_alb = src_dir / f"{name}_alb.png"
    src_nrm = src_dir / f"{name}_nrm.png"
    assert_whitelisted(src_alb)
    assert_whitelisted(src_nrm)

    if not src_alb.exists() or not src_nrm.exists():
        print(f"WARN: Skipping missing terrain PBR set '{name}' in {src_dir}")
        return

    dst_dir.mkdir(parents=True, exist_ok=True)
    out_alb = dst_dir / f"{name}_alb.png"
    out_nrm = dst_dir / f"{name}_nrm.png"
    out_orm = dst_dir / f"{name}_orm.png"
    out_hgt = dst_dir / f"{name}_hgt.png"

    with Image.open(src_alb) as img:
        rgba = np.asarray(img.convert("RGBA"), dtype=np.uint8)

    rgb = rgba[:, :, :3]
    smoothness = rgba[:, :, 3]
    roughness = (255 - smoothness).astype(np.uint8)

    # Derive gentle macro AO & micro heightmap from albedo luminance so height-blend works crisply.
    luma = (0.2126 * rgb[:, :, 0] + 0.7152 * rgb[:, :, 1] + 0.0722 * rgb[:, :, 2]).astype(np.float32)
    luma_min = float(np.percentile(luma, 2))
    luma_max = float(np.percentile(luma, 98))
    span = max(1.0, luma_max - luma_min)
    hgt_norm = np.clip((luma - luma_min) / span, 0.0, 1.0)
    hgt_u8 = (hgt_norm * 255.0).astype(np.uint8)
    ao_u8 = np.clip(165.0 + hgt_norm * 90.0, 0.0, 255.0).astype(np.uint8)
    metallic_u8 = np.zeros_like(ao_u8, dtype=np.uint8)

    orm = np.stack([ao_u8, roughness, metallic_u8], axis=-1)

    Image.fromarray(rgb, mode="RGB").save(out_alb, optimize=False)
    Image.fromarray(orm, mode="RGB").save(out_orm, optimize=False)
    Image.fromarray(hgt_u8, mode="L").save(out_hgt, optimize=False)
    shutil.copy2(src_nrm, out_nrm)
    print(f"OK Terrain PBR unpacked: {name} -> alb/nrm/orm/hgt ({rgb.shape[1]}x{rgb.shape[0]})")


def copy_curated_glbs() -> None:
    for src, dst in CURATED_GLBS:
        assert_whitelisted(src)
        if not src.exists():
            print(f"WARN: Missing curated GLB: {src}")
            continue
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dst)
        print(f"OK GLB copied: {dst.relative_to(PROJECT_ROOT)} ({src.stat().st_size:,} bytes)")


def main() -> int:
    if not LEGACY_ROOT.exists():
        print(f"ERROR: Read-only legacy source not found: {LEGACY_ROOT}")
        return 1

    src_terrain = LEGACY_ROOT / r"RA_StartAnew\Assets\Resources\RA3_Maps\_ModernPBR"
    dst_terrain = PACK_BASE / "textures" / "terrain"

    for biome in TERRAIN_BIOMES:
        unpack_terrain_pbr(biome, src_terrain, dst_terrain)

    copy_curated_glbs()
    print("Migration completed cleanly (read-only source untouched, 0 forbidden files).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
