#!/usr/bin/env python3
"""
CNC_V0 — Detailed Procedural glTF 2.0 (.glb) RTS Environment Prop Generator.
Generates grounded, multi-material architectural & organic nature props with earth skirts,
lattice steel trusses, multi-bough conifer canopies, and realistic scattered RA2 ore beds.
Zero external dependencies beyond numpy; zero Unity .meta pollution.
"""

import json
import math
import struct
from pathlib import Path

import numpy as np

REPO_ROOT = Path(__file__).resolve().parent.parent
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
PROPS_DIR = BASE_PACK / "models" / "props"
MODELS_DIR = BASE_PACK / "models"
MATS_DIR = BASE_PACK / "materials"


class MeshBuilder:
    def __init__(self) -> None:
        self.positions: list[list[float]] = []
        self.normals: list[list[float]] = []
        self.uvs: list[list[float]] = []
        self.indices: list[int] = []

    def add_quad(self, p0, p1, p2, p3, u_scale: float = 1.0, v_scale: float = 1.0) -> None:
        v0 = np.array(p0, dtype=np.float32)
        v1 = np.array(p1, dtype=np.float32)
        v2 = np.array(p2, dtype=np.float32)
        v3 = np.array(p3, dtype=np.float32)
        n = np.cross(v1 - v0, v2 - v0)
        norm = float(np.linalg.norm(n))
        n = (n / norm) if norm > 1e-6 else np.array([0.0, 1.0, 0.0], dtype=np.float32)
        base = len(self.positions)
        for p, uv in zip([v0, v1, v2, v3], [(0.0, 0.0), (u_scale, 0.0), (u_scale, v_scale), (0.0, v_scale)]):
            self.positions.append(p.tolist())
            self.normals.append(n.tolist())
            self.uvs.append([float(uv[0]), float(uv[1])])
        self.indices.extend([base, base + 1, base + 2, base, base + 2, base + 3])

    def add_tri(self, p0, p1, p2, uv_scale: float = 1.0) -> None:
        v0 = np.array(p0, dtype=np.float32)
        v1 = np.array(p1, dtype=np.float32)
        v2 = np.array(p2, dtype=np.float32)
        n = np.cross(v1 - v0, v2 - v0)
        norm = float(np.linalg.norm(n))
        n = (n / norm) if norm > 1e-6 else np.array([0.0, 1.0, 0.0], dtype=np.float32)
        base = len(self.positions)
        for p, uv in zip([v0, v1, v2], [(0.0, 0.0), (uv_scale, 0.0), (0.5 * uv_scale, uv_scale)]):
            self.positions.append(p.tolist())
            self.normals.append(n.tolist())
            self.uvs.append([float(uv[0]), float(uv[1])])
        self.indices.extend([base, base + 1, base + 2])

    def add_box(self, cx: float, cy: float, cz: float, sx: float, sy: float, sz: float, taper_top: float = 1.0) -> None:
        hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
        tx, tz = hx * taper_top, hz * taper_top
        y0, y1 = cy - hy, cy + hy
        b0 = (cx - hx, y0, cz - hz)
        b1 = (cx + hx, y0, cz - hz)
        b2 = (cx + hx, y0, cz + hz)
        b3 = (cx - hx, y0, cz + hz)
        t0 = (cx - tx, y1, cz - tz)
        t1 = (cx + tx, y1, cz - tz)
        t2 = (cx + tx, y1, cz + tz)
        t3 = (cx - tx, y1, cz + tz)
        # Outward CCW faces in glTF 2.0 right-handed coordinates
        self.add_quad(t0, t3, t2, t1, sx * 0.22, sz * 0.22)  # +Y top
        self.add_quad(b0, t0, t1, b1, sx * 0.22, sy * 0.22)  # -Z front
        self.add_quad(b2, t2, t3, b3, sx * 0.22, sy * 0.22)  # +Z back
        self.add_quad(b3, t3, t0, b0, sz * 0.22, sy * 0.22)  # -X left
        self.add_quad(b1, t1, t2, b2, sz * 0.22, sy * 0.22)  # +X right

    def add_strut(self, p0, p1, radius: float = 0.09) -> None:
        a = np.array(p0, dtype=np.float32)
        b = np.array(p1, dtype=np.float32)
        d = b - a
        length = float(np.linalg.norm(d))
        if length < 1e-4:
            return
        axis = d / length
        ref = np.array([1.0, 0.0, 0.0], dtype=np.float32) if abs(float(axis[1])) > 0.9 else np.array([0.0, 1.0, 0.0], dtype=np.float32)
        u = np.cross(ref, axis)
        u /= max(1e-6, float(np.linalg.norm(u)))
        v = np.cross(axis, u)
        c = [(-u - v) * radius, (u - v) * radius, (u + v) * radius, (-u + v) * radius]
        for i in range(4):
            j = (i + 1) % 4
            self.add_quad(a + c[i], a + c[j], b + c[j], b + c[i], radius * 2.0, length * 0.3)
        self.add_quad(b + c[0], b + c[1], b + c[2], b + c[3], radius * 2.0, radius * 2.0)

    def add_cone(
        self,
        cx: float,
        y0: float,
        cz: float,
        r0: float,
        r1: float,
        height: float,
        sides: int = 8,
        phase: float = 0.0,
        jitter_rng: np.random.Generator | None = None,
        jitter_amt: float = 0.0,
        apex_offset_xz: tuple[float, float] = (0.0, 0.0),
        cap_top: bool = False,
    ) -> None:
        y1 = y0 + height
        ax = cx + apex_offset_xz[0]
        az = cz + apex_offset_xz[1]
        radii = []
        for i in range(sides):
            j = float(jitter_rng.uniform(1.0 - jitter_amt, 1.0 + jitter_amt)) if jitter_rng is not None and jitter_amt > 0.0 else 1.0
            radii.append(j)
        top_pts = []
        for i in range(sides):
            j = (i + 1) % sides
            a0 = phase + 2.0 * math.pi * i / sides
            a1 = phase + 2.0 * math.pi * j / sides
            c0, s0 = math.cos(a0), math.sin(a0)
            c1, s1 = math.cos(a1), math.sin(a1)
            p0 = (cx + r0 * radii[i] * c0, y0, cz + r0 * radii[i] * s0)
            p1 = (cx + r0 * radii[j] * c1, y0, cz + r0 * radii[j] * s1)
            if r1 <= 1e-4:
                self.add_tri(p0, (ax, y1, az), p1, uv_scale=max(0.25, r0 * 0.4))
            else:
                q0 = (ax + r1 * radii[i] * c0, y1, az + r1 * radii[i] * s0)
                q1 = (ax + r1 * radii[j] * c1, y1, az + r1 * radii[j] * s1)
                self.add_quad(p0, q0, q1, p1, max(0.2, r0 * 0.35), max(0.2, height * 0.35))
                top_pts.append(q0)
        if cap_top and r1 > 1e-4 and len(top_pts) >= 3:
            cap_center = (ax, y1 + 0.01, az)
            for i in range(sides):
                j = (i + 1) % sides
                pts = [cap_center, top_pts[j], top_pts[i]]
                base = len(self.positions)
                for pt in pts:
                    self.positions.append([float(pt[0]), float(pt[1]), float(pt[2])])
                    self.normals.append([0.0, 1.0, 0.0])
                    self.uvs.append([0.5 + (float(pt[0]) - ax) * 0.28, 0.5 + (float(pt[2]) - az) * 0.28])
                self.indices.extend([base, base + 1, base + 2])


