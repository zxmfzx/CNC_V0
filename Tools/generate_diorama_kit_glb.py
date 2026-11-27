#!/usr/bin/env python3
"""
CNC_V0 通用微缩沙盘硬表面套件与饱满绿篱 Blender 5.3 生成脚本。
输出标准米制 UV、带切角与切线（TANGENT）的 .glb 模型及配套 .model.json 至 ContentPacks/00_base/。
运行方式：
  blender.exe --background --python Tools/generate_diorama_kit_glb.py
"""
from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import bmesh
import bpy
from mathutils import Matrix, Vector

# 定位工程根目录及模型输出目录
REPO_ROOT = Path(__file__).resolve().parent.parent
# 基础内容包根目录
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
# 通用硬表面道具 GLB 输出目录
PROPS_GLB_DIR = BASE_PACK / "models" / "props"
# 模型描述 JSON 输出目录
MODELS_JSON_DIR = BASE_PACK / "models"


# 清空当前 Blender 场景中的所有对象与孤立网格数据
def clear_scene() -> None:
    # 选中当前场景全部对象并移除
    bpy.ops.object.select_all(action="SELECT")
    bpy.ops.object.delete(use_global=False)
    # 清理残留网格数据块避免导出串联
    for mesh in list(bpy.data.meshes):
        bpy.data.meshes.remove(mesh)
    # 清理残留材质数据块保证材质槽名称纯净
    for mat in list(bpy.data.materials):
        bpy.data.materials.remove(mat)


# 创建按槽位名称命名的占位材质，供 glTFast 与 CNC MaterialSlots 精确绑定
def get_or_create_slot_material(slot_name: str, rgba: tuple[float, float, float, float]) -> bpy.types.Material:
    # 若已存在同名槽位材质则直接返回
    existing = bpy.data.materials.get(slot_name)
    if existing is not None:
        return existing
    # 创建启用节点的基础材质以便 glTF 导出标准 PBR 槽位
    mat = bpy.data.materials.new(name=slot_name)
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes.get("Principled BSDF")
    if bsdf is not None:
        bsdf.inputs["Base Color"].default_value = rgba
        bsdf.inputs["Roughness"].default_value = 0.78
    return mat


# 为 BMesh 按真实世界米制执行三平面盒式 UV 展开，确保无缝石材与混凝土比例一致
def apply_box_metric_uv(bm: bmesh.types.BMesh, meters_per_tile: float = 4.0) -> None:
    # 确保激活 UV 层存在
    uv_layer = bm.loops.layers.uv.verify()
    # 计算米到 UV 的缩放系数
    inv_scale = 1.0 / max(0.25, meters_per_tile)
    # 更新面法线以决定主投影轴
    bm.faces.ensure_lookup_table()
    for face in bm.faces:
        n = face.normal
        ax = abs(n.x)
        ay = abs(n.y)
        az = abs(n.z)
        # 根据面法线主轴选择无拉伸的正交投影平面
        for loop in face.loops:
            co = loop.vert.co
            if az >= ax and az >= ay:
                u, v = co.x * inv_scale, co.y * inv_scale
            elif ax >= ay and ax >= az:
                u, v = co.y * inv_scale, co.z * inv_scale
            else:
                u, v = co.x * inv_scale, co.z * inv_scale
            loop[uv_layer].uv = (u, v)


# 在 BMesh 中创建一个带材质槽索引的梯形/矩形挤出块
def add_tapered_box(
    bm: bmesh.types.BMesh,
    x_min: float,
    x_max: float,
    y_back: float,
    y_front_top: float,
    y_front_bot: float,
    z_bot: float,
    z_top: float,
    mat_idx: int,
) -> None:
    # 依次构造底面与顶面八个顶点（Blender 中 -Y 对应 Unity +Z 朝外方向）
    v0 = bm.verts.new((x_min, y_front_bot, z_bot))
    v1 = bm.verts.new((x_max, y_front_bot, z_bot))
    v2 = bm.verts.new((x_max, y_back, z_bot))
    v3 = bm.verts.new((x_min, y_back, z_bot))
    v4 = bm.verts.new((x_min, y_front_top, z_top))
    v5 = bm.verts.new((x_max, y_front_top, z_top))
    v6 = bm.verts.new((x_max, y_back, z_top))
    v7 = bm.verts.new((x_min, y_back, z_top))
    # 定义六个闭合外表面绕序
    quads = [
        (v0, v1, v5, v4),
        (v1, v2, v6, v5),
        (v2, v3, v7, v6),
        (v3, v0, v4, v7),
        (v4, v5, v6, v7),
        (v3, v2, v1, v0),
    ]
    # 写入面片并赋予指定材质槽索引
    for verts in quads:
        face = bm.faces.new(verts)
        face.material_index = mat_idx


