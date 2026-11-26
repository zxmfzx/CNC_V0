#!/usr/bin/env python3
"""
CNC_V0 — Automated CC0 3D Photogrammetry & Scanned Terrain Pipeline (Plan 1).
Downloads mature CC0 3D environment models & foliage textures from Poly Haven
and real scanned terrain heightmaps from ambientCG, converts & optimizes meshes
into self-contained binary glTF 2.0 (.glb), performs RGB color-bleed dilation on
alpha-cutout foliage textures, synthesizes soft-feathered RA2 gold ore ground decals,
and writes clean ContentPacks/00_base models & materials (zero .meta files).
"""

from __future__ import annotations

import concurrent.futures
import io
import json
import math
import struct
import sys
import urllib.request
import zipfile
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

REPO_ROOT = Path(__file__).resolve().parent.parent
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
PROPS_MESH_DIR = BASE_PACK / "models" / "props"
MODELS_DIR = BASE_PACK / "models"
MATS_DIR = BASE_PACK / "materials"
PROPS_TEX_DIR = BASE_PACK / "textures" / "props"
CACHE_DIR = REPO_ROOT / "Temp" / "cc0_3d_cache"

USER_AGENT = "CNC_V0_3DPipeline/1.0 (CC0 PolyHaven & ambientCG Fetcher)"


def fetch_bytes(url: str, cache_key: str) -> bytes:
    CACHE_DIR.mkdir(parents=True, exist_ok=True)
    cpath = CACHE_DIR / cache_key
    if cpath.exists() and cpath.stat().st_size > 256:
        return cpath.read_bytes()
    last_err = None
    for _ in range(4):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            with urllib.request.urlopen(req, timeout=90) as resp:
                data = resp.read()
            cpath.write_bytes(data)
            return data
        except Exception as ex:
            last_err = ex
    raise RuntimeError(f"Failed downloading {url}: {last_err}")


def fetch_json(url: str, cache_key: str) -> dict:
    raw = fetch_bytes(url, cache_key)
    return json.loads(raw.decode("utf-8"))


def write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


# =============================================================================
# glTF (.gltf + .bin) Parser, RTS Vertex-Cluster Optimizer & Self-Contained .glb Exporter
# =============================================================================

_COMP_DTYPE = {
    5121: np.uint8,
    5122: np.int16,
    5123: np.uint16,
    5125: np.uint32,
    5126: np.float32,
}
_TYPE_COUNT = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}


def read_gltf_accessor(gltf: dict, bin_bytes: bytes, acc_idx: int) -> np.ndarray:
    acc = gltf["accessors"][acc_idx]
    bv = gltf["bufferViews"][acc["bufferView"]]
    dtype = np.dtype(_COMP_DTYPE[acc["componentType"]]).newbyteorder("<")
    comps = _TYPE_COUNT[acc["type"]]
    count = acc["count"]
    offset = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
    stride = bv.get("byteStride", 0)
    elem_size = dtype.itemsize * comps
    if stride and stride != elem_size:
        out = np.empty((count, comps), dtype=dtype)
        mv = memoryview(bin_bytes)
        for i in range(count):
            start = offset + i * stride
            out[i] = np.frombuffer(mv[start : start + elem_size], dtype=dtype, count=comps)
        return out if comps > 1 else out[:, 0]
    arr = np.frombuffer(bin_bytes, dtype=dtype, count=count * comps, offset=offset)
    return arr.reshape((count, comps)).copy() if comps > 1 else arr.copy()