def export_glb(path: Path, parts: list[tuple[str, MeshBuilder]]) -> None:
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

    for idx, (slot_name, mb) in enumerate(parts):
        if not mb.positions:
            continue
        pos = np.array(mb.positions, dtype=np.float32)
        nrm = np.array(mb.normals, dtype=np.float32)
        uv = np.array(mb.uvs, dtype=np.float32)
        ind = np.array(mb.indices, dtype=np.uint32)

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
            "pbrMetallicRoughness": {"baseColorFactor": [0.85, 0.85, 0.85, 1.0], "metallicFactor": 0.05, "roughnessFactor": 0.75},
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
        "asset": {"version": "2.0", "generator": "CNC_V0_PropGen_V2"},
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


def write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def build_concrete_wall() -> None:
    soil = MeshBuilder()
    concrete = MeshBuilder()
    trim = MeshBuilder()
    steel = MeshBuilder()

    # Grounded earth/gravel foundation skirt so wall blends into terrain
    soil.add_box(0.0, 0.06, 0.0, 12.2, 0.14, 3.3, taper_top=0.80)
    # Sloped blast-deflector concrete base plinth
    concrete.add_box(0.0, 0.38, 0.0, 12.05, 0.62, 2.55, taper_top=0.82)
    # Main reinforced concrete wall core + recessed armor bays
    concrete.add_box(0.0, 1.25, 0.0, 12.0, 1.30, 1.72, taper_top=0.94)
    # Overhanging weathered concrete coping & crenellations
    trim.add_box(0.0, 2.02, 0.0, 12.12, 0.28, 2.02, taper_top=0.95)
    for cx in (-4.5, -1.5, 1.5, 4.5):
        trim.add_box(cx, 2.24, 0.0, 1.85, 0.20, 1.75, taper_top=0.90)
    # Heavy steel vertical buttresses & tie plates
    for bx in (-5.2, -2.6, 0.0, 2.6, 5.2):
        steel.add_box(bx, 1.05, 0.0, 0.44, 1.98, 2.22, taper_top=0.80)
        steel.add_box(bx, 0.40, 0.0, 0.62, 0.65, 2.68, taper_top=0.76)

    export_glb(
        PROPS_DIR / "prop_concrete_wall.glb",
        [("Soil", soil), ("Concrete", concrete), ("ConcreteTrim", trim), ("Steel", steel)],
    )