# 将 BMesh 转为带轻度倒角与规范切线的 Blender 网格对象并导出 GLB
def finalize_and_export_glb(
    name: str,
    bm: bmesh.types.BMesh,
    slot_materials: list[bpy.types.Material],
    out_glb: Path,
    uv_tile_meters: float = 4.0,
    bevel_width: float = 0.05,
    apply_radial_normals: bool = False,
    skip_bevel_x_limit: float | None = None,
) -> None:
    # 合并重合顶点并统一外法线朝向
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-4)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    # 对硬表面模型施加微缩模型感倒角（跳过拼接端面避免多段拼合时出现黑色凹缝）
    if bevel_width > 0.0:
        sharp_edges = []
        for e in bm.edges:
            if len(e.link_faces) != 2 or e.calc_face_angle(0.0) <= 0.45:
                continue
            if skip_bevel_x_limit is not None and abs(e.verts[0].co.x) > skip_bevel_x_limit and abs(e.verts[1].co.x) > skip_bevel_x_limit:
                continue
            sharp_edges.append(e)
        if sharp_edges:
            bmesh.ops.bevel(
                bm,
                geom=sharp_edges,
                offset=bevel_width,
                offset_type="OFFSET",
                segments=1,
                profile=0.5,
                affect="EDGES",
                clamp_overlap=True,
            )
    # 重新统一法线并三角化以保证切线计算 100% 稳定
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    apply_box_metric_uv(bm, meters_per_tile=uv_tile_meters)
    bmesh.ops.triangulate(bm, faces=bm.faces)

    # 写入正式 Blender Mesh 数据块
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()

    # 挂载按顺序排列的材质槽
    for mat in slot_materials:
        mesh.materials.append(mat)

    # 为植被绿篱计算球面平滑法线，赋予柔和微缩团簇光照
    if apply_radial_normals and len(mesh.vertices) > 0:
        # 计算包围盒中心作为径向法线原点
        xs = [v.co.x for v in mesh.vertices]
        ys = [v.co.y for v in mesh.vertices]
        zs = [v.co.z for v in mesh.vertices]
        center = Vector(((min(xs) + max(xs)) * 0.5, (min(ys) + max(ys)) * 0.5, min(zs) + (max(zs) - min(zs)) * 0.35))
        radial_norms = []
        for v in mesh.vertices:
            d = v.co - center
            d.z = max(d.z, 0.15)
            radial_norms.append(d.normalized() if d.length > 1e-4 else Vector((0.0, 0.0, 1.0)))
        for poly in mesh.polygons:
            poly.use_smooth = True
        mesh.normals_split_custom_set_from_vertices(radial_norms)

    # 挂载到场景对象并仅选中它执行 GLB 导出
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj

    # 确保导出目录存在并输出包含 TANGENT 的标准 GLB 文件
    out_glb.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=str(out_glb),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_normals=True,
        export_tangents=True,
        export_materials="EXPORT",
    )
    print(f"[CNC-KIT] Exported {out_glb.name} (verts={len(mesh.vertices)}, tris={len(mesh.polygons)})")


# 写出与 GLB 配套且符合 model.schema.json 的模型元数据文件
def write_model_json(model_id: str, glb_filename: str, material_slots: dict[str, str]) -> None:
    # 组装模型规范字典
    doc = {
        "schemaVersion": 1,
        "id": model_id,
        "category": "Prop",
        "meshUri": f"pack://models/props/{glb_filename}",
        "transform": {
            "uniformScale": 1.0,
            "yawOffsetDeg": 0.0,
            "pivotOffset": [0.0, 0.0, 0.0],
        },
        "rendering": {
            "castShadows": True,
            "receiveShadows": True,
        },
        "materialSlots": material_slots,
    }
    # 写入格式化 JSON 文件
    MODELS_JSON_DIR.mkdir(parents=True, exist_ok=True)
    out_path = MODELS_JSON_DIR / f"{model_id}.model.json"
    out_path.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


