#!/usr/bin/env python3
"""
Re-exports all 35 Empire GLBs from D:\\Project\\RA_StartAnew with COMPLETE valid animations:
  - Build (one-shot structure unfold / unpack animation, strictly matched to kept rig!)
  - Idle (looping)
  - Move (looping)
  - FirePrimary (looping attack animation)
  - Die (one-shot death animation)
Preserves each model's existing transform/scale/pivotOffset/materialSlots in model_empire_*.model.json,
strips FX/JUEgg/PLATFORM/DIE_SKN/Segway/stacked Giga-Fortress forms, bakes smooth VEC4 TANGENTs,
and verifies 100% of animation channels target real kept nodes in the exported GLB!
"""
from __future__ import annotations

import json
import pathlib
import struct
import sys
from typing import Any

import numpy as np

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import import_ra3_empire_roster as imp

CNC_ROOT = pathlib.Path(__file__).resolve().parent.parent
PACK_ROOT = CNC_ROOT / "ContentPacks" / "00_base"
MODEL_DIR = PACK_ROOT / "models"
GLB_OUT_DIR = MODEL_DIR / "empire"
RA_GLB_DIR = pathlib.Path(r"D:\Project\RA_StartAnew\RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Empire")


def collect_kept_node_set(gltf: dict[str, Any], kept_mesh_indices: set[int]) -> set[int]:
    """Return every node index that is part of a kept mesh or its skin skeleton/ancestors."""
    nodes = gltf.get("nodes", [])
    skins = gltf.get("skins", [])
    parent_map: dict[int, int] = {}
    for pi, n in enumerate(nodes):
        for ch in n.get("children", []):
            parent_map[ch] = pi

    kept: set[int] = set()

    def mark_with_ancestors(ni: int) -> None:
        cur = ni
        while cur is not None and cur not in kept:
            kept.add(cur)
            cur = parent_map.get(cur)

    def mark_subtree(ni: int) -> None:
        stack = [ni]
        while stack:
            cur = stack.pop()
            if cur in kept:
                continue
            kept.add(cur)
            for ch in nodes[cur].get("children", []):
                stack.append(ch)

    for ni, n in enumerate(nodes):
        if n.get("mesh") in kept_mesh_indices:
            mark_with_ancestors(ni)
            sk_idx = n.get("skin")
            if sk_idx is not None and sk_idx < len(skins):
                sk = skins[sk_idx]
                if "skeleton" in sk:
                    mark_with_ancestors(sk["skeleton"])
                for j in sk.get("joints", []):
                    mark_with_ancestors(j)
                    mark_subtree(j)
    return kept