def build_wall_bastion() -> None:
    soil = MeshBuilder()
    concrete = MeshBuilder()
    trim = MeshBuilder()
    steel = MeshBuilder()

    soil.add_box(0.0, 0.07, 0.0, 4.8, 0.16, 4.8, taper_top=0.80)
    # Octagonal/stepped heavy bunker plinth
    concrete.add_box(0.0, 0.55, 0.0, 3.95, 0.95, 3.95, taper_top=0.84)
    concrete.add_box(0.0, 1.65, 0.0, 3.25, 1.45, 3.25, taper_top=0.90)
    # Heavy overhanging parapet deck
    trim.add_box(0.0, 2.52, 0.0, 3.55, 0.34, 3.55, taper_top=0.94)
    for sx in (-1.35, 1.35):
        for sz in (-1.35, 1.35):
            trim.add_box(sx, 2.82, sz, 0.72, 0.32, 0.72, taper_top=0.88)
            steel.add_box(sx * 1.12, 1.35, sz * 1.12, 0.48, 2.35, 0.48, taper_top=0.82)
    # Armored observation cupola + antenna mast
    steel.add_cone(0.0, 2.68, 0.0, 1.05, 0.68, 0.52, sides=8, cap_top=True)
    steel.add_strut((0.35, 3.15, 0.35), (0.35, 4.35, 0.35), radius=0.04)

    export_glb(
        PROPS_DIR / "prop_wall_bastion.glb",
        [("Soil", soil), ("Concrete", concrete), ("ConcreteTrim", trim), ("Steel", steel)],
    )


def build_tech_derrick() -> None:
    soil = MeshBuilder()
    concrete = MeshBuilder()
    trim = MeshBuilder()
    steel = MeshBuilder()

    # Grounded industrial compound pad
    soil.add_box(0.0, 0.06, 0.0, 8.6, 0.14, 7.6, taper_top=0.86)
    concrete.add_box(0.0, 0.32, 0.0, 7.4, 0.50, 6.4, taper_top=0.94)
    trim.add_box(-0.9, 0.72, 0.0, 4.4, 0.36, 4.4, taper_top=0.92)

    # 1. Cylindrical reserve oil tank on +X side of pad
    trim.add_cone(2.15, 0.55, -1.35, 1.15, 1.12, 2.15, sides=12, cap_top=True)
    steel.add_strut((0.6, 1.2, -1.35), (1.1, 1.2, -1.35), radius=0.11)

    # 2. 4-legged tapered lattice steel oil derrick tower (-0.9, 0) with real diagonal X-bracing!
    cx, cz = -0.9, 0.0
    levels = [
        (0.85, 1.55),
        (2.85, 1.22),
        (4.85, 0.92),
        (6.85, 0.64),
        (8.65, 0.42),
    ]
    for li in range(len(levels) - 1):
        y0, w0 = levels[li]
        y1, w1 = levels[li + 1]
        c0 = [(cx - w0, y0, cz - w0), (cx + w0, y0, cz - w0), (cx + w0, y0, cz + w0), (cx - w0, y0, cz + w0)]
        c1 = [(cx - w1, y1, cz - w1), (cx + w1, y1, cz - w1), (cx + w1, y1, cz + w1), (cx - w1, y1, cz + w1)]
        for k in range(4):
            kn = (k + 1) % 4
            steel.add_strut(c0[k], c1[k], radius=0.11)       # Corner leg
            steel.add_strut(c1[k], c1[kn], radius=0.07)      # Horizontal girt
            steel.add_strut(c0[k], c1[kn], radius=0.05)      # X-brace A
            steel.add_strut(c0[kn], c1[k], radius=0.05)      # X-brace B

    # Crown block & drill pipe down the center
    steel.add_box(cx, 8.95, cz, 1.15, 0.42, 1.15, taper_top=0.82)
    steel.add_strut((cx, 0.85, cz), (cx, 9.65, cz), radius=0.10)

    # 3. Classic RA2 Pumpjack ("磕头机" A-frame + angled walking beam + horsehead) on +Z/+X side
    px, pz = 1.95, 1.35
    steel.add_strut((px - 0.55, 0.55, pz - 0.55), (px, 2.35, pz), radius=0.09)
    steel.add_strut((px + 0.55, 0.55, pz - 0.55), (px, 2.35, pz), radius=0.09)
    steel.add_strut((px - 0.55, 0.55, pz + 0.55), (px, 2.35, pz), radius=0.09)
    steel.add_strut((px + 0.55, 0.55, pz + 0.55), (px, 2.35, pz), radius=0.09)
    # Walking beam & horsehead & counterweight
    steel.add_strut((px - 1.25, 2.05, pz), (px + 1.15, 2.75, pz), radius=0.13)
    steel.add_box(px - 1.15, 1.85, pz, 0.55, 0.75, 0.48, taper_top=0.9)
    steel.add_box(px + 1.18, 2.55, pz, 0.36, 0.95, 0.42, taper_top=0.7)

    export_glb(
        PROPS_DIR / "prop_tech_derrick.glb",
        [("Soil", soil), ("Concrete", concrete), ("ConcreteTrim", trim), ("Steel", steel)],
    )


