#!/usr/bin/env python3
"""
Deterministic RA3 Empire (Rising Sun) full-roster importer for CNC_V0.
Imports all 22 missing Empire entities (21 buildable + Giga-Fortress Head transform form)
from D:\\Project\\RA_StartAnew into ContentPacks/00_base/:
  - Cleans GLB meshes (strips DefaultW3D/FX quads, JUEgg, underwater JBPlatform, *_DIE_SKN, Segway, stacked Giga-Fortress forms)
  - Bakes smooth vertex TANGENTs (VEC4 float32) for URP normal mapping & RenderingPipelineTests
  - Cleans material slot names & animation clips (Idle / Move / FirePrimary)
  - Copies split PBR textures (albedo / normal / spec / housemask) & generates *.mat.json
  - Resizes official RA3 Cameos (222x180) & Portraits (314x272)
  - Generates *.model.json, new Empire *.weapon.json, and *.entity.json
"""
from __future__ import annotations

import json
import math
import os
import pathlib
import shutil
import struct
from typing import Any

import numpy as np
from PIL import Image

CNC_ROOT = pathlib.Path(__file__).resolve().parent.parent
PACK_ROOT = CNC_ROOT / "ContentPacks" / "00_base"
RA_ROOT = pathlib.Path(r"D:\Project\RA_StartAnew\RA_StartAnew")
RA_GLB_DIR = RA_ROOT / "Assets" / "Art" / "UnitsAndStructures_GLB" / "Empire"
RA_SHARED_TEX = RA_ROOT / "Assets" / "Art" / "SharedTextures"
RA_CAMEO_DIR = RA_ROOT / "Assets" / "Resources" / "RA3_UI" / "Cameos"
RA_PORTRAIT_DIR = RA_ROOT / "Assets" / "Resources" / "RA3_UI" / "Portraits"

OUT_GLB_DIR = PACK_ROOT / "models" / "empire"
OUT_MODEL_DIR = PACK_ROOT / "models"
OUT_MAT_DIR = PACK_ROOT / "materials"
OUT_TEX_DIR = PACK_ROOT / "textures" / "units_structures"
OUT_CAMEO_DIR = PACK_ROOT / "ui" / "cameos"
OUT_PORTRAIT_DIR = PACK_ROOT / "ui" / "portraits"
OUT_ENTITY_DIR = PACK_ROOT / "entities"
OUT_WEAPON_DIR = PACK_ROOT / "weapons"

COMPONENT_TYPE_TO_DTYPE = {
    5120: np.int8,
    5121: np.uint8,
    5122: np.int16,
    5123: np.uint16,
    5125: np.uint32,
    5126: np.float32,
}
TYPE_TO_COMPONENTS = {
    "SCALAR": 1,
    "VEC2": 2,
    "VEC3": 3,
    "VEC4": 4,
    "MAT2": 4,
    "MAT3": 9,
    "MAT4": 16,
}

# Build lowercase texture lookup map from RA_StartAnew SharedTextures
SHARED_TEX_MAP: dict[str, pathlib.Path] = {}
if RA_SHARED_TEX.is_dir():
    for p in RA_SHARED_TEX.iterdir():
        if p.suffix.lower() == ".png":
            SHARED_TEX_MAP[p.name.lower()] = p


def extract_clean_mat_name(raw_name: str) -> str:
    """Convert 'RA3_JBNavalYard__BuildingsJapan' -> 'JBNavalYard'."""
    name = raw_name or "Material"
    if name.startswith("RA3_"):
        name = name[4:]
    if "__" in name:
        name = name.split("__", 1)[0]
    return name


def is_fx_material(raw_name: str) -> bool:
    low = (raw_name or "").lower()
    if "__defaultw3d" in low or "__basicw3d" in low:
        return True
    clean = extract_clean_mat_name(raw_name).lower()
    if clean.startswith(("fx", "ex")):
        return True
    return False


def should_keep_mesh(cid: str, mesh_name: str) -> bool:
    up = (mesh_name or "").upper()
    if cid == "JapanGigaFortress":
        return up == "JUFORTRESSSHIP_SKN__NEWSKIN"
    if cid == "JapanGigaFortressHead":
        return up == "JUFORTRESSSHIPHEAD_SKN__NEWSKIN_SHIT"
    if cid == "JapanWallPiece":
        return up == "JBWALLHUB_SKN__NEWSKIN"
    if cid == "JapanEngineer":
        return up.startswith("JUENGINEER_SKN__")
    # Global strip rules matching existing CNC_V0 clean Empire models
    strip_tokens = (
        "JUEGG_",
        "JUMCV_TRANS",
        "FLYING_SKN",
        "_TRANS__",
        "_TRANS2__",
        "_AIR_SKN__",
        "_PLATFORM_SKN",
        "_DIE_SKN",
        "FXINVISBONE",
        "__ADDITIVEFX",
        "__SEARCHLIGHT",
        "__FX_",
        "__FXBLADE",
        "_LIGHTS__",
        "_FX__",
        "CHARGEFX",
        "__PLANE01",
        "__PLANE02",
        "NEWSKIN_CANOPY",
    )
    for tok in strip_tokens:
        if tok in up:
            return False
    return True


def read_accessor_array(gltf: dict[str, Any], bin_data: bytes, acc_idx: int) -> np.ndarray:
    acc = gltf["accessors"][acc_idx]
    bv = gltf["bufferViews"][acc["bufferView"]]
    dtype = np.dtype(COMPONENT_TYPE_TO_DTYPE[acc["componentType"]])
    ncomp = TYPE_TO_COMPONENTS[acc["type"]]
    count = int(acc["count"])
    offset = int(bv.get("byteOffset", 0)) + int(acc.get("byteOffset", 0))
    stride = bv.get("byteStride")
    elem_size = dtype.itemsize * ncomp

    if stride is None or stride == elem_size:
        arr = np.frombuffer(bin_data, dtype=dtype, count=count * ncomp, offset=offset)
        return arr.reshape((count, ncomp)) if ncomp > 1 else arr.copy()

    out = np.empty((count, ncomp) if ncomp > 1 else (count,), dtype=dtype)
    for i in range(count):
        row = np.frombuffer(bin_data, dtype=dtype, count=ncomp, offset=offset + i * stride)
        out[i] = row if ncomp > 1 else row[0]
    return out