# 生成 1：标准 8m 宽斜坡砌石护岸直段（带凸出混凝土压顶石与防冲扶壁）
def build_seawall_straight() -> None:
    clear_scene()
    # 创建石墙与压顶石双材质槽
    mat_stone = get_or_create_slot_material("SeawallStone", (0.55, 0.52, 0.46, 1.0))
    mat_coping = get_or_create_slot_material("CopingConcrete", (0.78, 0.75, 0.68, 1.0))
    bm = bmesh.new()

    # 主体斜坡石砌护岸墙（Y_back=+1.8 向岛内咬合，大面积呈现粗粝暖石块体）
    add_tapered_box(bm, -4.0, 4.0, y_back=1.8, y_front_top=-0.05, y_front_bot=-1.35, z_bot=-5.2, z_top=0.05, mat_idx=0)
    # 顶部厚实浅米白混凝土压顶缘石（微微挑出石墙形成清晰顶缘高光与檐下投影）
    add_tapered_box(bm, -4.0, 4.0, y_back=1.55, y_front_top=-0.24, y_front_bot=-0.20, z_bot=0.02, z_top=0.34, mat_idx=1)
    # 仅在 8m 模数正中保留一处微凸同材质石砌扶壁，去掉密集竖条纹混凝土观感
    add_tapered_box(bm, -0.42, 0.42, y_back=0.55, y_front_top=-0.16, y_front_bot=-1.45, z_bot=-5.0, z_top=0.04, mat_idx=0)

    finalize_and_export_glb(
        "prop_diorama_seawall_straight",
        bm,
        [mat_stone, mat_coping],
        PROPS_GLB_DIR / "prop_diorama_seawall_straight.glb",
        uv_tile_meters=4.5,
        bevel_width=0.05,
        skip_bevel_x_limit=3.95,
    )
    write_model_json(
        "model_prop_diorama_seawall_straight",
        "prop_diorama_seawall_straight.glb",
        {
            "SeawallStone": "mat_diorama_seawall_stone",
            "CopingConcrete": "mat_diorama_concrete_pad",
        },
    )


# 生成 2：对称切角护岸转角垛口（局部 -Y 指向外角对角线，避免左右手镜像错位）
def build_seawall_corner() -> None:
    clear_scene()
    mat_stone = get_or_create_slot_material("SeawallStone", (0.55, 0.52, 0.46, 1.0))
    mat_coping = get_or_create_slot_material("CopingConcrete", (0.78, 0.75, 0.68, 1.0))
    bm = bmesh.new()

    # 构建八边形切角棱堡式转角石墩（覆盖圆角岛屿转角空隙）
    def add_octa_prism(radius_top: float, radius_bot: float, z_bot: float, z_top: float, mat_idx: int) -> None:
        # 使用八边形近似切角石堡，左右完全对称
        sides = 8
        top_verts = []
        bot_verts = []
        for i in range(sides):
            ang = (i + 0.5) * (2.0 * math.pi / sides)
            cx = math.cos(ang)
            cy = math.sin(ang)
            bot_verts.append(bm.verts.new((cx * radius_bot, cy * radius_bot, z_bot)))
            top_verts.append(bm.verts.new((cx * radius_top, cy * radius_top, z_top)))
        # 逐侧面连接形成放坡石墩
        for i in range(sides):
            j = (i + 1) % sides
            f = bm.faces.new((bot_verts[i], bot_verts[j], top_verts[j], top_verts[i]))
            f.material_index = mat_idx
        # 封顶与封底
        ft = bm.faces.new(top_verts)
        ft.material_index = mat_idx
        fb = bm.faces.new(list(reversed(bot_verts)))
        fb.material_index = mat_idx

    # 适度加宽转角石堡并严格对齐直段顶面与放坡斜率，彻底封堵转角交界凹槽
    add_octa_prism(radius_top=3.48, radius_bot=4.68, z_bot=-5.2, z_top=0.05, mat_idx=0)
    # 顶部齐平浅色混凝土压顶盖板（略微咬合两侧直段压顶消除黑缝）
    add_octa_prism(radius_top=3.66, radius_bot=3.64, z_bot=0.02, z_top=0.34, mat_idx=1)

    finalize_and_export_glb(
        "prop_diorama_seawall_corner",
        bm,
        [mat_stone, mat_coping],
        PROPS_GLB_DIR / "prop_diorama_seawall_corner.glb",
        uv_tile_meters=4.5,
        bevel_width=0.06,
    )
    write_model_json(
        "model_prop_diorama_seawall_corner",
        "prop_diorama_seawall_corner.glb",
        {
            "SeawallStone": "mat_diorama_seawall_stone",
            "CopingConcrete": "mat_diorama_concrete_pad",
        },
    )