def build_gold_ore_patch() -> None:
    rng = np.random.default_rng(202605)
    ore_bed = MeshBuilder()
    gold = MeshBuilder()

    # Low, irregular mineral gravel/sand mound hugging the ground (zero floating spikes!)
    ore_bed.add_cone(0.0, 0.0, 0.0, 4.3, 1.6, 0.16, sides=11, jitter_rng=rng, jitter_amt=0.22, cap_top=True)
    for _ in range(5):
        ang = float(rng.uniform(0.0, 2.0 * math.pi))
        dist = float(rng.uniform(1.4, 3.2))
        ore_bed.add_cone(
            math.cos(ang) * dist, 0.0, math.sin(ang) * dist,
            float(rng.uniform(1.3, 2.1)), 0.5, float(rng.uniform(0.09, 0.15)),
            sides=8, jitter_rng=rng, jitter_amt=0.25, cap_top=True,
        )

    # 30 scattered, low-relief faceted golden ore nuggets & veins across the mineral bed
    for i in range(30):
        ang = i * 2.39996 + float(rng.uniform(-0.2, 0.2))  # Golden-angle phyllotaxis scatter!
        dist = math.sqrt((i + 0.5) / 30.0) * 3.85
        ox = math.cos(ang) * dist
        oz = math.sin(ang) * dist
        center_falloff = 1.0 - 0.45 * (dist / 4.0)
        r0 = float(rng.uniform(0.32, 0.68)) * center_falloff
        r1 = r0 * float(rng.uniform(0.25, 0.55))
        h = float(rng.uniform(0.16, 0.46)) * center_falloff
        lean = (float(rng.uniform(-0.12, 0.12)), float(rng.uniform(-0.12, 0.12)))
        gold.add_cone(
            ox, 0.05, oz, r0, r1, h, sides=6,
            phase=float(rng.uniform(0, 6.28)), jitter_rng=rng, jitter_amt=0.28,
            apex_offset_xz=lean, cap_top=True,
        )

    export_glb(PROPS_DIR / "prop_gold_ore_cluster.glb", [("OreBed", ore_bed), ("GoldOre", gold)])


