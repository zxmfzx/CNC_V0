#!/usr/bin/env python3
"""
Migrates Assets/NaturePack/ (13 CC0 multi-material OBJ models + 22 PNG textures)
into pure external ContentPacks/00_base/ assets:
  - ContentPacks/00_base/models/nature/<snake_name>.glb   (multi-primitive single-mesh glTF 2.0)
  - ContentPacks/00_base/textures/nature/<tex>.png
  - ContentPacks/00_base/materials/mat_nature_<key>.mat.json
  - ContentPacks/00_base/models/model_nature_<snake_name>.model.json
Zero Unity Prefabs or .meta files required.
"""
from __future__ import annotations

import json
import re
import shutil
import struct
from pathlib import Path

import numpy as np

REPO_ROOT = Path(__file__).resolve().parent.parent
SRC_ROOT = REPO_ROOT / "Assets" / "NaturePack"
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
OUT_MESH_DIR = BASE_PACK / "models" / "nature"
OUT_TEX_DIR = BASE_PACK / "textures" / "nature"
OUT_MAT_DIR = BASE_PACK / "materials"
OUT_MODEL_DIR = BASE_PACK / "models"


def to_snake(name: str) -> str:
    s = re.sub(r"[^A-Za-z0-9]+", "_", name).strip("_")
    return s.lower()


