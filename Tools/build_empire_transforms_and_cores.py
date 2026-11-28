#!/usr/bin/env python3
"""
Builds authentic RA3 Empire mechanical transition models:
  - MCV <-> ConYard (2.0s vanilla EA timing)
  - Giga-Fortress Sea <-> Head (3.53s)
  - 4 iconic F-key dual-mode Empire transforms:
      1. Mecha Tengu <-> Jet Tengu (1.30s / 1.20s)
      2. Striker-VX <-> Chopper-VX (1.63s / 1.50s)
      3. Sea-Wing (Naval) <-> Sky-Wing (Air) (2.00s / 2.00s)
      4. Defender-VX (Ground) <-> Defender-VX AA (Air) (1.00s / 1.00s)
  - Authentic Empire Nano-Core unpack scaffold (JapanEggUnpack.glb, JUEGG_UNPACK_Rig)
  - Factory internal bay spawn & natural rally offsets on ConYard / WarFactory / Barracks / NavalYard
  - Complete 10-vehicle Empire Nano-Core (纳米核心) construction system.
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
import sync_empire_animations as anim_sync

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
    anim_pred: Callable[[str], str | tuple[str, bool] | None],
) -> dict[str, Any]:
    """Extract specific meshes + animation clips (channels filtered to kept nodes), bake VEC4 TANGENTs, strip FX."""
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
    kept_old_mesh_set: set[int] = set()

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
            kept_old_mesh_set.add(mi)
            new_meshes.append({"name": mname, "primitives": kept_prims})

    assert new_meshes, f"Zero kept meshes extracting {dst_glb.name}"
    kept_nodes = anim_sync.collect_kept_node_set(gltf, kept_old_mesh_set)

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
        res = anim_pred(a.get("name", ""))
        if res is None:
            continue
        if isinstance(res, tuple):
            logical, loop = res
        else:
            logical, loop = res, False
        kept_ch = [ch for ch in a.get("channels", []) if ch.get("target", {}).get("node") in kept_nodes]
        if not kept_ch:
            continue
        tail = a.get("name", "").split("|")[-1]
        raw_id = tail.split("__", 1)[-1]
        cname = f"{logical}__{raw_id}"
        ac = dict(a)
        ac["name"] = cname
        ac["channels"] = kept_ch
        kept_anims.append(ac)
        anim_bindings[logical] = {"clip": cname, "loop": loop}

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


def write_model_spec(
    model_id: str,
    category: str,
    glb_filename: str,
    scale: float,
    slots: dict[str, str],
    animations: dict[str, dict[str, Any]] | None = None,
    pivot_offset: list[float] | None = None,
) -> None:
    doc: dict[str, Any] = {
        "schemaVersion": 1,
        "id": model_id,
        "category": category,
        "meshUri": f"pack://models/empire/{glb_filename}",
        "transform": {
            "uniformScale": scale,
            "yawOffsetDeg": 0.0,
            "pivotOffset": pivot_offset if pivot_offset is not None else [0.0, 0.0, 0.0],
        },
        "rendering": {"castShadows": True, "receiveShadows": True},
        "materialSlots": slots,
    }
    if animations:
        doc["animations"] = animations
    (MODEL_DIR / f"{model_id}.model.json").write_text(
        json.dumps(doc, indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
    )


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

# Local [X, Z] exit bay start & natural rally offsets for Empire production facilities (+Z is front ramp/door!)
FACTORY_EXIT_OFFSETS: dict[str, tuple[list[float], list[float]]] = {
    "struct_empire_conyard": ([0.0, 2.2], [0.0, 10.5]),
    "struct_empire_warfactory": ([0.0, 0.4], [0.0, 9.8]),
    "struct_empire_barracks": ([0.0, 1.2], [0.0, 7.8]),
    "struct_empire_navalyard": ([0.0, 0.5], [0.0, 11.5]),
}


def build_dual_mode_empire_forms() -> None:
    """Export all 4 iconic RA3 Empire F-key dual-mode transforms + their secondary entity definitions."""
    # --- 1. Mecha Tengu <-> Jet Tengu ---
    tengu_src = RA_GLB_DIR / "JapanAntiInfantryVehicle" / "JapanAntiInfantryVehicle.glb"
    jet_info = extract_filtered_glb(
        tengu_src,
        GLB_OUT_DIR / "JapanJetTengu.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIINFANTRYVEHICLEFLYING_SKN__"),
        anim_pred=lambda n: (
            ("Idle", True) if "FLYING_IDLA" in n.upper()
            else ("Move", True) if "FLYING_RUNA" in n.upper()
            else None
        ),
    )
    jet_slots = {s: imp.ensure_material_and_textures(s) for s in jet_info["material_slots"]}
    write_model_spec("model_empire_jet_tengu", "Unit", "JapanJetTengu.glb", 1.153, jet_slots, jet_info["animations"])

    t2j_info = extract_filtered_glb(
        tengu_src,
        GLB_OUT_DIR / "JapanTenguToJetTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIINFANTRYVEHICLEFLYING_SKN__"),
        anim_pred=lambda n: "Transform" if n.upper().endswith("JUANTIINFANTRYVEHICLE_TRANS") else None,
    )
    t2j_slots = {s: imp.ensure_material_and_textures(s) for s in t2j_info["material_slots"]}
    write_model_spec("model_empire_tengu_to_jet_trans", "Unit", "JapanTenguToJetTrans.glb", 1.153, t2j_slots, t2j_info["animations"])

    j2t_info = extract_filtered_glb(
        tengu_src,
        GLB_OUT_DIR / "JapanJetToTenguTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIINFANTRYVEHICLEFLYING_SKN__"),
        anim_pred=lambda n: "Transform" if "FLYING_TRANS" in n.upper() else None,
    )
    j2t_slots = {s: imp.ensure_material_and_textures(s) for s in j2t_info["material_slots"]}
    write_model_spec("model_empire_jet_to_tengu_trans", "Unit", "JapanJetToTenguTrans.glb", 1.153, j2t_slots, j2t_info["animations"])

    mecha_path = ENTITY_DIR / "unit_empire_mecha_tengu.entity.json"
    mecha_doc = json.loads(mecha_path.read_text(encoding="utf-8"))
    mecha_doc["deployIntoEntityId"] = "unit_empire_jet_tengu"
    mecha_doc["deployTransitionModelId"] = "model_empire_tengu_to_jet_trans"
    mecha_doc["deployTransitionDurationSec"] = 1.30
    mecha_doc["deployTransitionReverse"] = False
    mecha_path.write_text(json.dumps(mecha_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    jet_doc = {
        "schemaVersion": 1,
        "id": "unit_empire_jet_tengu",
        "displayName": "天狗喷气机",
        "factionId": "faction_empire",
        "category": "Aircraft",
        "tags": ["Air", "AntiAir", "Scout", "TransformOnly"],
        "modelId": "model_empire_jet_tengu",
        "iconUri": mecha_doc["iconUri"],
        "portraitUri": mecha_doc["portraitUri"],
        "cost": mecha_doc["cost"],
        "buildTimeSec": mecha_doc["buildTimeSec"],
        "maxHp": mecha_doc["maxHp"],
        "armorType": "Aircraft",
        "visionRadiusMeters": 56.0,
        "deployIntoEntityId": "unit_empire_mecha_tengu",
        "deployTransitionModelId": "model_empire_jet_to_tengu_trans",
        "deployTransitionDurationSec": 1.20,
        "deployTransitionReverse": False,
        "footprintRadiusMeters": 1.92,
        "locomotor": {
            "domain": "Air",
            "maxSpeed": 15.5,
            "turnRateDeg": 260.0,
            "crushLevel": 0,
            "crushableLevel": 0,
        },
        "weaponIds": ["wpn_aa_missile_vx"],
        "aiCard": {
            "role": "AirSuperiority",
            "aiUsageHint": "RA3 Empire 天狗喷气机（制空形态，按F降落变形为机甲天狗）",
        },
    }
    (ENTITY_DIR / "unit_empire_jet_tengu.entity.json").write_text(
        json.dumps(jet_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    print(f"[DUAL] Mecha Tengu <-> Jet Tengu | jet_anims={list(jet_info['animations'].keys())}")

    # --- 2. Striker-VX <-> Chopper-VX ---
    vx_src = RA_GLB_DIR / "JapanAntiAirVehicleTech1" / "JapanAntiAirVehicleTech1.glb"
    chopper_info = extract_filtered_glb(
        vx_src,
        GLB_OUT_DIR / "JapanChopperVX.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIAIRVEHICLETECH1_AIR_SKN__"),
        anim_pred=lambda n: (
            ("Move", True) if "AIR_MOVA" in n.upper()
            else ("Idle", True) if "AIR_AIDA" in n.upper()
            else None
        ),
    )
    chopper_slots = {s: imp.ensure_material_and_textures(s) for s in chopper_info["material_slots"]}
    write_model_spec("model_empire_chopper_vx", "Unit", "JapanChopperVX.glb", 0.862, chopper_slots, chopper_info["animations"])

    vx_air_info = extract_filtered_glb(
        vx_src,
        GLB_OUT_DIR / "JapanStrikerToChopperTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIAIRVEHICLETECH1_TRANS__"),
        anim_pred=lambda n: "Transform" if n.upper().endswith("JUANTIAIRVEHICLETECH1_TRANS") else None,
    )
    vx_air_slots = {s: imp.ensure_material_and_textures(s) for s in vx_air_info["material_slots"]}
    write_model_spec("model_empire_vx_to_air_trans", "Unit", "JapanStrikerToChopperTrans.glb", 0.862, vx_air_slots, vx_air_info["animations"])

    vx_gnd_info = extract_filtered_glb(
        vx_src,
        GLB_OUT_DIR / "JapanChopperToStrikerTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUANTIAIRVEHICLETECH1_TRANS2__"),
        anim_pred=lambda n: "Transform" if "TRANS2" in n.upper() else None,
    )
    vx_gnd_slots = {s: imp.ensure_material_and_textures(s) for s in vx_gnd_info["material_slots"]}
    write_model_spec("model_empire_vx_to_ground_trans", "Unit", "JapanChopperToStrikerTrans.glb", 0.862, vx_gnd_slots, vx_gnd_info["animations"])

    striker_path = ENTITY_DIR / "unit_empire_striker_vx.entity.json"
    striker_doc = json.loads(striker_path.read_text(encoding="utf-8"))
    striker_doc["deployIntoEntityId"] = "unit_empire_chopper_vx"
    striker_doc["deployTransitionModelId"] = "model_empire_vx_to_air_trans"
    striker_doc["deployTransitionDurationSec"] = 1.63
    striker_doc["deployTransitionReverse"] = False
    striker_path.write_text(json.dumps(striker_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    chopper_doc = {
        "schemaVersion": 1,
        "id": "unit_empire_chopper_vx",
        "displayName": "直升机-VX",
        "factionId": "faction_empire",
        "category": "Aircraft",
        "tags": ["Air", "AntiArmor", "TransformOnly"],
        "modelId": "model_empire_chopper_vx",
        "iconUri": striker_doc["iconUri"],
        "portraitUri": striker_doc["portraitUri"],
        "cost": striker_doc["cost"],
        "buildTimeSec": striker_doc["buildTimeSec"],
        "maxHp": striker_doc["maxHp"],
        "armorType": "Aircraft",
        "visionRadiusMeters": 52.0,
        "deployIntoEntityId": "unit_empire_striker_vx",
        "deployTransitionModelId": "model_empire_vx_to_ground_trans",
        "deployTransitionDurationSec": 1.50,
        "deployTransitionReverse": False,
        "footprintRadiusMeters": 2.1,
        "locomotor": {
            "domain": "Air",
            "maxSpeed": 13.0,
            "turnRateDeg": 220.0,
            "crushLevel": 0,
            "crushableLevel": 0,
        },
        "weaponIds": ["wpn_photon_rocket"],
        "aiCard": {
            "role": "Gunship",
            "aiUsageHint": "RA3 Empire 直升机-VX（对地反装甲形态，按F降落变形为防空打击者-VX）",
        },
    }
    (ENTITY_DIR / "unit_empire_chopper_vx.entity.json").write_text(
        json.dumps(chopper_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    print(f"[DUAL] Striker-VX <-> Chopper-VX | chopper_anims={list(chopper_info['animations'].keys())}")

    # --- 3. Sea-Wing (Naval AA) <-> Sky-Wing (Air Anti-Ground) ---
    sw_src = RA_GLB_DIR / "JapanAntiAirShip" / "JapanAntiAirShip.glb"
    sky_info = extract_filtered_glb(
        sw_src,
        GLB_OUT_DIR / "JapanSkyWing.glb",
        mesh_pred=lambda n: n.upper() == "JUANTISHIPAIRCRAFT_SKN__NEWSKIN",
        anim_pred=lambda n: (
            ("Move", True) if "FLYA" in n.upper()
            else ("Idle", True) if "MOVA" in n.upper()
            else None
        ),
    )
    sky_slots = {s: imp.ensure_material_and_textures(s) for s in sky_info["material_slots"]}
    write_model_spec(
        "model_empire_sky_wing", "Unit", "JapanSkyWing.glb", 1.05, sky_slots,
        sky_info["animations"], pivot_offset=[0.0, -3.623, 0.0],
    )

    sw_air_info = extract_filtered_glb(
        sw_src,
        GLB_OUT_DIR / "JapanSeaWingToAirTrans.glb",
        mesh_pred=lambda n: n.upper() == "JUANTISHIPAIRCRAFT_SKN__NEWSKIN",
        anim_pred=lambda n: "Transform" if "2AIR" in n.upper() else None,
    )
    sw_air_slots = {s: imp.ensure_material_and_textures(s) for s in sw_air_info["material_slots"]}
    write_model_spec(
        "model_empire_seawing_to_air_trans", "Unit", "JapanSeaWingToAirTrans.glb", 1.05, sw_air_slots,
        sw_air_info["animations"], pivot_offset=[0.0, -3.623, 0.0],
    )

    sw_sea_info = extract_filtered_glb(
        sw_src,
        GLB_OUT_DIR / "JapanSkyWingToSeaTrans.glb",
        mesh_pred=lambda n: n.upper() == "JUANTISHIPAIRCRAFT_SKN__NEWSKIN",
        anim_pred=lambda n: "Transform" if "2WTR" in n.upper() else None,
    )
    sw_sea_slots = {s: imp.ensure_material_and_textures(s) for s in sw_sea_info["material_slots"]}
    write_model_spec(
        "model_empire_skywing_to_sea_trans", "Unit", "JapanSkyWingToSeaTrans.glb", 1.05, sw_sea_slots,
        sw_sea_info["animations"], pivot_offset=[0.0, -3.623, 0.0],
    )

    seawing_path = ENTITY_DIR / "unit_empire_sea_wing.entity.json"
    seawing_doc = json.loads(seawing_path.read_text(encoding="utf-8"))
    seawing_doc["locomotor"]["domain"] = "Naval"
    seawing_doc["locomotor"]["maxSpeed"] = 10.5
    seawing_doc["deployIntoEntityId"] = "unit_empire_sky_wing"
    seawing_doc["deployTransitionModelId"] = "model_empire_seawing_to_air_trans"
    seawing_doc["deployTransitionDurationSec"] = 2.00
    seawing_doc["deployTransitionReverse"] = False
    seawing_path.write_text(json.dumps(seawing_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    skywing_doc = {
        "schemaVersion": 1,
        "id": "unit_empire_sky_wing",
        "displayName": "天翼战机",
        "factionId": "faction_empire",
        "category": "Aircraft",
        "tags": ["Air", "AntiGround", "TransformOnly"],
        "modelId": "model_empire_sky_wing",
        "iconUri": seawing_doc["iconUri"],
        "portraitUri": seawing_doc["portraitUri"],
        "cost": seawing_doc["cost"],
        "buildTimeSec": seawing_doc["buildTimeSec"],
        "maxHp": seawing_doc["maxHp"],
        "armorType": "Aircraft",
        "visionRadiusMeters": 58.0,
        "deployIntoEntityId": "unit_empire_sea_wing",
        "deployTransitionModelId": "model_empire_skywing_to_sea_trans",
        "deployTransitionDurationSec": 2.00,
        "deployTransitionReverse": False,
        "footprintRadiusMeters": 2.1,
        "locomotor": {
            "domain": "Air",
            "maxSpeed": 14.5,
            "turnRateDeg": 240.0,
            "crushLevel": 0,
            "crushableLevel": 0,
        },
        "weaponIds": ["wpn_photon_rocket"],
        "aiCard": {
            "role": "StrikeAircraft",
            "aiUsageHint": "RA3 Empire 天翼对地战机（按F潜回水面变形为海翼防空潜艇）",
        },
    }
    (ENTITY_DIR / "unit_empire_sky_wing.entity.json").write_text(
        json.dumps(skywing_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    print(f"[DUAL] Sea-Wing <-> Sky-Wing | sky_anims={list(sky_info['animations'].keys())}")

    # --- 4. Defender-VX (Ground Turret) <-> Defender-VX AA (Air Missile Turret) ---
    def_src = RA_GLB_DIR / "JapanBaseDefense" / "JapanBaseDefense.glb"
    def_aa_info = extract_filtered_glb(
        def_src,
        GLB_OUT_DIR / "JapanDefenderVXAA.glb",
        mesh_pred=lambda n: n.upper() == "JBBASEDEFENSE_SKN__NEWSKIN",
        anim_pred=lambda n: ("FirePrimary", True) if "ATKA" in n.upper() else None,
    )
    def_aa_slots = {s: imp.ensure_material_and_textures(s) for s in def_aa_info["material_slots"]}
    write_model_spec("model_empire_defender_vx_aa", "Structure", "JapanDefenderVXAA.glb", 1.035, def_aa_slots, def_aa_info["animations"])

    def_tr_info = extract_filtered_glb(
        def_src,
        GLB_OUT_DIR / "JapanDefenderVXTrans.glb",
        mesh_pred=lambda n: n.upper() == "JBBASEDEFENSE_SKN__NEWSKIN",
        anim_pred=lambda n: "Transform" if "JBBASEDEFENSE_TRANS" in n.upper() else None,
    )
    def_tr_slots = {s: imp.ensure_material_and_textures(s) for s in def_tr_info["material_slots"]}
    write_model_spec("model_empire_defender_vx_trans", "Structure", "JapanDefenderVXTrans.glb", 1.035, def_tr_slots, def_tr_info["animations"])

    def_path = ENTITY_DIR / "struct_empire_defender_vx.entity.json"
    def_doc = json.loads(def_path.read_text(encoding="utf-8"))
    def_doc["weaponIds"] = ["wpn_photon_rocket"]
    def_doc["deployIntoEntityId"] = "struct_empire_defender_vx_aa"
    def_doc["deployTransitionModelId"] = "model_empire_defender_vx_trans"
    def_doc["deployTransitionDurationSec"] = 1.00
    def_doc["deployTransitionReverse"] = False
    def_path.write_text(json.dumps(def_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    def_aa_doc = {
        "schemaVersion": 1,
        "id": "struct_empire_defender_vx_aa",
        "displayName": "防御者-VX (防空)",
        "factionId": "faction_empire",
        "category": "Structure",
        "tags": ["Defense", "Turret", "AntiAir", "TransformOnly"],
        "modelId": "model_empire_defender_vx_aa",
        "iconUri": def_doc["iconUri"],
        "portraitUri": def_doc["portraitUri"],
        "cost": def_doc["cost"],
        "buildTimeSec": def_doc["buildTimeSec"],
        "maxHp": def_doc["maxHp"],
        "armorType": "Structure",
        "visionRadiusMeters": 60.0,
        "powerDelta": -35,
        "prerequisites": ["struct_empire_powerplant"],
        "buildingGridSize": [4, 4],
        "deployIntoEntityId": "struct_empire_defender_vx",
        "deployTransitionModelId": "model_empire_defender_vx_trans",
        "deployTransitionDurationSec": 1.00,
        "deployTransitionReverse": True,
        "weaponIds": ["wpn_aa_missile_vx"],
        "aiCard": {
            "role": "BaseDefense",
            "aiUsageHint": "RA3 Empire 防御者-VX 防空导弹模式（按F切换回对地反装甲炮塔）",
        },
    }
    (ENTITY_DIR / "struct_empire_defender_vx_aa.entity.json").write_text(
        json.dumps(def_aa_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    print(f"[DUAL] Defender-VX <-> Defender-VX AA | trans_anims={list(def_tr_info['animations'].keys())}")


def main() -> None:
    # 1. Export MCV <-> ConYard transition model (2.0s EA vanilla timing)
    mcv_trans_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanConstructionYard" / "JapanConstructionYard.glb",
        GLB_OUT_DIR / "JapanMCVTrans.glb",
        mesh_pred=lambda n: n.upper().startswith("JUMCV_TRANS"),
        anim_pred=lambda n: "Transform" if "JUMCV_TRANS" in n.upper() else None,
    )
    mcv_trans_slots = {s: imp.ensure_material_and_textures(s) for s in mcv_trans_info["material_slots"]}
    write_model_spec("model_empire_jumcv_trans", "Unit", "JapanMCVTrans.glb", 0.89, mcv_trans_slots, mcv_trans_info["animations"])
    print(f"[TRANS] Exported JapanMCVTrans.glb | mats={list(mcv_trans_slots.keys())} | anims={mcv_trans_info['animations']}")

    # 2. Export Giga-Fortress Sea <-> Head transition model (3.53s)
    giga_trans_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanGigaFortress" / "JapanGigaFortress.glb",
        GLB_OUT_DIR / "JapanGigaFortressTrans.glb",
        mesh_pred=lambda n: n.upper() == "JUFORTRESSSHIP_TRANS__NEWSKIN",
        anim_pred=lambda n: "Transform" if "JUFORTRESSSHIP_TRANS" in n.upper() else None,
    )
    giga_trans_slots = {s: imp.ensure_material_and_textures(s) for s in giga_trans_info["material_slots"]}
    write_model_spec("model_empire_japangigafortress_trans", "Unit", "JapanGigaFortressTrans.glb", 0.78, giga_trans_slots, giga_trans_info["animations"])
    print(f"[TRANS] Exported JapanGigaFortressTrans.glb | mats={list(giga_trans_slots.keys())} | anims={giga_trans_info['animations']}")

    # 3. Export authentic Empire Nano-Core unpack scaffold (JUEGG_UNPACK_Rig|Build__JUEGG_UNPACK)
    unpack_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanWarFactory" / "JapanWarFactory.glb",
        GLB_OUT_DIR / "JapanEggUnpack.glb",
        mesh_pred=lambda n: n.upper().startswith("JUEGG_UNPACK"),
        anim_pred=lambda n: "Build" if "JUEGG_UNPACK" in n.upper() else None,
    )
    unpack_slots = {s: imp.ensure_material_and_textures(s) for s in unpack_info["material_slots"]}
    write_model_spec("model_empire_egg_unpack", "Prop", "JapanEggUnpack.glb", 1.12, unpack_slots, unpack_info["animations"])
    print(f"[UNPACK] Exported JapanEggUnpack.glb | mats={list(unpack_slots.keys())} | anims={unpack_info['animations']}")

    # Wire timed transition models onto MCV <-> ConYard (EA vanilla 2.0s) and Giga-Fortress Sea <-> Head (3.53s)
    trans_wiring = [
        ("unit_empire_mcv.entity.json", "model_empire_jumcv_trans", 2.0, False),
        ("struct_empire_conyard.entity.json", "model_empire_jumcv_trans", 2.0, True),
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

    # Wire factory bay spawn & natural rally offsets onto Empire production structures
    for struct_id, (start_off, rally_off) in FACTORY_EXIT_OFFSETS.items():
        ep = ENTITY_DIR / f"{struct_id}.entity.json"
        doc = json.loads(ep.read_text(encoding="utf-8"))
        doc["factoryExitStartOffset"] = start_off
        doc["factoryRallyOffset"] = rally_off
        ep.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"[FACTORY] {struct_id:26s} | exitStart={start_off} rally={rally_off}")

    # 4. Export clean shared Empire Nano-Core hover chassis GLB (JUEGG__EGGBASE01)
    egg_info = extract_filtered_glb(
        RA_GLB_DIR / "JapanPowerPlantEgg" / "JapanPowerPlantEgg.glb",
        GLB_OUT_DIR / "JapanNanoCore.glb",
        mesh_pred=lambda n: n.upper() == "JUEGG__EGGBASE01",
        anim_pred=lambda n: None,
    )
    egg_slots = {s: imp.ensure_material_and_textures(s) for s in egg_info["material_slots"]}
    print(f"[CORE] Exported JapanNanoCore.glb | mats={list(egg_slots.keys())}")

    # 5. Generate 10 Nano-Core vehicle entities + unique ModelSpecs and wire nanoCoreEntityId onto all 10 Empire structures
    for slug, struct_id, display_cn, core_time, core_hp in NANO_CORES:
        struct_path = ENTITY_DIR / f"{struct_id}.entity.json"
        struct_doc = json.loads(struct_path.read_text(encoding="utf-8"))

        core_ent_id = f"unit_empire_core_{slug}"
        core_model_id = f"model_empire_core_{slug}"
        write_model_spec(core_model_id, "Unit", "JapanNanoCore.glb", 1.05, egg_slots)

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

        struct_doc["nanoCoreEntityId"] = core_ent_id
        struct_path.write_text(json.dumps(struct_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"  [OK] {struct_id:34s} -> {core_ent_id} (time={core_time}s, hp={core_hp})")

    # 6. Export 4 dual-mode F-key transforms (Tengu, Striker-VX, Sea-Wing, Defender-VX)
    build_dual_mode_empire_forms()
    print("[DONE] All Empire transition models, EggUnpack scaffold, 10 Nano-Cores & 4 dual-mode forms generated cleanly!")


if __name__ == "__main__":
    main()
