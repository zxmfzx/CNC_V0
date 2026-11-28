#!/usr/bin/env python3
"""
Builds authentic RA3 Empire mechanical transition models (MCV <-> ConYard, Giga-Fortress Sea <-> Head)
and the complete 10-vehicle Empire Nano-Core (纳米核心) construction system.
"""
from __future__ import annotations

import json
import pathlib
import struct
import sys
from typing import Any, Callable

import numpy as np

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import import_ra3_empire_roster as imp

CNC_ROOT = pathlib.Path(__file__).resolve().parent.parent
PACK_ROOT = CNC_ROOT / "ContentPacks" / "00_base"
MODEL_DIR = PACK_ROOT / "models"
GLB_OUT_DIR = MODEL_DIR / "empire"
ENTITY_DIR = PACK_ROOT / "entities"
RA_GLB_DIR = pathlib.Path(r"D:\Project\RA_StartAnew\RA_StartAnew\Assets\Art\UnitsAndStructures_GLB\Empire")


def extract_filtered_glb(
    src_glb: pathlib.Path,
    dst_glb: pathlib.Path,
    mesh_pred: Callable[[str], bool],
    anim_pred: Callable[[str], str | None],
) -> dict[str, Any]:
    """Extract specific meshes + animation clips from a source RA3 GLB, bake VEC4 TANGENTs, strip FX."""
    raw = src_glb.read_bytes()
    magic, version, _ = struct.unpack_from("<III", raw, 0)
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

    def get_or_add_mat(old_idx: int | None) -> int | None:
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
    old_to_new: dict[int, int] = {}

    for mi, mesh in enumerate(old_meshes):
        mname = mesh.get("name", "")
        if not mesh_pred(mname):
            continue
        kept_prims = []
        for prim in mesh.get("primitives", []):
            mat_idx = prim.get("material")
            raw_mname = old_materials[mat_idx].get("name", "") if mat_idx is not None else ""
            if imp.is_fx_material(raw_mname):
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

            np_prim = dict(prim)
            np_prim["attributes"] = attrs
            np_prim["material"] = get_or_add_mat(mat_idx)
            kept_prims.append(np_prim)

        if kept_prims:
            old_to_new[mi] = len(new_meshes)
            new_meshes.append({"name": mname, "primitives": kept_prims})

    assert new_meshes, f"Zero kept meshes extracting {dst_glb.name}"

    for node in gltf.get("nodes", []):
        if "mesh" in node:
            old_mi = node["mesh"]
            if old_mi in old_to_new:
                node["mesh"] = old_to_new[old_mi]
            else:
                node.pop("mesh", None)
                node.pop("skin", None)

    gltf["meshes"] = new_meshes
    gltf["materials"] = new_materials
    gltf.pop("textures", None)
    gltf.pop("images", None)
    gltf.pop("samplers", None)

    kept_anims = []
    anim_bindings: dict[str, dict[str, Any]] = {}
    for a in gltf.get("animations", []):
        logical = anim_pred(a.get("name", ""))
        if logical is None:
            continue
        tail = a.get("name", "").split("|")[-1]
        raw_id = tail.split("__", 1)[-1]
        cname = f"{logical}__{raw_id}"
        ac = dict(a)
        ac["name"] = cname
        kept_anims.append(ac)
        anim_bindings[logical] = {"clip": cname, "loop": False}

    if kept_anims:
        gltf["animations"] = kept_anims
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
    }