def compute_vertex_tangents(
    positions: np.ndarray,
    normals: np.ndarray,
    uvs: np.ndarray | None,
    indices: np.ndarray | None,
) -> np.ndarray:
    """Compute Lengyel / MikkTSpace-compatible per-vertex VEC4 tangents (xyz + handedness w)."""
    n_verts = positions.shape[0]
    pos = positions.astype(np.float64)
    nrm = normals.astype(np.float64)
    if uvs is None:
        uv = np.zeros((n_verts, 2), dtype=np.float64)
    else:
        uv = uvs.astype(np.float64)

    if indices is None:
        tris = np.arange(n_verts, dtype=np.int64)
    else:
        tris = indices.astype(np.int64).reshape(-1)
    n_tri = tris.shape[0] // 3
    tris = tris[: n_tri * 3].reshape((n_tri, 3))

    tan1 = np.zeros((n_verts, 3), dtype=np.float64)
    tan2 = np.zeros((n_verts, 3), dtype=np.float64)

    if n_tri > 0:
        i0, i1, i2 = tris[:, 0], tris[:, 1], tris[:, 2]
        v0, v1, v2 = pos[i0], pos[i1], pos[i2]
        w0, w1, w2 = uv[i0], uv[i1], uv[i2]

        e1 = v1 - v0
        e2 = v2 - v0
        du1 = w1[:, 0] - w0[:, 0]
        dv1 = w1[:, 1] - w0[:, 1]
        du2 = w2[:, 0] - w0[:, 0]
        dv2 = w2[:, 1] - w0[:, 1]

        det = du1 * dv2 - du2 * dv1
        valid = np.abs(det) > 1e-10
        inv_det = np.where(valid, 1.0 / np.where(valid, det, 1.0), 0.0)

        sdir = (dv2[:, None] * e1 - dv1[:, None] * e2) * inv_det[:, None]
        tdir = (du1[:, None] * e2 - du2[:, None] * e1) * inv_det[:, None]

        np.add.at(tan1, i0, sdir)
        np.add.at(tan1, i1, sdir)
        np.add.at(tan1, i2, sdir)
        np.add.at(tan2, i0, tdir)
        np.add.at(tan2, i1, tdir)
        np.add.at(tan2, i2, tdir)

    # Gram-Schmidt orthogonalize
    n_len = np.linalg.norm(nrm, axis=1, keepdims=True)
    n_unit = np.where(n_len > 1e-8, nrm / np.where(n_len > 1e-8, n_len, 1.0), np.array([[0.0, 1.0, 0.0]]))

    dot_nt = np.sum(n_unit * tan1, axis=1, keepdims=True)
    t_ortho = tan1 - n_unit * dot_nt
    t_len = np.linalg.norm(t_ortho, axis=1, keepdims=True)

    # Fallback tangent perpendicular to normal for degenerate UVs
    alt_axis = np.where(np.abs(n_unit[:, 0:1]) < 0.9, np.array([[1.0, 0.0, 0.0]]), np.array([[0.0, 1.0, 0.0]]))
    fallback = np.cross(n_unit, alt_axis)
    fb_len = np.linalg.norm(fallback, axis=1, keepdims=True)
    fallback = fallback / np.where(fb_len > 1e-8, fb_len, 1.0)

    t_unit = np.where(t_len > 1e-8, t_ortho / np.where(t_len > 1e-8, t_len, 1.0), fallback)
    handedness = np.where(np.sum(np.cross(n_unit, tan1) * tan2, axis=1) < 0.0, -1.0, 1.0)

    out = np.empty((n_verts, 4), dtype=np.float32)
    out[:, :3] = t_unit.astype(np.float32)
    out[:, 3] = handedness.astype(np.float32)
    return out


def pick_primary_animations(anims: list[dict[str, Any]]) -> list[tuple[str, str, dict[str, Any], bool]]:
    """Select best Idle, Move, FirePrimary clip from GLB animations."""
    picked: dict[str, tuple[str, dict[str, Any], bool]] = {}

    def score_idle(raw_id: str) -> int:
        up = raw_id.upper()
        if "BIDA" in up:
            return 100
        if "AIDA" in up:
            return 85
        if "IDLA" in up or "IDLE" in up:
            return 75
        if "READY" in up:
            return 60
        return 50

    def score_move(raw_id: str) -> int:
        up = raw_id.upper()
        if "WATER" in up:
            return 10
        if "RUNA" in up or "MOVA" in up or "WLKA" in up:
            return 100
        if "MOVE" in up:
            return 80
        return 50

    def score_attack(raw_id: str) -> int:
        up = raw_id.upper()
        if "WATER" in up:
            return 10
        if "ATKA" in up:
            return 100
        if "ATK" in up:
            return 80
        return 50

    best_scores = {"Idle": -1, "Move": -1, "FirePrimary": -1}
    for anim in anims:
        full_name = anim.get("name", "")
        tail = full_name.split("|")[-1]
        if "__" in tail:
            state, raw_id = tail.split("__", 1)
        else:
            state, raw_id = tail, tail

        st_low = state.lower()
        if st_low == "idle":
            sc = score_idle(raw_id)
            if sc > best_scores["Idle"]:
                best_scores["Idle"] = sc
                picked["Idle"] = (f"Idle__{raw_id}", anim, True)
        elif st_low == "move":
            sc = score_move(raw_id)
            if sc > best_scores["Move"]:
                best_scores["Move"] = sc
                picked["Move"] = (f"Move__{raw_id}", anim, True)
        elif st_low == "attack":
            sc = score_attack(raw_id)
            if sc > best_scores["FirePrimary"]:
                best_scores["FirePrimary"] = sc
                picked["FirePrimary"] = (f"FirePrimary__{raw_id}", anim, True)

    result = []
    for key in ("FirePrimary", "Idle", "Move"):
        if key in picked:
            clip_name, anim_obj, loop = picked[key]
            result.append((key, clip_name, anim_obj, loop))
    return result