def build_ore_drill() -> None:
    """Iconic RA2 Infinite Rich-Ore Drill Spire ('富矿钻井柱') placed at resourceNode centers."""
    rng = np.random.default_rng(1999)
    ore_bed = MeshBuilder()
    concrete = MeshBuilder()
    steel = MeshBuilder()
    gold = MeshBuilder()

    ore_bed.add_cone(0.0, 0.0, 0.0, 3.6, 1.4, 0.22, sides=10, jitter_rng=rng, jitter_amt=0.18, cap_top=True)
    concrete.add_cone(0.0, 0.12, 0.0, 1.55, 1.25, 0.48, sides=8, cap_top=True)
    # Tripod gantry + central auger shaft
    for i in range(3):
        a = i * (2.0 * math.pi / 3.0) + 0.4
        steel.add_strut((math.cos(a) * 1.25, 0.45, math.sin(a) * 1.25), (0.0, 3.35, 0.0), radius=0.09)
    steel.add_strut((0.0, 0.45, 0.0), (0.0, 3.85, 0.0), radius=0.16)
    steel.add_cone(0.0, 2.75, 0.0, 0.62, 0.45, 0.65, sides=8, cap_top=True)

    # Rich gold ore boulders erupting around drill collar
    for i in range(12):
        a = i * (2.0 * math.pi / 12.0) + float(rng.uniform(-0.15, 0.15))
        d = float(rng.uniform(1.25, 2.65))
        gold.add_cone(
            math.cos(a) * d, 0.08, math.sin(a) * d,
            float(rng.uniform(0.42, 0.75)), 0.18, float(rng.uniform(0.28, 0.68)),
            sides=6, jitter_rng=rng, jitter_amt=0.25, cap_top=True,
        )

    export_glb(
        PROPS_DIR / "prop_ore_drill.glb",
        [("OreBed", ore_bed), ("Concrete", concrete), ("Steel", steel), ("GoldOre", gold)],
    )


def main() -> int:
    build_concrete_wall()
    build_wall_bastion()
    build_tech_derrick()
    build_gold_ore_patch()
    build_ore_drill()

    mat_specs = [
        ("mat_prop_concrete_wall", "#ABA79E", "cliff", 0.78, 0.04, 0.88),
        ("mat_prop_concrete_trim", "#C9C5BA", "cliff", 0.72, 0.05, 0.85),
        ("mat_prop_dark_steel", "#434A52", "cliff", 0.40, 0.68, 0.90),
        ("mat_prop_earth_skirt", "#595243", "dirt", 0.90, 0.0, 0.92),
        ("mat_prop_ore_bed", "#9E7E43", "sand", 0.82, 0.08, 0.86),
        ("mat_prop_gold_ore", "#E8B634", "sand", 0.30, 0.72, 0.78),
    ]
    for mat_id, tint, tex_pfx, rough, metal, ao in mat_specs:
        write_json(
            MATS_DIR / f"{mat_id}.mat.json",
            {
                "schemaVersion": 1,
                "id": mat_id,
                "shaderProfile": "UnitBuilding",
                "workflow": "StandardOrm",
                "textures": {
                    "albedo": {"uri": f"pack://textures/terrain/{tex_pfx}_alb.png", "srgb": True},
                    "normal": {"uri": f"pack://textures/terrain/{tex_pfx}_nrm.png", "srgb": False},
                    "orm": {"uri": f"pack://textures/terrain/{tex_pfx}_orm.png", "srgb": False},
                },
                "pbr": {
                    "albedoTintHex": tint,
                    "normalScale": 1.05,
                    "roughnessRemap": [max(0.12, rough - 0.12), min(0.98, rough + 0.10)],
                    "metallicRemap": [metal, metal],
                    "aoStrength": ao,
                },
            },
        )

    wall_slots = {
        "Soil": "mat_prop_earth_skirt",
        "Concrete": "mat_prop_concrete_wall",
        "ConcreteTrim": "mat_prop_concrete_trim",
        "Steel": "mat_prop_dark_steel",
    }
    model_defs = [
        ("model_prop_concrete_wall", "pack://models/props/prop_concrete_wall.glb", wall_slots),
        ("model_prop_wall_bastion", "pack://models/props/prop_wall_bastion.glb", wall_slots),
        ("model_prop_tech_derrick", "pack://models/props/prop_tech_derrick.glb", wall_slots),
        ("model_prop_gold_ore", "pack://models/props/prop_gold_ore_cluster.glb", {"OreBed": "mat_prop_ore_bed", "GoldOre": "mat_prop_gold_ore"}),
        ("model_prop_ore_drill", "pack://models/props/prop_ore_drill.glb", {"OreBed": "mat_prop_ore_bed", "Concrete": "mat_prop_concrete_wall", "Steel": "mat_prop_dark_steel", "GoldOre": "mat_prop_gold_ore"}),
    ]
    for model_id, mesh_uri, slots in model_defs:
        write_json(
            MODELS_DIR / f"{model_id}.model.json",
            {
                "schemaVersion": 1,
                "id": model_id,
                "category": "Prop",
                "meshUri": mesh_uri,
                "transform": {"uniformScale": 1.0, "yawOffsetDeg": 0.0, "pivotOffset": [0.0, 0.0, 0.0]},
                "rendering": {"castShadows": True, "receiveShadows": True},
                "materialSlots": slots,
            },
        )

    print("Generated 6 detailed 3D RTS environment props (.glb + .model.json + .mat.json).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