# 生成 3：标准 20m 宽 × 16m 长跨海钢混桥梁段（柏油行车道 + 两侧混凝土人行道与护栏 + 水下桥墩）
def build_bridge_deck() -> None:
    clear_scene()
    mat_asphalt = get_or_create_slot_material("BridgeAsphalt", (0.28, 0.28, 0.29, 1.0))
    mat_concrete = get_or_create_slot_material("CopingConcrete", (0.76, 0.73, 0.66, 1.0))
    mat_stone = get_or_create_slot_material("SeawallStone", (0.52, 0.49, 0.44, 1.0))
    bm = bmesh.new()

    # 中央 14.4m 宽柏油行车道面板（桥面标高 Z=+0.08 防止与底层地形 Z 冲突）
    add_tapered_box(bm, -7.2, 7.2, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=-0.55, z_top=0.08, mat_idx=0)
    # 在车道正中增设分段浅灰混凝土中央分隔隔离带，显著提升俯视双车道层次与微缩工程感
    for my in (-5.6, 0.0, 5.6):
        add_tapered_box(bm, -0.34, 0.34, y_back=my + 1.85, y_front_top=my - 1.85, y_front_bot=my - 1.85, z_bot=0.05, z_top=0.22, mat_idx=1)
    # 桥体下方主承重混凝土箱梁（包裹桥底）
    add_tapered_box(bm, -9.6, 9.6, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=-1.35, z_top=-0.45, mat_idx=1)
    # 两侧加宽抬高浅色混凝土人行道沿与防撞护栏墙，与中灰沥青路面形成清晰明暗对比
    for side in (-1.0, 1.0):
        x0 = side * 7.2 if side > 0 else -10.0
        x1 = 10.0 if side > 0 else side * 7.2
        # 人行道石阶路缘
        add_tapered_box(bm, x0, x1, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=-0.45, z_top=0.34, mat_idx=1)
        # 外缘矮护栏胸墙
        gx0 = 9.25 if side > 0 else -10.0
        gx1 = 10.0 if side > 0 else -9.25
        add_tapered_box(bm, gx0, gx1, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=0.30, z_top=0.88, mat_idx=1)
        # 护栏柱墩（每 4m 一个，强化俯视纵深节律）
        for py in (-6.0, -2.0, 2.0, 6.0):
            add_tapered_box(bm, gx0 - 0.08, gx1 + 0.08, y_back=py + 0.42, y_front_top=py - 0.42, y_front_bot=py - 0.42, z_bot=0.28, z_top=1.08, mat_idx=1)
        # 水下石砌桥墩（向下扎入海底）
        px0 = 6.2 if side > 0 else -9.8
        px1 = 9.8 if side > 0 else -6.2
        add_tapered_box(bm, px0, px1, y_back=2.1, y_front_top=-2.1, y_front_bot=-2.45, z_bot=-5.6, z_top=-1.25, mat_idx=2)

    finalize_and_export_glb(
        "prop_diorama_bridge_deck",
        bm,
        [mat_asphalt, mat_concrete, mat_stone],
        PROPS_GLB_DIR / "prop_diorama_bridge_deck.glb",
        uv_tile_meters=6.0,
        bevel_width=0.05,
    )
    write_model_json(
        "model_prop_diorama_bridge_deck",
        "prop_diorama_bridge_deck.glb",
        {
            "BridgeAsphalt": "mat_diorama_bridge_asphalt",
            "CopingConcrete": "mat_diorama_concrete_pad",
            "SeawallStone": "mat_diorama_seawall_stone",
        },
    )