def clean_and_bake_glb(cid: str, src_glb: pathlib.Path, dst_glb: pathlib.Path) -> dict[str, Any]:
    """Strip FX/egg/platform/death meshes, rename materials, bake TANGENTs, filter animations."""
    raw = src_glb.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67, f"Invalid GLB magic in {src_glb}"

    json_len, json_type = struct.unpack_from("<II", raw, 12)
    assert json_type == 0x4E4F534A
    gltf = json.loads(raw[20 : 20 + json_len].decode("utf-8"))

    bin_offset = 20 + json_len
    bin_len, bin_type = struct.unpack_from("<II", raw, bin_offset)
    assert bin_type == 0x004E4942
    bin_buf = bytearray(raw[bin_offset + 8 : bin_offset + 8 + bin_len])
    while len(bin_buf) % 4 != 0:
        bin_buf.append(0)

    old_materials = gltf.get("materials", [])
    new_materials: list[dict[str, Any]] = []
    mat_name_to_new_idx: dict[str, int] = {}

    def get_or_add_material(old_idx: int | None) -> int | None:
        if old_idx is None:
            return None
        old_m = old_materials[old_idx]
        clean_name = extract_clean_mat_name(old_m.get("name", ""))
        if clean_name not in mat_name_to_new_idx:
            mat_name_to_new_idx[clean_name] = len(new_materials)
            # Strip embedded texture refs since CNC_V0 binds external *.mat.json via materialSlots
            new_materials.append(
                {
                    "name": clean_name,
                    "pbrMetallicRoughness": {
                        "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                        "metallicFactor": 0.1,
                        "roughnessFactor": 0.65,
                    },
                }
            )
        return mat_name_to_new_idx[clean_name]

    # Filter meshes & primitives + bake TANGENTs
    old_meshes = gltf.get("meshes", [])
    new_meshes: list[dict[str, Any]] = []
    old_mesh_to_new: dict[int, int] = {}

    bounds_min = np.array([1e9, 1e9, 1e9], dtype=np.float64)
    bounds_max = np.array([-1e9, -1e9, -1e9], dtype=np.float64)

    for mi, mesh in enumerate(old_meshes):
        mname = mesh.get("name", "")
        if not should_keep_mesh(cid, mname):
            continue
        kept_prims = []
        for prim in mesh.get("primitives", []):
            mat_idx = prim.get("material")
            raw_mat_name = old_materials[mat_idx].get("name", "") if mat_idx is not None else ""
            if is_fx_material(raw_mat_name):
                continue

            attrs = dict(prim.get("attributes", {}))
            if "POSITION" not in attrs:
                continue

            pos_arr = read_accessor_array(gltf, bytes(bin_buf), attrs["POSITION"])
            if pos_arr.shape[0] > 0:
                bounds_min = np.minimum(bounds_min, pos_arr.min(axis=0))
                bounds_max = np.maximum(bounds_max, pos_arr.max(axis=0))

            # Drop unused TEXCOORD_1 if present to keep GLB lean
            attrs.pop("TEXCOORD_1", None)

            # Bake TANGENT if missing
            if "TANGENT" not in attrs:
                if "NORMAL" in attrs:
                    nrm_arr = read_accessor_array(gltf, bytes(bin_buf), attrs["NORMAL"])
                else:
                    nrm_arr = np.tile(np.array([[0.0, 1.0, 0.0]], dtype=np.float32), (pos_arr.shape[0], 1))
                uv_arr = (
                    read_accessor_array(gltf, bytes(bin_buf), attrs["TEXCOORD_0"])
                    if "TEXCOORD_0" in attrs
                    else None
                )
                idx_arr = (
                    read_accessor_array(gltf, bytes(bin_buf), prim["indices"])
                    if "indices" in prim
                    else None
                )
                tan_arr = compute_vertex_tangents(pos_arr, nrm_arr, uv_arr, idx_arr)
                tan_bytes = tan_arr.tobytes()
                byte_off = len(bin_buf)
                bin_buf.extend(tan_bytes)
                while len(bin_buf) % 4 != 0:
                    bin_buf.append(0)

                bv_idx = len(gltf["bufferViews"])
                gltf["bufferViews"].append(
                    {
                        "buffer": 0,
                        "byteOffset": byte_off,
                        "byteLength": len(tan_bytes),
                        "target": 34962,
                    }
                )
                acc_idx = len(gltf["accessors"])
                gltf["accessors"].append(
                    {
                        "bufferView": bv_idx,
                        "componentType": 5126,
                        "count": int(tan_arr.shape[0]),
                        "type": "VEC4",
                    }
                )
                attrs["TANGENT"] = acc_idx

            new_prim = dict(prim)
            new_prim["attributes"] = attrs
            new_prim["material"] = get_or_add_material(mat_idx)
            kept_prims.append(new_prim)

        if kept_prims:
            old_mesh_to_new[mi] = len(new_meshes)
            new_meshes.append({"name": mname, "primitives": kept_prims})

    assert new_meshes, f"No kept meshes for {cid}!"

    # Remap node mesh indices (remove mesh refs for stripped meshes)
    for node in gltf.get("nodes", []):
        if "mesh" in node:
            old_mi = node["mesh"]
            if old_mi in old_mesh_to_new:
                node["mesh"] = old_mesh_to_new[old_mi]
            else:
                node.pop("mesh", None)
                node.pop("skin", None)

    gltf["meshes"] = new_meshes
    gltf["materials"] = new_materials
    # Remove unused textures/images/samplers embedded in source GLB (external PBR materials are used)
    gltf.pop("textures", None)
    gltf.pop("images", None)
    gltf.pop("samplers", None)

    # Filter & rename primary animations
    selected_anims = pick_primary_animations(gltf.get("animations", []))
    new_anims = []
    anim_bindings: dict[str, dict[str, Any]] = {}
    for logical_key, clip_name, anim_obj, loop in selected_anims:
        a_copy = dict(anim_obj)
        a_copy["name"] = clip_name
        new_anims.append(a_copy)
        anim_bindings[logical_key] = {"clip": clip_name, "loop": loop}
    if new_anims:
        gltf["animations"] = new_anims
    else:
        gltf.pop("animations", None)

    # Collect turret / muzzle socket names from nodes
    muzzles: list[str] = []
    turret_bone: str | None = None
    for node in gltf.get("nodes", []):
        nn = node.get("name", "")
        up = nn.upper()
        if ("FX_WEAPON" in up or "MUZZLE" in up or "FIREPOINT" in up) and nn not in muzzles:
            muzzles.append(nn)
        if turret_bone is None and up in ("TURRET", "B_TURRET", "TURRET01", "BONE_TURRET", "GUN_TURRET"):
            turret_bone = nn

    gltf["buffers"][0]["byteLength"] = len(bin_buf)

    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "

    out_total = 12 + 8 + len(json_bytes) + 8 + len(bin_buf)
    dst_glb.parent.mkdir(parents=True, exist_ok=True)
    with open(dst_glb, "wb") as f:
        f.write(struct.pack("<III", 0x46546C67, 2, out_total))
        f.write(struct.pack("<II", len(json_bytes), 0x4E4F534A))
        f.write(json_bytes)
        f.write(struct.pack("<II", len(bin_buf), 0x004E4942))
        f.write(bin_buf)

    return {
        "material_slots": list(mat_name_to_new_idx.keys()),
        "animations": anim_bindings,
        "muzzles": muzzles[:4],
        "turret_bone": turret_bone,
        "bounds_min": bounds_min.tolist(),
        "bounds_max": bounds_max.tolist(),
    }