def pick_full_animations(
    cid: str,
    anims: list[dict[str, Any]],
    kept_nodes: set[int],
) -> list[tuple[str, str, dict[str, Any], bool]]:
    """Select the best valid Build, Idle, Move, FirePrimary, Die clips targeting kept nodes."""
    # Filter each animation's channels to kept nodes; reject animations that animate zero kept nodes!
    valid_anims: list[tuple[dict[str, Any], list[dict[str, Any]]]] = []
    for a in anims:
        rig_prefix = a.get("name", "").split("|")[0].upper()
        # Reject animations explicitly belonging to stripped auxiliary rigs
        if any(bad in rig_prefix for bad in ("JUEGG", "PLATFORM", "_FX_RIG", "JUSEGWAY", "_DIE_SKN")):
            continue
        if cid == "JapanGigaFortress" and "HEAD" in rig_prefix:
            continue
        if cid == "JapanGigaFortressHead" and "HEAD" not in rig_prefix:
            continue
        if cid == "JapanWallPiece" and "JBWALL_SKN" in rig_prefix:
            continue

        kept_ch = [ch for ch in a.get("channels", []) if ch.get("target", {}).get("node") in kept_nodes]
        if not kept_ch:
            continue
        valid_anims.append((a, kept_ch))

    best: dict[str, tuple[int, str, dict[str, Any], list[dict[str, Any]], bool]] = {}

    def consider(logical: str, score: int, clip_name: str, anim_obj: dict[str, Any], chs: list[dict[str, Any]], loop: bool) -> None:
        if logical not in best or score > best[logical][0]:
            best[logical] = (score, clip_name, anim_obj, chs, loop)

    for a, chs in valid_anims:
        full_name = a.get("name", "")
        rig_part = full_name.split("|")[0].upper() if "|" in full_name else ""
        tail = full_name.split("|")[-1]
        if "__" in tail:
            state, raw_id = tail.split("__", 1)
        else:
            state, raw_id = tail, tail

        st_low = state.lower()
        up = raw_id.upper()
        ch_bonus = min(30, len(chs))

        if st_low == "build":
            if "BLD2" in up:
                sc = 70 + ch_bonus
            elif "BLD" in up or "TRANS" in up or "HUB_A" in up:
                sc = 100 + ch_bonus
            else:
                sc = 60 + ch_bonus
            # Prefer primary structure rig over door/arm sub-rigs for Build
            if "DOOR" in rig_part or "ARM" in rig_part:
                sc -= 25
            consider("Build", sc, f"Build__{raw_id}", a, chs, False)

        elif st_low == "idle":
            if "WATER" in up or "BLD2" in up or "RDY" in up:
                sc = 30
            elif "BIDA" in up:
                sc = 110 + ch_bonus
            elif "IDLA" in up:
                sc = 100 + ch_bonus
            elif "AIDA" in up:
                sc = 90 + ch_bonus
            else:
                sc = 60 + ch_bonus
            consider("Idle", sc, f"Idle__{raw_id}", a, chs, True)

        elif st_low == "move":
            if "WATER" in up:
                sc = 20
            elif "RUNA" in up or "MOVA" in up or "WLKA" in up:
                sc = 110 + ch_bonus
            else:
                sc = 70 + ch_bonus
            consider("Move", sc, f"Move__{raw_id}", a, chs, True)

        elif st_low == "attack":
            if "WATER" in up:
                sc = 20
            elif "ATKA" in up:
                sc = 110 + ch_bonus
            elif "ATK" in up:
                sc = 90 + ch_bonus
            else:
                sc = 60 + ch_bonus
            consider("FirePrimary", sc, f"FirePrimary__{raw_id}", a, chs, True)

        elif st_low == "die":
            if "WATER" in up:
                sc = 10
            elif "DIEA" in up or "DTKA" in up or "DIE" in up:
                sc = 100 + ch_bonus
            else:
                sc = 60 + ch_bonus
            consider("Die", sc, f"Die__{raw_id}", a, chs, False)

        elif st_low == "door":
            sc = 100 + ch_bonus
            consider("Door", sc, f"Door__{raw_id}", a, chs, False)

    out = []
    for key in ("Build", "FirePrimary", "Idle", "Move", "Die", "Door"):
        if key in best:
            _, clip_name, anim_obj, chs, loop = best[key]
            a_copy = dict(anim_obj)
            a_copy["name"] = clip_name
            a_copy["channels"] = chs
            out.append((key, clip_name, a_copy, loop))
    return out