# 生成 4：归一化 1m × 1m 建筑通用斜边混凝土地基垫板（供所有建筑按占格缩放贴地铺设）
def build_building_pad() -> None:
    clear_scene()
    mat_pad = get_or_create_slot_material("FoundationConcrete", (0.74, 0.71, 0.65, 1.0))
    mat_curb = get_or_create_slot_material("PlazaBrickTrim", (0.64, 0.56, 0.48, 1.0))
    bm = bmesh.new()

    # 下沉式斜坡基座裙边（防止微小起伏地形导致建筑四角悬空）
    add_tapered_box(bm, -0.50, 0.50, y_back=0.50, y_front_top=-0.50, y_front_bot=-0.52, z_bot=-0.55, z_top=0.06, mat_idx=0)
    # 中心微微抬起的砖石/硬质作业台面（与外缘混凝土路缘形成双层色阶）
    add_tapered_box(bm, -0.44, 0.44, y_back=0.44, y_front_top=-0.44, y_front_bot=-0.44, z_bot=0.05, z_top=0.09, mat_idx=1)

    finalize_and_export_glb(
        "prop_diorama_building_pad",
        bm,
        [mat_pad, mat_curb],
        PROPS_GLB_DIR / "prop_diorama_building_pad.glb",
        uv_tile_meters=0.28,
        bevel_width=0.015,
    )
    write_model_json(
        "model_prop_diorama_building_pad",
        "prop_diorama_building_pad.glb",
        {
            "FoundationConcrete": "mat_diorama_concrete_pad",
            "PlazaBrickTrim": "mat_diorama_brick_plaza",
        },
    )


# 生成 5：饱满体积感微缩修剪灌木/绿篱团簇（球面法线包裹，彻底消除薄纸片感）
def build_hedge_cluster() -> None:
    clear_scene()
    mat_foliage = get_or_create_slot_material("HedgeFoliage", (0.32, 0.52, 0.22, 1.0))
    bm = bmesh.new()

    # 用五团有机重叠的圆润灌木球体拼出厚实的微缩公园灌木丛
    lobes = [
        (0.0, 0.0, 0.68, 1.15, 0.92, 0.82),
        (-0.85, 0.18, 0.55, 0.82, 0.76, 0.66),
        (0.88, -0.14, 0.58, 0.84, 0.74, 0.68),
        (-0.35, -0.42, 0.48, 0.68, 0.64, 0.56),
        (0.42, 0.38, 0.52, 0.72, 0.68, 0.60),
    ]
    for lx, ly, lz, sx, sy, sz in lobes:
        ret = bmesh.ops.create_icosphere(bm, subdivisions=2, radius=1.0)
        verts = ret["verts"]
        for v in verts:
            # 施加轻量低频有机起伏避免完美几何球体感
            wobble = 1.0 + 0.11 * math.sin(v.co.x * 4.3 + lx * 2.1) * math.cos(v.co.y * 3.9 + ly * 1.7)
            v.co.x = v.co.x * sx * wobble + lx
            v.co.y = v.co.y * sy * wobble + ly
            v.co.z = max(0.0, v.co.z * sz * wobble + lz)
    for f in bm.faces:
        f.material_index = 0

    finalize_and_export_glb(
        "prop_diorama_hedge_cluster",
        bm,
        [mat_foliage],
        PROPS_GLB_DIR / "prop_diorama_hedge_cluster.glb",
        uv_tile_meters=1.8,
        bevel_width=0.0,
        apply_radial_normals=True,
    )
    write_model_json(
        "model_prop_diorama_hedge_cluster",
        "prop_diorama_hedge_cluster.glb",
        {
            "HedgeFoliage": "mat_nature_bush_forest_sprigs",
        },
    )


# 主流程：依次导出全部五件通用微缩沙盘硬表面与饱满绿篱资产
def main() -> None:
    build_seawall_straight()
    build_seawall_corner()
    build_bridge_deck()
    build_building_pad()
    build_hedge_cluster()
    print("[CNC-KIT] All 5 modular diorama .glb assets and .model.json files generated.")


if __name__ == "__main__":
    main()