def ensure_material_and_textures(slot_name: str) -> str:
    """Ensure mat_ra3_<slot_lower>.mat.json and referenced textures exist."""
    low = slot_name.lower()
    mat_id = f"mat_ra3_{low}"
    mat_path = OUT_MAT_DIR / f"{mat_id}.mat.json"
    if mat_path.exists():
        return mat_id

    def copy_tex(src_key: str, dst_suffix: str) -> str | None:
        src = SHARED_TEX_MAP.get(src_key.lower())
        if src is None:
            return None
        dst_name = f"{low}_{dst_suffix}.png"
        dst = OUT_TEX_DIR / dst_name
        if not dst.exists():
            OUT_TEX_DIR.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)
        return f"pack://textures/units_structures/{dst_name}"

    alb_uri = copy_tex(f"{slot_name}_albedo.png", "albedo")
    nrm_uri = copy_tex(f"{slot_name}_nrm_normal.png", "normal")
    spm_uri = copy_tex(f"{slot_name}_spm_spec.png", "spec")
    hm_uri = copy_tex(f"{slot_name}_housemask.png", "housemask")

    assert alb_uri is not None, f"Missing albedo texture in SharedTextures for '{slot_name}'"

    textures: dict[str, Any] = {"albedo": {"uri": alb_uri, "srgb": True}}
    has_spec_remap = nrm_uri is not None and spm_uri is not None
    if nrm_uri:
        textures["normal"] = {"uri": nrm_uri, "srgb": False}
    if spm_uri:
        textures["specular"] = {"uri": spm_uri, "srgb": False}
    if hm_uri:
        textures["houseMask"] = {"uri": hm_uri, "srgb": False}

    is_inf = low.startswith(("juantiinfantry", "juantivehicleinfantry", "juinfiltration", "jucommando", "juengineer", "juarcher", "juscoutinfantry"))
    mat_doc = {
        "schemaVersion": 1,
        "id": mat_id,
        "shaderProfile": "UnitBuilding",
        "workflow": "SpecRemap" if has_spec_remap else "StandardOrm",
        "textures": textures,
        "pbr": {
            "albedoTintHex": "#FFFFFF",
            "normalScale": 1.45 if nrm_uri else 1.0,
            "roughnessRemap": [0.52, 0.84] if is_inf else [0.36, 0.76],
            "metallicRemap": [0.01, 0.08] if is_inf else [0.02, 0.16],
            "aoStrength": 0.8,
        },
    }
    mat_path.write_text(json.dumps(mat_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    return mat_id


def center_crop_resize(src: pathlib.Path, dst: pathlib.Path, target_w: int, target_h: int, inset_px: int = 0) -> None:
    im = Image.open(src).convert("RGBA")
    sw, sh = im.size
    if inset_px > 0 and sw > inset_px * 2 and sh > inset_px * 2:
        im = im.crop((inset_px, inset_px, sw - inset_px, sh - inset_px))
        sw, sh = im.size
    target_ratio = target_w / target_h
    src_ratio = sw / sh
    if src_ratio > target_ratio:
        new_w = int(round(sh * target_ratio))
        left = (sw - new_w) // 2
        im = im.crop((left, 0, left + new_w, sh))
    else:
        new_h = int(round(sw / target_ratio))
        top = (sh - new_h) // 2
        im = im.crop((0, top, sw, top + new_h))
    im = im.resize((target_w, target_h), Image.Resampling.LANCZOS)
    dst.parent.mkdir(parents=True, exist_ok=True)
    im.save(dst, "PNG")


# =====================================================================
# NEW EMPIRE WEAPONS (8 authentic RA3 Rising Sun weapons)
# =====================================================================
NEW_WEAPONS: list[dict[str, Any]] = [
    {
        "schemaVersion": 1,
        "id": "wpn_drone_pulse",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 18.0,
        "reloadSec": 0.9,
        "damage": 12.0,
        "damageType": "SmallArms",
        "targetDomains": ["Land", "Naval", "Air"],
        "deliveryType": "Instant",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 0.0,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_plasma_cutter",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 24.0,
        "reloadSec": 1.35,
        "damage": 58.0,
        "damageType": "ArmorPiercing",
        "targetDomains": ["Land", "Naval"],
        "deliveryType": "Beam",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 0.0,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": False,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_energy_bow",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 30.0,
        "reloadSec": 1.1,
        "damage": 38.0,
        "damageType": "HighExplosive",
        "targetDomains": ["Land", "Naval", "Air"],
        "deliveryType": "Missile",
        "projectileSpeed": 72.0,
        "gravityMul": 0.15,
        "splashRadiusMeters": 0.8,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_shuriken_katana",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 20.0,
        "reloadSec": 0.75,
        "damage": 85.0,
        "damageType": "SmallArms",
        "targetDomains": ["Land"],
        "deliveryType": "Instant",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 0.0,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_photon_rocket",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 32.0,
        "reloadSec": 1.4,
        "damage": 88.0,
        "damageType": "ArmorPiercing",
        "targetDomains": ["Land", "Naval", "Air"],
        "deliveryType": "Missile",
        "projectileSpeed": 78.0,
        "gravityMul": 0.05,
        "splashRadiusMeters": 1.4,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_psionic_crush",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 30.0,
        "reloadSec": 1.25,
        "damage": 165.0,
        "damageType": "HighExplosive",
        "targetDomains": ["Land", "Naval", "Air"],
        "deliveryType": "Beam",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 2.2,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_power_glaive",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 16.0,
        "reloadSec": 1.45,
        "damage": 185.0,
        "damageType": "ArmorPiercing",
        "targetDomains": ["Land", "Naval"],
        "deliveryType": "Instant",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 2.6,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_wave_force_beam",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 52.0,
        "reloadSec": 3.4,
        "damage": 260.0,
        "damageType": "HighExplosive",
        "targetDomains": ["Land", "Naval"],
        "deliveryType": "Beam",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 3.2,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": False,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_mini_torpedo",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 30.0,
        "reloadSec": 1.75,
        "damage": 92.0,
        "damageType": "ArmorPiercing",
        "targetDomains": ["Naval"],
        "deliveryType": "Ballistic",
        "projectileSpeed": 52.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 1.0,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_water_splash",
        "impactFxId": "fx_water_splash",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_heavy_torpedo",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 38.0,
        "reloadSec": 2.1,
        "damage": 175.0,
        "damageType": "ArmorPiercing",
        "targetDomains": ["Naval"],
        "deliveryType": "Ballistic",
        "projectileSpeed": 58.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 2.0,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_water_splash",
        "impactFxId": "fx_water_splash",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_shogun_plasma_cannon",
        "minRangeMeters": 10.0,
        "maxRangeMeters": 68.0,
        "reloadSec": 3.6,
        "damage": 280.0,
        "damageType": "HighExplosive",
        "targetDomains": ["Land", "Naval"],
        "deliveryType": "Ballistic",
        "projectileSpeed": 62.0,
        "gravityMul": 0.85,
        "splashRadiusMeters": 4.2,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
    {
        "schemaVersion": 1,
        "id": "wpn_gods_breath_beam",
        "minRangeMeters": 0.0,
        "maxRangeMeters": 58.0,
        "reloadSec": 3.2,
        "damage": 420.0,
        "damageType": "HighExplosive",
        "targetDomains": ["Land", "Naval", "Air"],
        "deliveryType": "Beam",
        "projectileSpeed": 0.0,
        "gravityMul": 0.0,
        "splashRadiusMeters": 5.5,
        "friendlyFireMul": 0.0,
        "canFireWhileMoving": True,
        "fireFxId": "fx_cannon_explosion",
        "impactFxId": "fx_cannon_explosion",
    },
]

# =====================================================================
# FULL 22 MISSING EMPIRE ENTITIES (matches existing 13 Empire conventions)
# =====================================================================
EMPIRE_ROSTER: list[dict[str, Any]] = [
    # --- Main Structures (Tab Q) ---
    {
        "ra_id": "JapanNavalYard",
        "entity_id": "struct_empire_navalyard",
        "displayName": "帝国船坞",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["Production", "NavalFactory"],
        "cost": 1000,
        "buildTimeSec": 14.0,
        "maxHp": 2500.0,
        "armorType": "Structure",
        "visionRadiusMeters": 55.0,
        "powerDelta": -50,
        "prerequisites": ["struct_empire_powerplant"],
        "buildingGridSize": [10, 14],
        "locomotor": {"domain": "Naval", "maxSpeed": 0.0, "turnRateDeg": 0.0},
        "target_scale": 0.82,
        "aiCard": {"role": "Production", "aiUsageHint": "RA3 Empire 帝国船坞（水面建造并生产帝国海军舰艇）"},
    },
    {
        "ra_id": "JapanTechStructure",
        "entity_id": "struct_empire_tech_center",
        "displayName": "纳米科技主机",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["TechCenter"],
        "cost": 2000,
        "buildTimeSec": 18.0,
        "maxHp": 2200.0,
        "armorType": "Structure",
        "visionRadiusMeters": 55.0,
        "powerDelta": -75,
        "prerequisites": ["struct_empire_warfactory"],
        "buildingGridSize": [10, 12],
        "target_scale": 0.82,
        "aiCard": {"role": "Tech", "aiUsageHint": "RA3 Empire 纳米科技主机（解锁T3波能、火箭天使、百合子、将军战列舰与超级武器）"},
    },
    # --- Defenses & Superweapons (Tab W) ---
    {
        "ra_id": "JapanWallPiece",
        "entity_id": "struct_empire_wall",
        "displayName": "帝国围墙",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["Defense", "Wall"],
        "cost": 100,
        "buildTimeSec": 2.0,
        "maxHp": 500.0,
        "armorType": "Structure",
        "visionRadiusMeters": 22.0,
        "powerDelta": 0,
        "prerequisites": ["struct_empire_powerplant"],
        "buildingGridSize": [2, 2],
        "target_scale": 0.62,
        "aiCard": {"role": "BaseDefense", "aiUsageHint": "RA3 Empire 帝国围墙"},
    },
    {
        "ra_id": "JapanBaseDefenseAdvanced",
        "entity_id": "struct_empire_wave_force_tower",
        "displayName": "波能塔",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["Defense", "Turret"],
        "cost": 1400,
        "buildTimeSec": 12.0,
        "maxHp": 1500.0,
        "armorType": "Structure",
        "visionRadiusMeters": 60.0,
        "detectStealthRadiusMeters": 28.0,
        "powerDelta": -75,
        "prerequisites": ["struct_empire_tech_center"],
        "buildingGridSize": [6, 6],
        "weaponIds": ["wpn_wave_force_beam"],
        "target_scale": 0.90,
        "aiCard": {"role": "BaseDefense", "aiUsageHint": "RA3 Empire 波能塔（高威力远程波能光束防御塔）"},
    },
    {
        "ra_id": "JapanSuperWeapon",
        "entity_id": "struct_empire_nanoswarm_hive",
        "displayName": "纳米虫群蜂巢",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["Defense", "Superweapon"],
        "cost": 3000,
        "buildTimeSec": 25.0,
        "maxHp": 3500.0,
        "armorType": "Structure",
        "visionRadiusMeters": 60.0,
        "powerDelta": -75,
        "prerequisites": ["struct_empire_tech_center"],
        "buildingGridSize": [12, 10],
        "target_scale": 0.78,
        "aiCard": {"role": "Superweapon", "aiUsageHint": "RA3 Empire 纳米虫群蜂巢"},
    },
    {
        "ra_id": "JapanSuperWeaponAdvanced",
        "entity_id": "struct_empire_psionic_decimator",
        "displayName": "超能波毁灭装置",
        "category": "Structure",
        "model_category": "Building",
        "tags": ["Defense", "Superweapon"],
        "cost": 4000,
        "buildTimeSec": 30.0,
        "maxHp": 4000.0,
        "armorType": "Structure",
        "visionRadiusMeters": 65.0,
        "powerDelta": -100,
        "prerequisites": ["struct_empire_tech_center"],
        "buildingGridSize": [12, 12],
        "target_scale": 0.85,
        "aiCard": {"role": "Superweapon", "aiUsageHint": "RA3 Empire 超能波毁灭装置"},
    },
    # --- Infantry (Tab E) ---
    {
        "ra_id": "JapanScoutInfantry",
        "entity_id": "unit_empire_burst_drone",
        "displayName": "蜻蜓侦察机",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "Scout", "Air"],
        "cost": 300,
        "buildTimeSec": 4.0,
        "maxHp": 100.0,
        "armorType": "Aircraft",
        "visionRadiusMeters": 66.0,
        "detectStealthRadiusMeters": 30.0,
        "prerequisites": ["struct_empire_barracks"],
        "footprintRadiusMeters": 1.0,
        "locomotor": {"domain": "Air", "maxSpeed": 14.5, "turnRateDeg": 320.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_drone_pulse"],
        "target_scale": 0.92,
        "aiCard": {"role": "Scout", "aiUsageHint": "RA3 Empire 蜻蜓侦察机（高速空中侦察与反隐单位）"},
    },
    {
        "ra_id": "JapanAntiVehicleInfantry",
        "entity_id": "unit_empire_tankbuster",
        "displayName": "坦克杀手",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "AntiArmor"],
        "cost": 300,
        "buildTimeSec": 4.0,
        "maxHp": 130.0,
        "armorType": "Infantry",
        "visionRadiusMeters": 38.0,
        "prerequisites": ["struct_empire_barracks"],
        "footprintRadiusMeters": 0.86,
        "locomotor": {"domain": "Land", "maxSpeed": 5.6, "turnRateDeg": 320.0, "crushLevel": 0, "crushableLevel": 1},
        "weaponIds": ["wpn_plasma_cutter"],
        "target_scale": 0.96,
        "aiCard": {"role": "AntiArmor", "aiUsageHint": "RA3 Empire 坦克杀手（等离子切割束反装甲步兵）"},
    },
    {
        "ra_id": "JapanEngineer",
        "entity_id": "unit_empire_engineer",
        "displayName": "帝国工程师",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "Support", "Engineer"],
        "cost": 500,
        "buildTimeSec": 6.0,
        "maxHp": 90.0,
        "armorType": "Infantry",
        "visionRadiusMeters": 36.0,
        "prerequisites": ["struct_empire_barracks"],
        "footprintRadiusMeters": 0.82,
        "locomotor": {"domain": "Amphibious", "maxSpeed": 5.5, "turnRateDeg": 320.0, "crushLevel": 0, "crushableLevel": 1},
        "target_scale": 0.94,
        "aiCard": {"role": "Support", "aiUsageHint": "RA3 Empire 帝国工程师（两栖支援与桥梁抢修）"},
    },
    {
        "ra_id": "JapanArcherMaiden",
        "entity_id": "unit_empire_archer_maiden",
        "displayName": "弓箭少女",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "AntiAir", "AntiInfantry"],
        "cost": 500,
        "buildTimeSec": 5.0,
        "maxHp": 180.0,
        "armorType": "Infantry",
        "visionRadiusMeters": 42.0,
        "prerequisites": ["struct_empire_barracks"],
        "footprintRadiusMeters": 0.88,
        "locomotor": {"domain": "Land", "maxSpeed": 6.5, "turnRateDeg": 320.0, "crushLevel": 0, "crushableLevel": 1},
        "weaponIds": ["wpn_energy_bow"],
        "target_scale": 0.68,
        "aiCard": {"role": "AntiAir", "aiUsageHint": "RA3 Uprising 弓箭少女（远程能量箭对空对地步兵）"},
    },
    {
        "ra_id": "JapanInfiltrationInfantry",
        "entity_id": "unit_empire_shinobi",
        "displayName": "帝国忍者",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "AntiInfantry", "Stealth"],
        "cost": 1000,
        "buildTimeSec": 8.0,
        "maxHp": 240.0,
        "armorType": "Infantry",
        "visionRadiusMeters": 46.0,
        "isStealth": True,
        "prerequisites": ["struct_empire_barracks", "struct_empire_warfactory"],
        "footprintRadiusMeters": 0.86,
        "locomotor": {"domain": "Amphibious", "maxSpeed": 8.2, "turnRateDeg": 360.0, "crushLevel": 0, "crushableLevel": 1},
        "weaponIds": ["wpn_shuriken_katana"],
        "target_scale": 0.92,
        "aiCard": {"role": "Raider", "aiUsageHint": "RA3 Empire 帝国忍者（两栖潜行反步兵渗透单位）"},
    },
    {
        "ra_id": "JapanAntiVehicleInfantryTech3",
        "entity_id": "unit_empire_rocket_angel",
        "displayName": "火箭天使",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "AntiArmor", "Air"],
        "cost": 900,
        "buildTimeSec": 9.0,
        "maxHp": 380.0,
        "armorType": "Aircraft",
        "visionRadiusMeters": 48.0,
        "prerequisites": ["struct_empire_barracks", "struct_empire_tech_center"],
        "footprintRadiusMeters": 1.05,
        "locomotor": {"domain": "Air", "maxSpeed": 11.5, "turnRateDeg": 280.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_photon_rocket"],
        "target_scale": 0.72,
        "aiCard": {"role": "AntiArmor", "aiUsageHint": "RA3 Empire 火箭天使（空中反甲光子火箭精英步兵）"},
    },
    {
        "ra_id": "JapanCommandoTech1",
        "entity_id": "unit_empire_yuriko_omega",
        "displayName": "百合子",
        "category": "Infantry",
        "model_category": "Unit",
        "tags": ["Infantry", "Commando", "Hero"],
        "cost": 2000,
        "buildTimeSec": 18.0,
        "maxHp": 420.0,
        "armorType": "Infantry",
        "visionRadiusMeters": 48.0,
        "detectStealthRadiusMeters": 24.0,
        "prerequisites": ["struct_empire_barracks", "struct_empire_tech_center"],
        "footprintRadiusMeters": 0.92,
        "locomotor": {"domain": "Amphibious", "maxSpeed": 7.4, "turnRateDeg": 360.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_psionic_crush"],
        "target_scale": 0.96,
        "aiCard": {"role": "Commando", "aiUsageHint": "RA3 Empire 百合子（超能力英雄单位，通杀海陆空）"},
    },
    # --- Land Vehicles (Tab R) ---
    {
        "ra_id": "JapanLightTransportVehicle",
        "entity_id": "unit_empire_sudden_transport",
        "displayName": "迅雷运输艇",
        "category": "Vehicle",
        "model_category": "Unit",
        "tags": ["Vehicle", "Transport", "Amphibious"],
        "cost": 500,
        "buildTimeSec": 5.0,
        "maxHp": 450.0,
        "armorType": "LightArmor",
        "visionRadiusMeters": 42.0,
        "prerequisites": ["struct_empire_warfactory"],
        "footprintRadiusMeters": 2.0,
        "locomotor": {"domain": "Amphibious", "maxSpeed": 10.5, "turnRateDeg": 200.0, "crushLevel": 1, "crushableLevel": 2},
        "target_scale": 0.98,
        "aiCard": {"role": "Transport", "aiUsageHint": "RA3 Empire 迅雷运输艇（高速两栖突袭运输载具）"},
    },
    {
        "ra_id": "JapanSteelRonin",
        "entity_id": "unit_empire_steel_ronin",
        "displayName": "钢铁浪人",
        "category": "Vehicle",
        "model_category": "Unit",
        "tags": ["Vehicle", "HeavyWalker", "AntiArmor"],
        "cost": 1600,
        "buildTimeSec": 13.0,
        "maxHp": 1150.0,
        "armorType": "HeavyArmor",
        "visionRadiusMeters": 42.0,
        "prerequisites": ["struct_empire_warfactory", "struct_empire_tech_center"],
        "footprintRadiusMeters": 2.35,
        "locomotor": {"domain": "Land", "maxSpeed": 6.4, "turnRateDeg": 160.0, "crushLevel": 3, "crushableLevel": 4},
        "weaponIds": ["wpn_power_glaive"],
        "target_scale": 0.88,
        "aiCard": {"role": "Assault", "aiUsageHint": "RA3 Uprising 钢铁浪人（近战能量薙刀重型反甲机甲）"},
    },
    {
        "ra_id": "JapanAntiStructureVehicle",
        "entity_id": "unit_empire_wave_force_artillery",
        "displayName": "波能坦克",
        "category": "Vehicle",
        "model_category": "Unit",
        "tags": ["Vehicle", "Artillery", "AntiStructure"],
        "cost": 1800,
        "buildTimeSec": 14.0,
        "maxHp": 550.0,
        "armorType": "MediumArmor",
        "visionRadiusMeters": 56.0,
        "prerequisites": ["struct_empire_warfactory", "struct_empire_tech_center"],
        "footprintRadiusMeters": 2.35,
        "locomotor": {"domain": "Land", "maxSpeed": 5.8, "turnRateDeg": 120.0, "crushLevel": 2, "crushableLevel": 3},
        "weaponIds": ["wpn_wave_force_beam"],
        "target_scale": 0.90,
        "aiCard": {"role": "Artillery", "aiUsageHint": "RA3 Empire 波能坦克（远程高能波能光束攻城载具）"},
    },
    # --- Naval & Amphibious Ships (Tab R, built at Imperial Docks) ---
    {
        "ra_id": "JapanNavyScoutShip",
        "entity_id": "unit_empire_yari_minisub",
        "displayName": "长枪迷你潜艇",
        "category": "Naval",
        "model_category": "Unit",
        "tags": ["Naval", "Submarine", "AntiShip"],
        "cost": 800,
        "buildTimeSec": 8.0,
        "maxHp": 420.0,
        "armorType": "LightArmor",
        "visionRadiusMeters": 46.0,
        "isStealth": True,
        "prerequisites": ["struct_empire_navalyard"],
        "footprintRadiusMeters": 2.0,
        "locomotor": {"domain": "Naval", "maxSpeed": 10.2, "turnRateDeg": 200.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_mini_torpedo"],
        "target_scale": 1.02,
        "aiCard": {"role": "Raider", "aiUsageHint": "RA3 Empire 长枪迷你潜艇（隐身高速鱼雷潜艇）"},
    },
    {
        "ra_id": "JapanAntiAirShip",
        "entity_id": "unit_empire_sea_wing",
        "displayName": "海翼战机",
        "category": "Naval",
        "model_category": "Unit",
        "tags": ["Naval", "Air", "AntiAir"],
        "cost": 1100,
        "buildTimeSec": 10.0,
        "maxHp": 460.0,
        "armorType": "Aircraft",
        "visionRadiusMeters": 54.0,
        "prerequisites": ["struct_empire_navalyard"],
        "footprintRadiusMeters": 2.1,
        "locomotor": {"domain": "Air", "maxSpeed": 12.5, "turnRateDeg": 240.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_aa_missile_vx"],
        "target_scale": 1.05,
        "pivot_y_offset": -3.45,
        "aiCard": {"role": "AntiAir", "aiUsageHint": "RA3 Empire 海翼/天翼变形防空战机（由帝国船坞生产）"},
    },
    {
        "ra_id": "JapanAntiVehicleShip",
        "entity_id": "unit_empire_naginata_cruiser",
        "displayName": "剃刀巡洋舰",
        "category": "Naval",
        "model_category": "Unit",
        "tags": ["Naval", "Cruiser", "AntiShip"],
        "cost": 1800,
        "buildTimeSec": 14.0,
        "maxHp": 1250.0,
        "armorType": "HeavyArmor",
        "visionRadiusMeters": 52.0,
        "detectStealthRadiusMeters": 32.0,
        "prerequisites": ["struct_empire_navalyard"],
        "footprintRadiusMeters": 3.1,
        "locomotor": {"domain": "Naval", "maxSpeed": 8.0, "turnRateDeg": 120.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_heavy_torpedo"],
        "target_scale": 0.85,
        "aiCard": {"role": "AntiShip", "aiUsageHint": "RA3 Empire 剃刀巡洋舰（反舰重鱼雷主力巡洋舰，带反潜反隐）"},
    },
    {
        "ra_id": "JapanAntiStructureShip",
        "entity_id": "unit_empire_shogun_battleship",
        "displayName": "将军战列舰",
        "category": "Naval",
        "model_category": "Unit",
        "tags": ["Naval", "Battleship", "Artillery"],
        "cost": 2200,
        "buildTimeSec": 18.0,
        "maxHp": 1750.0,
        "armorType": "HeavyArmor",
        "visionRadiusMeters": 66.0,
        "prerequisites": ["struct_empire_navalyard", "struct_empire_tech_center"],
        "footprintRadiusMeters": 3.6,
        "locomotor": {"domain": "Naval", "maxSpeed": 6.2, "turnRateDeg": 90.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_shogun_plasma_cannon"],
        "target_scale": 0.90,
        "pivot_y_offset": -1.72,
        "aiCard": {"role": "Artillery", "aiUsageHint": "RA3 Empire 将军战列舰（超远程双联等离子重炮战列舰）"},
    },
    {
        "ra_id": "JapanGigaFortress",
        "entity_id": "unit_empire_giga_fortress",
        "displayName": "超级要塞",
        "category": "Naval",
        "model_category": "Unit",
        "tags": ["Naval", "SuperUnit", "Battleship"],
        "cost": 4500,
        "buildTimeSec": 26.0,
        "maxHp": 4200.0,
        "armorType": "HeavyArmor",
        "visionRadiusMeters": 72.0,
        "detectStealthRadiusMeters": 34.0,
        "deployIntoEntityId": "unit_empire_giga_fortress_head",
        "prerequisites": ["struct_empire_navalyard", "struct_empire_tech_center"],
        "footprintRadiusMeters": 4.4,
        "locomotor": {"domain": "Naval", "maxSpeed": 4.8, "turnRateDeg": 65.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_shogun_plasma_cannon", "wpn_aa_missile_vx"],
        "target_scale": 0.78,
        "aiCard": {"role": "SuperUnit", "aiUsageHint": "RA3 Uprising 超级要塞海战形态（按F升空变形为浮空首级形态）"},
    },
    {
        "ra_id": "JapanGigaFortressHead",
        "entity_id": "unit_empire_giga_fortress_head",
        "displayName": "超级要塞 (浮空形态)",
        "category": "Aircraft",
        "model_category": "Unit",
        "tags": ["Aircraft", "SuperUnit", "TransformOnly"],
        "cost": 4500,
        "buildTimeSec": 26.0,
        "maxHp": 4200.0,
        "armorType": "HeavyArmor",
        "visionRadiusMeters": 78.0,
        "detectStealthRadiusMeters": 36.0,
        "deployIntoEntityId": "unit_empire_giga_fortress",
        "prerequisites": ["struct_empire_navalyard", "struct_empire_tech_center"],
        "footprintRadiusMeters": 4.2,
        "locomotor": {"domain": "Air", "maxSpeed": 5.4, "turnRateDeg": 75.0, "crushLevel": 0, "crushableLevel": 0},
        "weaponIds": ["wpn_gods_breath_beam"],
        "target_scale": 0.78,
        "pivot_y_offset": 0.51,
        "aiCard": {"role": "SuperUnit", "aiUsageHint": "RA3 Uprising 超级要塞浮空形态（神之吐息灭世激光，按F降落回海战形态）"},
    },
]


def main() -> None:
    print(f"[IMPORT] Writing {len(NEW_WEAPONS)} new Empire weapons...")
    OUT_WEAPON_DIR.mkdir(parents=True, exist_ok=True)
    for wpn in NEW_WEAPONS:
        wp = OUT_WEAPON_DIR / f"{wpn['id']}.weapon.json"
        wp.write_text(json.dumps(wpn, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    print(f"[IMPORT] Importing {len(EMPIRE_ROSTER)} Empire entities (GLB + PBR + Icons + Model + Entity)...")
    for item in EMPIRE_ROSTER:
        ra_id = item["ra_id"]
        ent_id = item["entity_id"]
        low_ra = ra_id.lower()
        model_id = f"model_empire_{low_ra}"

        src_glb = RA_GLB_DIR / ra_id / f"{ra_id}.glb"
        dst_glb = OUT_GLB_DIR / f"{ra_id}.glb"
        assert src_glb.is_file(), f"Missing source GLB: {src_glb}"

        info = clean_and_bake_glb(ra_id, src_glb, dst_glb)

        # Ensure materials & split PBR textures exist
        mat_slots: dict[str, str] = {}
        for slot_name in info["material_slots"]:
            mat_slots[slot_name] = ensure_material_and_textures(slot_name)

        # Resize Cameo (inset 24px to strip baked RA3 outer button bevel -> pure 222x180 artwork) and Portrait (314x272)
        src_cam = RA_CAMEO_DIR / f"{ra_id}.png"
        src_prt = RA_PORTRAIT_DIR / f"{ra_id}.png"
        assert src_cam.is_file(), f"Missing Cameo: {src_cam}"
        assert src_prt.is_file(), f"Missing Portrait: {src_prt}"
        center_crop_resize(src_cam, OUT_CAMEO_DIR / f"{low_ra}.png", 222, 180, inset_px=24)
        center_crop_resize(src_prt, OUT_PORTRAIT_DIR / f"{low_ra}.png", 314, 272, inset_px=0)

        # Write *.model.json
        pivot_y = float(item.get("pivot_y_offset", 0.0)) * float(item["target_scale"])
        model_doc: dict[str, Any] = {
            "schemaVersion": 1,
            "id": model_id,
            "category": item["model_category"],
            "meshUri": f"pack://models/empire/{ra_id}.glb",
            "transform": {
                "uniformScale": round(float(item["target_scale"]), 3),
                "yawOffsetDeg": 0.0,
                "pivotOffset": [0.0, round(pivot_y, 3), 0.0],
            },
            "rendering": {
                "castShadows": True,
                "receiveShadows": True,
            },
            "materialSlots": mat_slots,
        }
        sockets: dict[str, Any] = {}
        if info["turret_bone"]:
            sockets["turretYawBone"] = info["turret_bone"]
        if info["muzzles"]:
            sockets["muzzlePrimary"] = info["muzzles"]
        if sockets:
            model_doc["sockets"] = sockets
        if info["animations"]:
            model_doc["animations"] = info["animations"]

        (OUT_MODEL_DIR / f"{model_id}.model.json").write_text(
            json.dumps(model_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
        )

        # Write *.entity.json
        ent_doc: dict[str, Any] = {
            "schemaVersion": 1,
            "id": ent_id,
            "displayName": item["displayName"],
            "factionId": "faction_empire",
            "category": item["category"],
            "tags": item["tags"],
            "modelId": model_id,
            "iconUri": f"pack://ui/cameos/{low_ra}.png",
            "portraitUri": f"pack://ui/portraits/{low_ra}.png",
            "cost": item["cost"],
            "buildTimeSec": item["buildTimeSec"],
            "maxHp": item["maxHp"],
            "armorType": item["armorType"],
            "visionRadiusMeters": item["visionRadiusMeters"],
        }
        if item.get("detectStealthRadiusMeters", 0.0) > 0.0:
            ent_doc["detectStealthRadiusMeters"] = item["detectStealthRadiusMeters"]
        if item.get("isStealth"):
            ent_doc["isStealth"] = True
        if item.get("powerDelta", 0) != 0:
            ent_doc["powerDelta"] = item["powerDelta"]
        if item.get("deployIntoEntityId"):
            ent_doc["deployIntoEntityId"] = item["deployIntoEntityId"]
        if item.get("prerequisites"):
            ent_doc["prerequisites"] = item["prerequisites"]
        if item.get("buildingGridSize"):
            ent_doc["buildingGridSize"] = item["buildingGridSize"]
        if item.get("footprintRadiusMeters") is not None:
            ent_doc["footprintRadiusMeters"] = item["footprintRadiusMeters"]
        if item.get("locomotor"):
            ent_doc["locomotor"] = item["locomotor"]
        if item.get("weaponIds"):
            ent_doc["weaponIds"] = item["weaponIds"]
        ent_doc["aiCard"] = item["aiCard"]

        (OUT_ENTITY_DIR / f"{ent_id}.entity.json").write_text(
            json.dumps(ent_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
        )

        ext = np.array(info["bounds_max"]) - np.array(info["bounds_min"])
        sc = float(item["target_scale"])
        print(
            f"  [OK] {ent_id:34s} <- {ra_id:28s} | mats={list(mat_slots.keys())} | anims={list(info['animations'].keys())} | final_ext=({ext[0]*sc:.1f},{ext[1]*sc:.1f},{ext[2]*sc:.1f})"
        )

    print("[DONE] All 22 Empire entities + 12 weapons imported cleanly!")


if __name__ == "__main__":
    main()