NANO_CORES = [
    ("powerplant", "struct_empire_powerplant", "帝国发电厂核心", 4.0, 400.0),
    ("refinery", "struct_empire_refinery", "帝国精炼厂核心", 6.0, 450.0),
    ("barracks", "struct_empire_barracks", "武士道场核心", 4.0, 400.0),
    ("warfactory", "struct_empire_warfactory", "机甲工厂核心", 6.0, 450.0),
    ("navalyard", "struct_empire_navalyard", "帝国船坞核心", 5.0, 450.0),
    ("tech_center", "struct_empire_tech_center", "纳米科技主机核心", 8.0, 450.0),
    ("defender_vx", "struct_empire_defender_vx", "防御者-VX核心", 4.0, 250.0),
    ("wave_force_tower", "struct_empire_wave_force_tower", "波能塔核心", 5.0, 350.0),
    ("nanoswarm_hive", "struct_empire_nanoswarm_hive", "纳米虫群核心", 12.0, 500.0),
    ("psionic_decimator", "struct_empire_psionic_decimator", "超能波装置核心", 15.0, 500.0),
]


def main() -> None:
    # 1. Export MCV <-> ConYard transition model (2.37s, 84 channels)
    mcv_trans_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanConstructionYard" / "JapanConstructionYard.glb",
        GLB_OUT_DIR / "JapanMCVTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUMCV_TRANS"),
        anim_pred=lambda n: "Transform" if "JUMCV_TRANS" in n.upper() else None,
    )
    mcv_trans_slots = {s: imp.ensure_material_and_textures(s) for s in mcv_trans_info["material_slots"]}
    (MODEL_DIR / "model_empire_jumcv_trans.model.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "id": "model_empire_jumcv_trans",
                "category": "Unit",
                "meshUri": "pack://models/empire/JapanMCVTrans.glb",
                "transform": {"uniformScale": 0.89, "yawOffsetDeg": 0.0, "pivotOffset": [0.0, 0.0, 0.0]},
                "rendering": {"castShadows": True, "receiveShadows": True},
                "materialSlots": mcv_trans_slots,
                "animations": mcv_trans_info["animations"],
            },
            indent=2,
            ensure_ascii=False,
        )
        + "\n",
        encoding="utf-8",
    )
    print(f"[TRANS] Exported JapanMCVTrans.glb | mats={list(mcv_trans_slots.keys())} | anims={mcv_trans_info['animations']}")

    # 2. Export Giga-Fortress Sea <-> Head transition model (3.53s, 38 channels)
    giga_trans_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanGigaFortress" / "JapanGigaFortress.glb",
        GLB_OUT_DIR / "JapanGigaFortressTrans.glb",
        mesh_pred=lambda n: n.upper() == "JUFORTRESSSHIP_TRANS__NEWSKIN",
        anim_pred=lambda n: "Transform" if "JUFORTRESSSHIP_TRANS" in n.upper() else None,
    )
    giga_trans_slots = {s: imp.ensure_material_and_textures(s) for s in giga_trans_info["material_slots"]}
    (MODEL_DIR / "model_empire_japangigafortress_trans.model.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "id": "model_empire_japangigafortress_trans",
                "category": "Unit",
                "meshUri": "pack://models/empire/JapanGigaFortressTrans.glb",
                "transform": {"uniformScale": 0.78, "yawOffsetDeg": 0.0, "pivotOffset": [0.0, 0.0, 0.0]},
                "rendering": {"castShadows": True, "receiveShadows": True},
                "materialSlots": giga_trans_slots,
                "animations": giga_trans_info["animations"],
            },
            indent=2,
            ensure_ascii=False,
        )
        + "\n",
        encoding="utf-8",
    )
    print(f"[TRANS] Exported JapanGigaFortressTrans.glb | mats={list(giga_trans_slots.keys())} | anims={giga_trans_info['animations']}")

    # Wire timed transition models onto MCV <-> ConYard and Giga-Fortress Sea <-> Head
    trans_wiring = [
        ("unit_empire_mcv.entity.json", "model_empire_jumcv_trans", 2.37, False),
        ("struct_empire_conyard.entity.json", "model_empire_jumcv_trans", 2.37, True),
        ("unit_empire_giga_fortress.entity.json", "model_empire_japangigafortress_trans", 3.53, False),
        ("unit_empire_giga_fortress_head.entity.json", "model_empire_japangigafortress_trans", 3.53, True),
    ]
    for fn, t_model, t_dur, t_rev in trans_wiring:
        ep = ENTITY_DIR / fn
        doc = json.loads(ep.read_text(encoding="utf-8"))
        doc["deployTransitionModelId"] = t_model
        doc["deployTransitionDurationSec"] = t_dur
        doc["deployTransitionReverse"] = t_rev
        ep.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # 3. Export clean shared Empire Nano-Core hover chassis GLB (JUEGG__EGGBASE01)
    egg_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanPowerPlantEgg" / "JapanPowerPlantEgg.glb",
        GLB_OUT_DIR / "JapanNanoCore.glb",
        mesh_pred=lambda n: n.upper() == "JUEGG__EGGBASE01",
        anim_pred=lambda n: None,
    )
    egg_slots = {s: imp.ensure_material_and_textures(s) for s in egg_info["material_slots"]}
    print(f"[CORE] Exported JapanNanoCore.glb | mats={list(egg_slots.keys())}")

    # 4. Generate 10 Nano-Core vehicle entities + unique ModelSpecs and wire nanoCoreEntityId onto all 10 Empire structures
    for slug, struct_id, display_cn, core_time, core_hp in NANO_CORES:
        struct_path = ENTITY_DIR / f"{struct_id}.entity.json"
        struct_doc = json.loads(struct_path.read_text(encoding="utf-8"))

        core_ent_id = f"unit_empire_core_{slug}"
        core_model_id = f"model_empire_core_{slug}"

        # Unique ModelSpec per Nano-Core sharing JapanNanoCore.glb (zero redundant GLB bloat!)
        (MODEL_DIR / f"{core_model_id}.model.json").write_text(
            json.dumps(
                {
                    "schemaVersion": 1,
                    "id": core_model_id,
                    "category": "Unit",
                    "meshUri": "pack://models/empire/JapanNanoCore.glb",
                    "transform": {"uniformScale": 1.05, "yawOffsetDeg": 0.0, "pivotOffset": [0.0, 0.0, 0.0]},
                    "rendering": {"castShadows": True, "receiveShadows": True},
                    "materialSlots": egg_slots,
                },
                indent=2,
                ensure_ascii=False,
            )
            + "\n",
            encoding="utf-8",
        )

        # Amphibious Nano-Core vehicle entity (hidden from Tab R via TransformOnly; built from Tab Q/W via ConYard!)
        core_doc = {
            "schemaVersion": 1,
            "id": core_ent_id,
            "displayName": display_cn,
            "factionId": "faction_empire",
            "category": "Vehicle",
            "tags": ["NanoCore", "Builder", "TransformOnly"],
            "modelId": core_model_id,
            "iconUri": struct_doc["iconUri"],
            "portraitUri": struct_doc["portraitUri"],
            "cost": struct_doc["cost"],
            "buildTimeSec": core_time,
            "maxHp": core_hp,
            "armorType": "LightArmor",
            "visionRadiusMeters": 36.0,
            "deployIntoEntityId": struct_id,
            "footprintRadiusMeters": 1.75,
            "locomotor": {
                "domain": "Amphibious",
                "maxSpeed": 9.2,
                "turnRateDeg": 240.0,
                "crushLevel": 0,
                "crushableLevel": 2,
            },
            "aiCard": {
                "role": "BaseBuilder",
                "aiUsageHint": f"RA3 Empire {display_cn}（两栖机动纳米核心，开至目标地点按F展开为{struct_doc['displayName']}）",
            },
        }
        (ENTITY_DIR / f"{core_ent_id}.entity.json").write_text(
            json.dumps(core_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
        )

        # Wire nanoCoreEntityId onto target Empire structure
        struct_doc["nanoCoreEntityId"] = core_ent_id
        struct_path.write_text(json.dumps(struct_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"  [OK] {struct_id:34s} -> {core_ent_id} (time={core_time}s, hp={core_hp})")

    print("[DONE] Transition models & 10 Empire Nano-Core construction vehicles generated cleanly!")


if __name__ == "__main__":
    main()