def parse_obj_submeshes(obj_path: Path) -> list[tuple[str, np.ndarray, np.ndarray, np.ndarray, np.ndarray]]:
    """Parses Wavefront OBJ preserving per-usemtl submeshes with per-submesh compacted vertices."""
    raw_v: list[tuple[float, float, float]] = []
    raw_vt: list[tuple[float, float]] = []
    raw_vn: list[tuple[float, float, float]] = []

    slot_order: list[str] = []
    slot_faces: dict[str, list[tuple[tuple[int, int, int], tuple[int, int, int], tuple[int, int, int]]]] = {}
    cur_slot = "Default"

    def parse_vert_ref(tok: str) -> tuple[int, int, int]:
        parts = tok.split("/")
        vi = int(parts[0]) - 1
        vti = int(parts[1]) - 1 if len(parts) > 1 and parts[1] else -1
        vni = int(parts[2]) - 1 if len(parts) > 2 and parts[2] else -1
        return vi, vti, vni

    with obj_path.open("r", encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            if line.startswith("v "):
                p = line.split()
                raw_v.append((float(p[1]), float(p[2]), float(p[3])))
            elif line.startswith("vt "):
                p = line.split()
                # Convert OBJ bottom-left V back to glTF 2.0 top-left V
                raw_vt.append((float(p[1]), 1.0 - float(p[2])))
            elif line.startswith("vn "):
                p = line.split()
                raw_vn.append((float(p[1]), float(p[2]), float(p[3])))
            elif line.startswith("usemtl "):
                cur_slot = line[7:].strip() or "Default"
                if cur_slot not in slot_faces:
                    slot_order.append(cur_slot)
                    slot_faces[cur_slot] = []
            elif line.startswith("f "):
                if cur_slot not in slot_faces:
                    slot_order.append(cur_slot)
                    slot_faces[cur_slot] = []
                p = line.split()[1:]
                refs = [parse_vert_ref(tok) for tok in p]
                for i in range(1, len(refs) - 1):
                    slot_faces[cur_slot].append((refs[0], refs[i], refs[i + 1]))

    submeshes = []
    for slot in slot_order:
        faces = slot_faces[slot]
        if not faces:
            continue
        vert_map: dict[tuple[int, int, int], int] = {}
        pos_list: list[tuple[float, float, float]] = []
        nrm_list: list[tuple[float, float, float]] = []
        uv_list: list[tuple[float, float]] = []
        idx_list: list[int] = []

        for tri in faces:
            for ref in tri:
                idx = vert_map.get(ref)
                if idx is None:
                    idx = len(pos_list)
                    vert_map[ref] = idx
                    vi, vti, vni = ref
                    pos_list.append(raw_v[vi])
                    uv_list.append(raw_vt[vti] if 0 <= vti < len(raw_vt) else (0.0, 0.0))
                    nrm_list.append(raw_vn[vni] if 0 <= vni < len(raw_vn) else (0.0, 1.0, 0.0))
                idx_list.append(idx)

        pos_arr = np.array(pos_list, dtype=np.float32)
        nrm_arr = np.array(nrm_list, dtype=np.float32)
        norms = np.linalg.norm(nrm_arr, axis=1, keepdims=True)
        nrm_arr = np.where(norms > 1e-6, nrm_arr / np.maximum(norms, 1e-6), np.array([0.0, 1.0, 0.0], dtype=np.float32))
        uv_arr = np.array(uv_list, dtype=np.float32)
        idx_arr = np.array(idx_list, dtype=np.uint32)
        submeshes.append((slot, pos_arr, nrm_arr, uv_arr, idx_arr))
    return submeshes


def write_multi_submesh_glb(
    out_path: Path,
    mesh_name: str,
    submeshes: list[tuple[str, np.ndarray, np.ndarray, np.ndarray, np.ndarray]],
) -> None:
    """Writes a glTF 2.0 binary (.glb) with ONE mesh containing N material-named primitives."""
    bin_buf = bytearray()
    buffer_views: list[dict] = []
    accessors: list[dict] = []
    materials: list[dict] = []
    primitives: list[dict] = []

    def push_view(data: bytes, target: int) -> int:
        while len(bin_buf) % 4 != 0:
            bin_buf.append(0)
        offset = len(bin_buf)
        bin_buf.extend(data)
        buffer_views.append({
            "buffer": 0,
            "byteOffset": offset,
            "byteLength": len(data),
            "target": target,
        })
        return len(buffer_views) - 1

    for mat_idx, (slot_name, pos, nrm, uv, indices) in enumerate(submeshes):
        materials.append({
            "name": slot_name,
            "pbrMetallicRoughness": {
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 0.0,
                "roughnessFactor": 0.85,
            },
            "doubleSided": "foliage" in slot_name.lower(),
        })

        bv_pos = push_view(pos.astype("<f4").tobytes(), 34962)
        acc_pos = len(accessors)
        accessors.append({
            "bufferView": bv_pos,
            "componentType": 5126,
            "count": int(len(pos)),
            "type": "VEC3",
            "min": [float(x) for x in pos.min(axis=0)],
            "max": [float(x) for x in pos.max(axis=0)],
        })

        bv_nrm = push_view(nrm.astype("<f4").tobytes(), 34962)
        acc_nrm = len(accessors)
        accessors.append({
            "bufferView": bv_nrm,
            "componentType": 5126,
            "count": int(len(nrm)),
            "type": "VEC3",
        })

        bv_uv = push_view(uv.astype("<f4").tobytes(), 34962)
        acc_uv = len(accessors)
        accessors.append({
            "bufferView": bv_uv,
            "componentType": 5126,
            "count": int(len(uv)),
            "type": "VEC2",
        })

        use_u16 = len(pos) < 65535
        idx_bytes = indices.astype("<u2").tobytes() if use_u16 else indices.astype("<u4").tobytes()
        bv_idx = push_view(idx_bytes, 34963)
        acc_idx = len(accessors)
        accessors.append({
            "bufferView": bv_idx,
            "componentType": 5123 if use_u16 else 5125,
            "count": int(len(indices)),
            "type": "SCALAR",
            "min": [int(indices.min())],
            "max": [int(indices.max())],
        })

        primitives.append({
            "attributes": {
                "POSITION": acc_pos,
                "NORMAL": acc_nrm,
                "TEXCOORD_0": acc_uv,
            },
            "indices": acc_idx,
            "material": mat_idx,
            "mode": 4,
        })

    while len(bin_buf) % 4 != 0:
        bin_buf.append(0)

    gltf = {
        "asset": {"version": "2.0", "generator": "CNC_V0_NatureMigrator/1.0"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"name": mesh_name, "mesh": 0}],
        "meshes": [{"name": mesh_name, "primitives": primitives}],
        "materials": materials,
        "accessors": accessors,
        "bufferViews": buffer_views,
        "buffers": [{"byteLength": len(bin_buf)}],
    }

    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "

    total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_buf)
    header = struct.pack("<III", 0x46546C67, 2, total_len)
    json_hdr = struct.pack("<II", len(json_bytes), 0x4E4F534A)
    bin_hdr = struct.pack("<II", len(bin_buf), 0x004E4942)

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(header + json_hdr + json_bytes + bin_hdr + bytes(bin_buf))