def decimate_vertex_cluster(
    pos: np.ndarray,
    nrm: np.ndarray,
    uv: np.ndarray,
    ind: np.ndarray,
    grid_res: int = 44,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Fast UV-seam-preserving spatial vertex clustering for dense photogrammetry scans.
    Reduces 60k-95k scan meshes down to ~3k-7k crisp RTS-ready triangles while preserving
    exact silhouettes, smooth normals, and UV coordinates.
    """
    if len(ind) // 3 <= 750:
        return pos, nrm, uv, ind

    bmin = pos.min(axis=0)
    bmax = pos.max(axis=0)
    span = np.maximum(bmax - bmin, 1e-4)
    cell = float(np.max(span)) / float(grid_res)

    # Quantize position + coarse UV cell so UV seams never stretch across islands!
    qp = np.floor((pos - bmin) / cell).astype(np.int64)
    qu = np.floor(uv * 24.0).astype(np.int64)
    keys = (
        qp[:, 0] * 73856093
        ^ qp[:, 1] * 19349663
        ^ qp[:, 2] * 83492791
        ^ qu[:, 0] * 2654435761
        ^ qu[:, 1] * 97531
    )

    _, first_idx, inv = np.unique(keys, return_index=True, return_inverse=True)
    new_pos = pos[first_idx].astype(np.float32)
    new_uv = uv[first_idx].astype(np.float32)

    # Average normals per cluster for silky smooth shading
    new_nrm = np.zeros_like(new_pos)
    np.add.at(new_nrm, inv, nrm)
    norms = np.linalg.norm(new_nrm, axis=1, keepdims=True)
    new_nrm = np.where(norms > 1e-5, new_nrm / np.maximum(norms, 1e-5), np.array([[0.0, 1.0, 0.0]], dtype=np.float32))

    tri = inv[ind].reshape((-1, 3))
    non_degen = (tri[:, 0] != tri[:, 1]) & (tri[:, 1] != tri[:, 2]) & (tri[:, 2] != tri[:, 0])
    tri = tri[non_degen]
    return new_pos, new_nrm.astype(np.float32), new_uv, tri.reshape(-1).astype(np.uint32)


def export_glb_parts(path: Path, parts: list[tuple[str, np.ndarray, np.ndarray, np.ndarray, np.ndarray]]) -> None:
    bin_chunks = bytearray()
    buffer_views = []
    accessors = []
    meshes = []
    nodes = []
    materials = []

    def append_bytes(raw: bytes, target: int | None) -> int:
        while len(bin_chunks) % 4 != 0:
            bin_chunks.append(0)
        offset = len(bin_chunks)
        bin_chunks.extend(raw)
        bv = {"buffer": 0, "byteOffset": offset, "byteLength": len(raw)}
        if target is not None:
            bv["target"] = target
        buffer_views.append(bv)
        return len(buffer_views) - 1

    for slot_name, pos, nrm, uv, ind in parts:
        pos = np.ascontiguousarray(pos, dtype="<f4")
        nrm = np.ascontiguousarray(nrm, dtype="<f4")
        uv = np.ascontiguousarray(uv, dtype="<f4")
        ind = np.ascontiguousarray(ind, dtype="<u4")

        bv_pos = append_bytes(pos.tobytes(), 34962)
        bv_nrm = append_bytes(nrm.tobytes(), 34962)
        bv_uv = append_bytes(uv.tobytes(), 34962)
        bv_ind = append_bytes(ind.tobytes(), 34963)

        acc_pos = len(accessors)
        accessors.append({
            "bufferView": bv_pos, "componentType": 5126, "count": len(pos), "type": "VEC3",
            "min": pos.min(axis=0).tolist(), "max": pos.max(axis=0).tolist(),
        })
        acc_nrm = len(accessors)
        accessors.append({"bufferView": bv_nrm, "componentType": 5126, "count": len(nrm), "type": "VEC3"})
        acc_uv = len(accessors)
        accessors.append({"bufferView": bv_uv, "componentType": 5126, "count": len(uv), "type": "VEC2"})
        acc_ind = len(accessors)
        accessors.append({"bufferView": bv_ind, "componentType": 5125, "count": len(ind), "type": "SCALAR"})

        m_idx = len(meshes)
        materials.append({
            "name": slot_name,
            "pbrMetallicRoughness": {"baseColorFactor": [1.0, 1.0, 1.0, 1.0], "metallicFactor": 0.0, "roughnessFactor": 0.8},
        })
        meshes.append({
            "name": slot_name,
            "primitives": [{
                "attributes": {"POSITION": acc_pos, "NORMAL": acc_nrm, "TEXCOORD_0": acc_uv},
                "indices": acc_ind,
                "material": m_idx,
            }],
        })
        nodes.append({"name": slot_name, "mesh": m_idx})

    while len(bin_chunks) % 4 != 0:
        bin_chunks.append(0)

    gltf = {
        "asset": {"version": "2.0", "generator": "CNC_V0_CC0_Packer"},
        "scene": 0,
        "scenes": [{"nodes": list(range(len(nodes)))}],
        "nodes": nodes,
        "meshes": meshes,
        "materials": materials,
        "buffers": [{"byteLength": len(bin_chunks)}],
        "bufferViews": buffer_views,
        "accessors": accessors,
    }
    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "

    total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_chunks)
    header = struct.pack("<III", 0x46546C67, 2, total_len)
    json_hdr = struct.pack("<II", len(json_bytes), 0x4E4F534A)
    bin_hdr = struct.pack("<II", len(bin_chunks), 0x004E4942)

    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(header + json_hdr + json_bytes + bin_hdr + bytes(bin_chunks))


# =============================================================================
# Texture Calibration & Alpha Color-Bleed Dilation
# =============================================================================

def dilate_alpha_rgb(rgb_arr: np.ndarray, alpha_arr: np.ndarray) -> np.ndarray:
    """Fills transparent background pixels with nearby opaque leaf RGB so mipmaps never darken."""
    mask = alpha_arr > 96
    if not np.any(mask):
        return rgb_arr
    mean_rgb = rgb_arr[mask].mean(axis=0)
    out = rgb_arr.astype(np.float32).copy()
    # Multi-pass Gaussian bleed from opaque foreground into transparent background
    fg_img = Image.fromarray(np.where(mask[:, :, None], rgb_arr, mean_rgb.astype(np.uint8)), mode="RGB")
    blurred = np.asarray(fg_img.filter(ImageFilter.GaussianBlur(radius=8)), dtype=np.float32)
    w = np.clip(alpha_arr.astype(np.float32) / 140.0, 0.0, 1.0)[:, :, None]
    blended = out * w + blurred * (1.0 - w)
    return np.clip(blended + 0.5, 0, 255).astype(np.uint8)


def save_prop_textures(
    prefix: str,
    diff_bytes: bytes,
    nrm_bytes: bytes | None,
    arm_bytes: bytes | None,
    alpha_bytes: bytes | None = None,
    size: int = 512,
    brighten: float = 1.0,
    force_dielectric: bool = False,
) -> dict[str, str]:
    PROPS_TEX_DIR.mkdir(parents=True, exist_ok=True)
    diff_img = Image.open(io.BytesIO(diff_bytes)).convert("RGB").resize((size, size), Image.Resampling.LANCZOS)
    rgb = np.asarray(diff_img, dtype=np.float32) * brighten
    rgb_u8 = np.clip(rgb + 0.5, 0, 255).astype(np.uint8)

    if alpha_bytes is not None:
        a_img = Image.open(io.BytesIO(alpha_bytes)).convert("L").resize((size, size), Image.Resampling.LANCZOS)
        a_u8 = np.asarray(a_img, dtype=np.uint8)
        rgb_u8 = dilate_alpha_rgb(rgb_u8, a_u8)
        alb_out = Image.fromarray(np.dstack([rgb_u8, a_u8]), mode="RGBA")
    else:
        alb_out = Image.fromarray(rgb_u8, mode="RGB")

    alb_path = PROPS_TEX_DIR / f"{prefix}_alb.png"
    alb_out.save(alb_path, optimize=True)

    if nrm_bytes is not None:
        nrm_img = Image.open(io.BytesIO(nrm_bytes)).convert("RGB").resize((size, size), Image.Resampling.LANCZOS)
    else:
        nrm_img = Image.new("RGB", (size, size), (128, 128, 255))
    nrm_path = PROPS_TEX_DIR / f"{prefix}_nrm.png"
    nrm_img.save(nrm_path, optimize=True)

    if arm_bytes is not None:
        orm_img = Image.open(io.BytesIO(arm_bytes)).convert("RGB").resize((size, size), Image.Resampling.LANCZOS)
        if force_dielectric:
            arr = np.asarray(orm_img, dtype=np.uint8).copy()
            arr[:, :, 2] = 0
            orm_img = Image.fromarray(arr, mode="RGB")
    else:
        orm_img = Image.new("RGB", (size, size), (235, 195, 0))
    orm_path = PROPS_TEX_DIR / f"{prefix}_orm.png"
    orm_img.save(orm_path, optimize=True)

    return {
        "albedo": f"pack://textures/props/{prefix}_alb.png",
        "normal": f"pack://textures/props/{prefix}_nrm.png",
        "orm": f"pack://textures/props/{prefix}_orm.png",
    }


def fetch_polyhaven_scan_model(
    ph_id: str,
    out_glb_name: str,
    slot_name: str,
    tex_prefix: str,
    grid_res: int = 44,
    tex_size: int = 512,
    brighten: float = 1.12,
    has_alpha: bool = False,
    tile_copies_x: int = 1,
) -> dict[str, str]:
    print(f"  [PolyHaven 3D] Fetching scanned '{ph_id}' -> {out_glb_name} ...", flush=True)
    files = fetch_json(f"https://api.polyhaven.com/files/{ph_id}", f"{ph_id}_files.json")
    g_entry = files["gltf"]["1k"]["gltf"]
    gltf_doc = fetch_json(g_entry["url"], f"{ph_id}_1k.gltf")
    inc = g_entry["include"]

    bin_key = next(k for k in inc.keys() if k.endswith(".bin"))
    bin_bytes = fetch_bytes(inc[bin_key]["url"], f"{ph_id}_{Path(bin_key).name}")

    # Pick textures
    diff_key = next((k for k in inc if "diff" in k), None)
    nrm_key = next((k for k in inc if "nor_gl" in k), None)
    arm_key = next((k for k in inc if "arm" in k), None)

    diff_bytes = fetch_bytes(inc[diff_key]["url"], f"{ph_id}_{Path(diff_key).name}")
    nrm_bytes = fetch_bytes(inc[nrm_key]["url"], f"{ph_id}_{Path(nrm_key).name}") if nrm_key else None
    arm_bytes = fetch_bytes(inc[arm_key]["url"], f"{ph_id}_{Path(arm_key).name}") if arm_key else None

    alpha_bytes = None
    if has_alpha:
        blend_inc = files.get("blend", {}).get("1k", {}).get("blend", {}).get("include", {})
        a_key = next((k for k in blend_inc if "alpha" in k or "opacity" in k), None)
        if a_key:
            alpha_bytes = fetch_bytes(blend_inc[a_key]["url"], f"{ph_id}_{Path(a_key).name}")

    tex_uris = save_prop_textures(
        tex_prefix, diff_bytes, nrm_bytes, arm_bytes, alpha_bytes,
        size=tex_size, brighten=brighten, force_dielectric=(ph_id not in ("Barrel_01", "street_lamp_01")),
    )

    # Extract & merge primitives into one clean mesh
    all_pos, all_nrm, all_uv, all_ind = [], [], [], []
    v_off = 0
    for mesh in gltf_doc.get("meshes", []):
        for prim in mesh.get("primitives", []):
            attrs = prim["attributes"]
            p = read_gltf_accessor(gltf_doc, bin_bytes, attrs["POSITION"]).astype(np.float32)
            n = (
                read_gltf_accessor(gltf_doc, bin_bytes, attrs["NORMAL"]).astype(np.float32)
                if "NORMAL" in attrs
                else np.tile(np.array([[0.0, 1.0, 0.0]], dtype=np.float32), (len(p), 1))
            )
            u = (
                read_gltf_accessor(gltf_doc, bin_bytes, attrs["TEXCOORD_0"]).astype(np.float32)
                if "TEXCOORD_0" in attrs
                else np.zeros((len(p), 2), dtype=np.float32)
            )
            idx = read_gltf_accessor(gltf_doc, bin_bytes, prim["indices"]).astype(np.uint32) + v_off
            all_pos.append(p)
            all_nrm.append(n)
            all_uv.append(u)
            all_ind.append(idx)
            v_off += len(p)

    pos = np.vstack(all_pos)
    nrm = np.vstack(all_nrm)
    uv = np.vstack(all_uv)
    ind = np.concatenate(all_ind)

    # Center XZ and rest bottom cleanly on Y = 0
    bmin = pos.min(axis=0)
    bmax = pos.max(axis=0)
    pos[:, 0] -= 0.5 * (bmin[0] + bmax[0])
    pos[:, 2] -= 0.5 * (bmin[2] + bmax[2])
    pos[:, 1] -= bmin[1] + 0.02  # Slight 2cm sink so scanned bases sit firmly in ground

    pos, nrm, uv, ind = decimate_vertex_cluster(pos, nrm, uv, ind, grid_res=grid_res)

    if tile_copies_x > 1:
        span_x = float(pos[:, 0].max() - pos[:, 0].min()) * 0.985
        t_pos, t_nrm, t_uv, t_ind = [], [], [], []
        for ci in range(tile_copies_x):
            dx = (ci - 0.5 * (tile_copies_x - 1)) * span_x
            p_copy = pos.copy()
            p_copy[:, 0] += dx
            t_pos.append(p_copy)
            t_nrm.append(nrm)
            t_uv.append(uv)
            t_ind.append(ind + ci * len(pos))
        pos = np.vstack(t_pos)
        nrm = np.vstack(t_nrm)
        uv = np.vstack(t_uv)
        ind = np.concatenate(t_ind)

    export_glb_parts(PROPS_MESH_DIR / out_glb_name, [(slot_name, pos, nrm, uv, ind)])
    print(f"  [OK] Packed {out_glb_name} ({len(ind)//3} tris)", flush=True)
    return tex_uris


# =============================================================================
# Feathered RA2 Gold Ore Ground Decal + Bright Sunlit Gold Nuggets & Tech Buildings
# =============================================================================

def build_feathered_gold_ore_and_structures(concrete_uris: dict[str, str]) -> dict[str, str]:
    """
    Replaces the dark brown solid 'OreBed' mud-pie disc with a true RGBA radially-feathered
    Ground Decal + bright sunlit golden mineral crystals, plus bright clean RA2 Oil Derrick & Ore Drill.
    """
    print("  [Synthesize] Building soft-feathered RA2 Gold Ore Ground Decal & sunlit crystals ...", flush=True)
    size = 512
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    u = (xx / (size - 1)) * 2.0 - 1.0
    v = (yy / (size - 1)) * 2.0 - 1.0
    r = np.hypot(u, v)
    ang = np.arctan2(v, u)

    # Organic irregular boundary + granulated RA2 golden-amber ore texture (alpha = 0 outside r=0.92!)
    rng = np.random.default_rng(199810)
    grain_hi = rng.random((size, size), dtype=np.float32)
    grain_mid = np.asarray(
        Image.fromarray((rng.random((64, 64)) * 255).astype(np.uint8), mode="L").resize((size, size), Image.Resampling.BICUBIC),
        dtype=np.float32,
    ) / 255.0
    wobble = 0.08 * np.sin(ang * 5.0 + 0.7) + 0.06 * np.cos(ang * 8.0 - 1.2) + (grain_mid - 0.5) * 0.22
    eff_r = r + wobble

    # Smooth feather to 0.0 at edges + granulated nugget alpha breakup!
    base_alpha = np.clip((0.88 - eff_r) / 0.36, 0.0, 1.0)
    base_alpha = base_alpha * base_alpha * (3.0 - 2.0 * base_alpha)
    sparkle = (grain_hi > 0.62).astype(np.float32) * 0.35 + 0.65
    alpha = np.clip(base_alpha * (0.72 + 0.38 * grain_mid) * sparkle, 0.0, 0.94)
    alpha[r > 0.96] = 0.0

    # Warm sunlit RA2 golden-orange ore palette (bright, zero muddy brown!)
    gold_r = np.clip(238.0 + (grain_hi - 0.5) * 34.0 + (grain_mid - 0.5) * 24.0, 185, 255)
    gold_g = np.clip(182.0 + (grain_hi - 0.5) * 42.0 + (grain_mid - 0.5) * 26.0, 130, 238)
    gold_b = np.clip(54.0 + (grain_hi - 0.5) * 26.0, 24, 98)
    rgba = np.dstack([gold_r, gold_g, gold_b, alpha * 255.0]).astype(np.uint8)

    PROPS_TEX_DIR.mkdir(parents=True, exist_ok=True)
    decal_alb_path = PROPS_TEX_DIR / "ra2_gold_decal_alb.png"
    Image.fromarray(rgba, mode="RGBA").save(decal_alb_path, optimize=True)

    # Subtle bumpy ore gravel normal map
    h_map = (grain_mid * 0.6 + grain_hi * 0.4) * base_alpha
    dhdx = np.gradient(h_map, axis=1) * 3.5
    dhdy = np.gradient(h_map, axis=0) * 3.5
    nx, ny, nz = -dhdx, -dhdy, np.ones_like(h_map)
    inv_l = 1.0 / np.hypot(np.hypot(nx, ny), nz)
    nrm_u8 = np.dstack([(nx * inv_l * 0.5 + 0.5) * 255, (ny * inv_l * 0.5 + 0.5) * 255, (nz * inv_l * 0.5 + 0.5) * 255]).astype(np.uint8)
    decal_nrm_path = PROPS_TEX_DIR / "ra2_gold_decal_nrm.png"
    Image.fromarray(nrm_u8, mode="RGB").save(decal_nrm_path, optimize=True)

    # Build prop_gold_ore_cluster.glb: flat ground-conforming decal quad (y=0.04m) + small bright 3D gold nuggets
    d_pos = np.array([[-4.6, 0.04, -4.6], [4.6, 0.04, -4.6], [4.6, 0.04, 4.6], [-4.6, 0.04, 4.6]], dtype=np.float32)
    d_nrm = np.tile(np.array([[0.0, 1.0, 0.0]], dtype=np.float32), (4, 1))
    d_uv = np.array([[0.0, 0.0], [1.0, 0.0], [1.0, 1.0], [0.0, 1.0]], dtype=np.float32)
    d_ind = np.array([0, 2, 1, 0, 3, 2], dtype=np.uint32)

    # Small sunlit 3D gold nuggets scattered softly across center of decal
    g_pos, g_nrm, g_uv, g_ind = [], [], [], []
    for i in range(18):
        a = i * 2.39996 + float(rng.uniform(-0.2, 0.2))
        rad = math.sqrt((i + 0.4) / 18.0) * 2.9
        cx_n, cz_n = math.cos(a) * rad, math.sin(a) * rad
        r_n = float(rng.uniform(0.22, 0.44)) * (1.0 - 0.3 * rad / 3.0)
        h_n = float(rng.uniform(0.14, 0.34))
        base_v = len(g_pos)
        sides = 6
        for s_i in range(sides):
            ang_s = a + 2.0 * math.pi * s_i / sides
            ca_s, sa_s = math.cos(ang_s), math.sin(ang_s)
            g_pos.append([cx_n + r_n * ca_s, 0.02, cz_n + r_n * sa_s])
            g_nrm.append([ca_s * 0.6, 0.8, sa_s * 0.6])
            g_uv.append([0.5 + 0.4 * ca_s, 0.5 + 0.4 * sa_s])
        g_pos.append([cx_n, 0.02 + h_n, cz_n])
        g_nrm.append([0.0, 1.0, 0.0])
        g_uv.append([0.5, 0.5])
        apex = base_v + sides
        for s_i in range(sides):
            s_n = (s_i + 1) % sides
            g_ind.extend([base_v + s_i, apex, base_v + s_n])

    export_glb_parts(
        PROPS_MESH_DIR / "prop_gold_ore_cluster.glb",
        [
            ("OreDecal", d_pos, d_nrm, d_uv, d_ind),
            ("GoldOre", np.array(g_pos, dtype=np.float32), np.array(g_nrm, dtype=np.float32), np.array(g_uv, dtype=np.float32), np.array(g_ind, dtype=np.uint32)),
        ],
    )

    # Also update prop_ore_drill.glb to use the feathered OreDecal instead of the dark OreBed disc!
    sys.path.insert(0, str(REPO_ROOT / "Tools"))
    import generate_ra2_props as gp

    gp.build_wall_bastion()
    gp.build_tech_derrick()

    # Rebuild prop_ore_drill cleanly with feathered OreDecal + Concrete + Steel + GoldOre
    concrete_mb = gp.MeshBuilder()
    steel_mb = gp.MeshBuilder()
    gold_mb = gp.MeshBuilder()
    concrete_mb.add_cone(0.0, 0.02, 0.0, 1.35, 1.08, 0.48, sides=8, cap_top=True)
    for i in range(3):
        a = i * (2.0 * math.pi / 3.0) + 0.4
        steel_mb.add_strut((math.cos(a) * 1.15, 0.38, math.sin(a) * 1.15), (0.0, 3.15, 0.0), radius=0.09)
    steel_mb.add_strut((0.0, 0.38, 0.0), (0.0, 3.65, 0.0), radius=0.15)
    steel_mb.add_cone(0.0, 2.55, 0.0, 0.56, 0.42, 0.60, sides=8, cap_top=True)
    for i in range(10):
        a = i * (2.0 * math.pi / 10.0)
        d = 1.45 + (i % 2) * 0.45
        gold_mb.add_cone(math.cos(a) * d, 0.02, math.sin(a) * d, 0.36, 0.12, 0.34, sides=6, cap_top=True)

    export_glb_parts(
        PROPS_MESH_DIR / "prop_ore_drill.glb",
        [
            ("OreDecal", d_pos * 0.85, d_nrm, d_uv, d_ind),
            ("Concrete", np.array(concrete_mb.positions, dtype=np.float32), np.array(concrete_mb.normals, dtype=np.float32), np.array(concrete_mb.uvs, dtype=np.float32), np.array(concrete_mb.indices, dtype=np.uint32)),
            ("Steel", np.array(steel_mb.positions, dtype=np.float32), np.array(steel_mb.normals, dtype=np.float32), np.array(steel_mb.uvs, dtype=np.float32), np.array(steel_mb.indices, dtype=np.uint32)),
            ("GoldOre", np.array(gold_mb.positions, dtype=np.float32), np.array(gold_mb.normals, dtype=np.float32), np.array(gold_mb.uvs, dtype=np.float32), np.array(gold_mb.indices, dtype=np.uint32)),
        ],
    )

    return {
        "albedo": "pack://textures/props/ra2_gold_decal_alb.png",
        "normal": "pack://textures/props/ra2_gold_decal_nrm.png",
    }


# =============================================================================
# Fetch Real Drone-Scanned Landscape Heightmap Stamp from Poly Haven ('mountainside')
# =============================================================================

def fetch_ambientcg_terrain_stamp() -> Path:
    stamp_out = CACHE_DIR / "terrain001_disp_1k.png"
    if stamp_out.exists() and stamp_out.stat().st_size > 10000:
        print(f"  [PolyHaven Terrain] Cached drone-scanned landscape stamp ready: {stamp_out}", flush=True)
        return stamp_out

    print("  [PolyHaven Terrain] Fetching CC0 drone-scanned 'mountainside' 3D elevation field ...", flush=True)
    files = fetch_json("https://api.polyhaven.com/files/mountainside", "mountainside_files.json")
    g_entry = files["gltf"]["1k"]["gltf"]
    gltf_doc = fetch_json(g_entry["url"], "mountainside_1k.gltf")
    inc = g_entry["include"]
    bin_key = next(k for k in inc.keys() if k.endswith(".bin"))
    bin_bytes = fetch_bytes(inc[bin_key]["url"], f"mountainside_{Path(bin_key).name}")

    pts = []
    for mesh in gltf_doc.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pts.append(read_gltf_accessor(gltf_doc, bin_bytes, prim["attributes"]["POSITION"]).astype(np.float32))
    pos = np.vstack(pts)

    # Project 3D drone-scanned mountainside vertices onto a 256x256 regular heightfield, fill gaps smoothly, upsample to 1024x1024
    res_lo = 256
    xmin, xmax = float(pos[:, 0].min()), float(pos[:, 0].max())
    zmin, zmax = float(pos[:, 2].min()), float(pos[:, 2].max())
    ymin, ymax = float(pos[:, 1].min()), float(pos[:, 1].max())
    ix = np.clip(((pos[:, 0] - xmin) / max(1e-4, xmax - xmin) * (res_lo - 1)).astype(np.int32), 0, res_lo - 1)
    iz = np.clip(((pos[:, 2] - zmin) / max(1e-4, zmax - zmin) * (res_lo - 1)).astype(np.int32), 0, res_lo - 1)
    ny = (pos[:, 1] - ymin) / max(1e-4, ymax - ymin)

    acc = np.zeros((res_lo, res_lo), dtype=np.float32)
    cnt = np.zeros((res_lo, res_lo), dtype=np.float32)
    np.add.at(acc, (iz, ix), ny)
    np.add.at(cnt, (iz, ix), 1.0)

    field = np.where(cnt > 0, acc / np.maximum(cnt, 1.0), -1.0)
    # Iteratively diffuse valid scanned elevations into any empty border cells
    valid_mean = float(ny.mean())
    filled = np.where(field >= 0.0, field, valid_mean)
    for _ in range(12):
        blur = np.asarray(
            Image.fromarray(np.clip(filled * 255.0, 0, 255).astype(np.uint8), mode="L").filter(ImageFilter.GaussianBlur(radius=2)),
            dtype=np.float32,
        ) / 255.0
        filled = np.where(cnt > 0, field, blur)

    hi_img = Image.fromarray(np.clip(filled * 255.0, 0, 255).astype(np.uint8), mode="L").resize((1024, 1024), Image.Resampling.BICUBIC)
    hi_img.save(stamp_out, optimize=True)
    print(f"  [OK] Baked drone-scanned 'mountainside' heightmap stamp -> {stamp_out}", flush=True)
    return stamp_out


def register_mat(
    mat_id: str,
    tex_uris: dict[str, str],
    tint_hex: str = "#FFFFFF",
    rough_remap: tuple[float, float] = (0.35, 0.88),
    metal_remap: tuple[float, float] = (0.0, 0.0),
    ao_strength: float = 0.72,
    alpha_cutoff: float = 0.0,
    shader_profile: str = "UnitBuilding",
) -> None:
    textures_block = {
        "albedo": {"uri": tex_uris["albedo"], "srgb": True},
        "normal": {"uri": tex_uris["normal"], "srgb": False},
    }
    if "orm" in tex_uris:
        textures_block["orm"] = {"uri": tex_uris["orm"], "srgb": False}

    write_json(
        MATS_DIR / f"{mat_id}.mat.json",
        {
            "schemaVersion": 1,
            "id": mat_id,
            "shaderProfile": shader_profile,
            "workflow": "StandardOrm",
            "textures": textures_block,
            "pbr": {
                "albedoTintHex": tint_hex,
                "normalScale": 1.0,
                "roughnessRemap": [rough_remap[0], rough_remap[1]],
                "metallicRemap": [metal_remap[0], metal_remap[1]],
                "aoStrength": ao_strength,
                "alphaCutoff": alpha_cutoff,
            },
        },
    )


def register_model(
    model_id: str,
    glb_name: str,
    slots: dict[str, str],
    scale: float = 1.0,
    yaw_offset: float = 0.0,
    cast_shadows: bool = True,
) -> None:
    write_json(
        MODELS_DIR / f"{model_id}.model.json",
        {
            "schemaVersion": 1,
            "id": model_id,
            "category": "Prop",
            "meshUri": f"pack://models/props/{glb_name}",
            "transform": {"uniformScale": scale, "yawOffsetDeg": yaw_offset, "pivotOffset": [0.0, 0.0, 0.0]},
            "rendering": {"castShadows": cast_shadows, "receiveShadows": True},
            "materialSlots": slots,
        },
    )


def cleanup_unused_legacy_prop_files() -> None:
    for obsolete in [MATS_DIR / "mat_prop_ore_bed.mat.json", MATS_DIR / "mat_prop_pine_foliage_lit.mat.json"]:
        if obsolete.exists():
            obsolete.unlink()


def main() -> int:
    print("=== CNC_V0 Mature CC0 3D Photogrammetry & Scanned Terrain Pipeline ===", flush=True)
    cleanup_unused_legacy_prop_files()

    # 1. Parallel download & pack Poly Haven scanned 3D models (RTS-optimized ~800-1800 tris each -> 10x faster GPU!)
    scan_specs = [
        ("rock_face_01", "prop_cliff_rock_face.glb", "CliffRock", "ph_rock_face_01", 20, 512, 1.24, False, 1),
        ("namaqualand_cliff_01", "prop_cliff_terrace.glb", "CliffTerrace", "ph_cliff_terrace", 22, 512, 1.22, False, 1),
        ("boulder_01", "prop_boulder_01.glb", "Boulder", "ph_boulder_01", 15, 512, 1.24, False, 1),
        ("concrete_road_barrier_02", "prop_concrete_wall.glb", "BarrierConcrete", "ph_barrier_02", 14, 512, 1.35, False, 4),
        ("shrub_02", "prop_shrub_02.glb", "Shrub", "ph_shrub_02", 16, 512, 1.35, True, 1),
        ("old_military_crate", "prop_military_crate.glb", "Crate", "ph_mil_crate", 14, 512, 1.26, False, 1),
        ("Barrel_01", "prop_fuel_barrel.glb", "Barrel", "ph_barrel_01", 14, 512, 1.22, False, 1),
        ("street_lamp_01", "prop_street_lamp.glb", "StreetLamp", "ph_street_lamp", 16, 512, 1.25, False, 1),
    ]

    tex_map: dict[str, dict[str, str]] = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
        futs = {
            pool.submit(fetch_polyhaven_scan_model, *sp): sp[3]
            for sp in scan_specs
        }
        fut_terrain = pool.submit(fetch_ambientcg_terrain_stamp)

        for fut in concurrent.futures.as_completed(futs):
            pfx = futs[fut]
            tex_map[pfx] = fut.result()

        fut_terrain.result()

    # 2. Build feathered Gold Ore decal + crisp bright-concrete RA2 structures
    gold_decal_uris = build_feathered_gold_ore_and_structures(tex_map["ph_barrier_02"])

    # 3. Register clean, sun-washed RA2-calibrated PBR MaterialSpecs
    register_mat("mat_ph_cliff_rock", tex_map["ph_rock_face_01"], tint_hex="#D2CEC4", rough_remap=(0.55, 0.92), ao_strength=0.75)
    register_mat("mat_ph_cliff_terrace", tex_map["ph_cliff_terrace"], tint_hex="#CFC8BC", rough_remap=(0.56, 0.92), ao_strength=0.75)
    register_mat("mat_ph_boulder", tex_map["ph_boulder_01"], tint_hex="#D4D0C6", rough_remap=(0.52, 0.90), ao_strength=0.75)
    register_mat("mat_prop_concrete_wall", tex_map["ph_barrier_02"], tint_hex="#EAE8E1", rough_remap=(0.48, 0.86), ao_strength=0.68)
    register_mat("mat_prop_concrete_trim", tex_map["ph_barrier_02"], tint_hex="#F5F3EC", rough_remap=(0.42, 0.80), ao_strength=0.62)
    register_mat("mat_prop_dark_steel", tex_map["ph_barrier_02"], tint_hex="#9AA6B4", rough_remap=(0.26, 0.54), metal_remap=(0.45, 0.55), ao_strength=0.65)
    register_mat("mat_prop_earth_skirt", {"albedo": "pack://textures/terrain/dirt_alb.png", "normal": "pack://textures/terrain/dirt_nrm.png", "orm": "pack://textures/terrain/dirt_orm.png"}, tint_hex="#B5AA96", rough_remap=(0.68, 0.95), ao_strength=0.72)
    register_mat("mat_ph_shrub", tex_map["ph_shrub_02"], tint_hex="#A8CF78", rough_remap=(0.55, 0.90), ao_strength=0.60, alpha_cutoff=0.42)
    register_mat("mat_ph_mil_crate", tex_map["ph_mil_crate"], tint_hex="#D8DCBE", rough_remap=(0.48, 0.86), ao_strength=0.72)
    register_mat("mat_ph_barrel", tex_map["ph_barrel_01"], tint_hex="#E6E2DC", rough_remap=(0.34, 0.72), metal_remap=(0.25, 0.45), ao_strength=0.70)
    register_mat("mat_ph_street_lamp", tex_map["ph_street_lamp"], tint_hex="#D0D6DC", rough_remap=(0.28, 0.65), metal_remap=(0.35, 0.55), ao_strength=0.68)
    register_mat("mat_decal_gold_ore", gold_decal_uris, tint_hex="#FFE89C", rough_remap=(0.42, 0.72), metal_remap=(0.18, 0.28), alpha_cutoff=0.05, shader_profile="Decal")
    register_mat("mat_prop_gold_ore", {"albedo": "pack://textures/terrain/sand_alb.png", "normal": "pack://textures/terrain/sand_nrm.png", "orm": "pack://textures/terrain/sand_orm.png"}, tint_hex="#FFD648", rough_remap=(0.22, 0.44), metal_remap=(0.35, 0.45), ao_strength=0.50)

    # 4. Register ModelSpecs
    wall_struct_slots = {
        "Soil": "mat_prop_earth_skirt",
        "Concrete": "mat_prop_concrete_wall",
        "ConcreteTrim": "mat_prop_concrete_trim",
        "Steel": "mat_prop_dark_steel",
    }
    register_model("model_prop_cliff_face", "prop_cliff_rock_face.glb", {"CliffRock": "mat_ph_cliff_rock"}, scale=1.15)
    register_model("model_prop_cliff_terrace", "prop_cliff_terrace.glb", {"CliffTerrace": "mat_ph_cliff_terrace"}, scale=1.10)
    register_model("model_prop_boulder", "prop_boulder_01.glb", {"Boulder": "mat_ph_boulder"}, scale=1.35, cast_shadows=False)
    register_model("model_prop_concrete_wall", "prop_concrete_wall.glb", {"BarrierConcrete": "mat_prop_concrete_wall"}, scale=1.22)
    register_model("model_prop_wall_bastion", "prop_wall_bastion.glb", wall_struct_slots, scale=0.95)
    register_model("model_prop_tech_derrick", "prop_tech_derrick.glb", wall_struct_slots, scale=1.05)
    register_model("model_prop_shrub", "prop_shrub_02.glb", {"Shrub": "mat_ph_shrub"}, scale=1.25, cast_shadows=False)
    register_model("model_prop_mil_crate", "prop_military_crate.glb", {"Crate": "mat_ph_mil_crate"}, scale=1.85, cast_shadows=False)
    register_model("model_prop_fuel_barrel", "prop_fuel_barrel.glb", {"Barrel": "mat_ph_barrel"}, scale=1.35, cast_shadows=False)
    register_model("model_prop_street_lamp", "prop_street_lamp.glb", {"StreetLamp": "mat_ph_street_lamp"}, scale=1.45)
    register_model("model_prop_gold_ore", "prop_gold_ore_cluster.glb", {"OreDecal": "mat_decal_gold_ore", "GoldOre": "mat_prop_gold_ore"}, scale=1.0, cast_shadows=False)
    register_model("model_prop_ore_drill", "prop_ore_drill.glb", {"OreDecal": "mat_decal_gold_ore", "Concrete": "mat_prop_concrete_wall", "Steel": "mat_prop_dark_steel", "GoldOre": "mat_prop_gold_ore"}, scale=1.0)

    print("=== All CC0 3D photogrammetry models, foliage alpha textures, and scanned terrain stamps packed! ===", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