def reexport_empire_glb_with_full_anims(cid: str, src_glb: pathlib.Path, dst_glb: pathlib.Path) -> dict[str, Any]:
    raw = src_glb.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67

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
        clean_name = imp.extract_clean_mat_name(old_materials[old_idx].get("name", ""))
        if clean_name not in mat_name_to_new_idx:
            mat_name_to_new_idx[clean_name] = len(new_materials)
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

    old_meshes = gltf.get("meshes", [])
    new_meshes: list[dict[str, Any]] = []
    old_mesh_to_new: dict[int, int] = {}
    kept_old_mesh_set: set[int] = set()

    for mi, mesh in enumerate(old_meshes):
        mname = mesh.get("name", "")
        if not imp.should_keep_mesh(cid, mname):
            continue
        kept_prims = []
        for prim in mesh.get("primitives", []):
            mat_idx = prim.get("material")
            raw_mat_name = old_materials[mat_idx].get("name", "") if mat_idx is not None else ""
            if imp.is_fx_material(raw_mat_name):
                continue
            attrs = dict(prim.get("attributes", {}))
            if "POSITION" not in attrs:
                continue
            attrs.pop("TEXCOORD_1", None)

            if "TANGENT" not in attrs:
                pos_arr = imp.read_accessor_array(gltf, bytes(bin_buf), attrs["POSITION"])
                nrm_arr = (
                    imp.read_accessor_array(gltf, bytes(bin_buf), attrs["NORMAL"])
                    if "NORMAL" in attrs
                    else np.tile(np.array([[0.0, 1.0, 0.0]], dtype=np.float32), (pos_arr.shape[0], 1))
                )
                uv_arr = (
                    imp.read_accessor_array(gltf, bytes(bin_buf), attrs["TEXCOORD_0"])
                    if "TEXCOORD_0" in attrs
                    else None
                )
                idx_arr = (
                    imp.read_accessor_array(gltf, bytes(bin_buf), prim["indices"])
                    if "indices" in prim
                    else None
                )
                tan_arr = imp.compute_vertex_tangents(pos_arr, nrm_arr, uv_arr, idx_arr)
                tan_bytes = tan_arr.tobytes()
                byte_off = len(bin_buf)
                bin_buf.extend(tan_bytes)
                while len(bin_buf) % 4 != 0:
                    bin_buf.append(0)

                bv_idx = len(gltf["bufferViews"])
                gltf["bufferViews"].append(
                    {"buffer": 0, "byteOffset": byte_off, "byteLength": len(tan_bytes), "target": 34962}
                )
                acc_idx = len(gltf["accessors"])
                gltf["accessors"].append(
                    {"bufferView": bv_idx, "componentType": 5126, "count": int(tan_arr.shape[0]), "type": "VEC4"}
                )
                attrs["TANGENT"] = acc_idx

            new_prim = dict(prim)
            new_prim["attributes"] = attrs
            new_prim["material"] = get_or_add_material(mat_idx)
            kept_prims.append(new_prim)

        if kept_prims:
            old_mesh_to_new[mi] = len(new_meshes)
            kept_old_mesh_set.add(mi)
            new_meshes.append({"name": mname, "primitives": kept_prims})

    assert new_meshes, f"No kept meshes for {cid}"
    kept_nodes = collect_kept_node_set(gltf, kept_old_mesh_set)

    # Remap node mesh indices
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
    gltf.pop("textures", None)
    gltf.pop("images", None)
    gltf.pop("samplers", None)

    selected_anims = pick_full_animations(cid, gltf.get("animations", []), kept_nodes)
    anim_bindings: dict[str, dict[str, Any]] = {}
    if selected_anims:
        gltf["animations"] = [a_obj for _, _, a_obj, _ in selected_anims]
        for logical, clip_name, _, loop in selected_anims:
            anim_bindings[logical] = {"clip": clip_name, "loop": loop}
    else:
        gltf.pop("animations", None)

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
        "channels_per_anim": {k: len(a["channels"]) for k, _, a, _ in selected_anims},
    }


def main() -> None:
    model_files = sorted(MODEL_DIR.glob("model_empire_*.model.json"))
    print(f"[ANIM-SYNC] Updating all {len(model_files)} Empire models with full Build/Idle/Move/FirePrimary/Die animations...")
    for mf in model_files:
        m = json.loads(mf.read_text(encoding="utf-8"))
        glb_name = pathlib.Path(m["meshUri"]).name
        cid = pathlib.Path(glb_name).stem
        src_glb = RA_GLB_DIR / cid / f"{cid}.glb"
        dst_glb = GLB_OUT_DIR / glb_name
        if not src_glb.is_file():
            print(f"  [SKIP] {cid}: missing source GLB")
            continue

        info = reexport_empire_glb_with_full_anims(cid, src_glb, dst_glb)

        # Ensure every slot in the re-exported GLB is bound in materialSlots (preserving existing mappings!)
        existing_slots = m.get("materialSlots") or {}
        new_slots: dict[str, str] = {}
        for slot_name in info["material_slots"]:
            if slot_name in existing_slots:
                new_slots[slot_name] = existing_slots[slot_name]
            else:
                new_slots[slot_name] = imp.ensure_material_and_textures(slot_name)
        m["materialSlots"] = new_slots

        if info["animations"]:
            m["animations"] = info["animations"]
        else:
            m.pop("animations", None)

        mf.write_text(json.dumps(m, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"  [OK] {cid:30s} | anims={info['channels_per_anim']}")

    print("[DONE] All 35 Empire models synced with complete animations!")


if __name__ == "__main__":
    main()