def main() -> int:
    manifest_path = SRC_ROOT / "nature_pack_manifest.json"
    if not manifest_path.exists():
        raise FileNotFoundError(f"Manifest not found: {manifest_path}")

    OUT_MESH_DIR.mkdir(parents=True, exist_ok=True)
    OUT_TEX_DIR.mkdir(parents=True, exist_ok=True)
    OUT_MAT_DIR.mkdir(parents=True, exist_ok=True)
    OUT_MODEL_DIR.mkdir(parents=True, exist_ok=True)

    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    assets = manifest.get("assets", [])

    # 1. Copy all PNG textures from Assets/NaturePack/Textures -> ContentPacks/00_base/textures/nature/
    tex_src_dir = SRC_ROOT / "Textures"
    copied_tex = 0
    for png in sorted(tex_src_dir.glob("*.png")):
        shutil.copy2(png, OUT_TEX_DIR / png.name)
        copied_tex += 1

    # 2. Convert every OBJ -> multi-submesh .glb + emit .mat.json + .model.json
    emitted_mats: set[str] = set()
    emitted_models: list[str] = []

    for item in assets:
        name = item["name"]
        kind = item.get("kind", "Prop")
        obj_rel = item["obj"]
        mats_def = item.get("materials", {})

        snake = to_snake(name)
        obj_path = SRC_ROOT / obj_rel
        submeshes = parse_obj_submeshes(obj_path)
        if not submeshes:
            raise RuntimeError(f"Empty OBJ mesh: {obj_path}")

        glb_name = f"nature_{snake}.glb"
        write_multi_submesh_glb(OUT_MESH_DIR / glb_name, name, submeshes)

        material_slots: dict[str, str] = {}
        for slot_name, mdef in mats_def.items():
            alb_file = Path(mdef["albedo"]).name
            nrm_file = Path(mdef["normal"]).name
            alpha_clip = bool(mdef.get("alphaClip", False))
            cutoff = float(mdef.get("cutoff", 0.34)) if alpha_clip else 0.0
            smoothness = float(mdef.get("smoothness", 0.18))
            rough = max(0.45, min(0.96, 1.0 - smoothness))

            tex_stem = to_snake(Path(alb_file).stem.replace("_alb", ""))
            mat_id = f"mat_nature_{tex_stem}"
            material_slots[slot_name] = mat_id

            if mat_id not in emitted_mats:
                mat_spec = {
                    "schemaVersion": 1,
                    "id": mat_id,
                    "shaderProfile": "PropInstanced",
                    "workflow": "StandardOrm",
                    "textures": {
                        "albedo": {"uri": f"pack://textures/nature/{alb_file}", "srgb": True},
                        "normal": {"uri": f"pack://textures/nature/{nrm_file}", "srgb": False},
                    },
                    "pbr": {
                        "albedoTintHex": "#FFFFFF",
                        "normalScale": 1.0,
                        "roughnessRemap": [round(max(0.35, rough - 0.10), 2), round(min(0.98, rough + 0.06), 2)],
                        "metallicRemap": [0.0, 0.0],
                        "aoStrength": 0.65,
                        "alphaCutoff": round(cutoff, 2),
                    },
                }
                (OUT_MAT_DIR / f"{mat_id}.mat.json").write_text(
                    json.dumps(mat_spec, indent=2) + "\n", encoding="utf-8"
                )
                emitted_mats.add(mat_id)

        model_id = f"model_nature_{snake}"
        model_spec = {
            "schemaVersion": 1,
            "id": model_id,
            "category": "Prop",
            "meshUri": f"pack://models/nature/{glb_name}",
            "transform": {
                "uniformScale": 1.0,
                "yawOffsetDeg": 0.0,
                "pivotOffset": [0.0, 0.0, 0.0],
            },
            "rendering": {
                "castShadows": kind != "Detail",
                "receiveShadows": True,
            },
            "materialSlots": material_slots,
        }
        (OUT_MODEL_DIR / f"{model_id}.model.json").write_text(
            json.dumps(model_spec, indent=2) + "\n", encoding="utf-8"
        )
        emitted_models.append(model_id)
        tri_count = sum(len(s[4]) // 3 for s in submeshes)
        print(f"  [OK] {model_id}: {len(submeshes)} submesh(es) ({[s[0] for s in submeshes]}), {tri_count} tris -> {glb_name}")

    print(f"Done! Copied {copied_tex} textures, emitted {len(emitted_mats)} materials and {len(emitted_models)} models into ContentPacks/00_base/.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
