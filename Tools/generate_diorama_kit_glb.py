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
    skip_corner_end_caps: bool = False,
) -> None:
    # 合并重合顶点并统一外法线朝向
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-4)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    # 对硬表面模型施加微缩模型感倒角（跳过拼接端面避免多段拼合时出现黑色凹缝）
    if bevel_width > 0.0:
        sharp_edges = []
        for e in bm.edges:
            if len(e.link_faces) != 2 or e.calc_face_angle(0.0) <= 0.42:
                continue
            if skip_bevel_x_limit is not None and abs(e.verts[0].co.x) > skip_bevel_x_limit and abs(e.verts[1].co.x) > skip_bevel_x_limit:
                continue
            # 跳过一体式切角转角两侧与直段护岸平齐对接的端面棱边，保证拼接处零接缝
            if skip_corner_end_caps:
                # 检验两端点是否同处于左翼端面（du=0）或右翼端面（dv=0）
                on_left_cap = abs(e.verts[0].co.x - e.verts[0].co.y) < 0.03 and abs(e.verts[1].co.x - e.verts[1].co.y) < 0.03
                # 校验右翼对接端面共线条件
                on_right_cap = abs(e.verts[0].co.x + e.verts[0].co.y) < 0.03 and abs(e.verts[1].co.x + e.verts[1].co.y) < 0.03
                # 若属于左右端面拼接边则跳过倒角保持绝对平齐
                if on_left_cap or on_right_cap:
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

    # 主体斜坡石砌护岸墙（Y_back=+1.8 向岛内咬合，大面积呈现平整连续的粗粝暖石坡面）
    add_tapered_box(bm, -4.0, 4.0, y_back=1.8, y_front_top=-0.05, y_front_bot=-1.35, z_bot=-5.2, z_top=0.05, mat_idx=0)
    # 顶部两段式 4m 浅米白混凝土压顶石（中缝留 0.05m 真实伸缩缝，两端平齐对接零黑缝）
    add_tapered_box(bm, -4.0, -0.025, y_back=1.55, y_front_top=-0.24, y_front_bot=-0.20, z_bot=0.02, z_top=0.34, mat_idx=1)
    add_tapered_box(bm, 0.025, 4.0, y_back=1.55, y_front_top=-0.24, y_front_bot=-0.20, z_bot=0.02, z_top=0.34, mat_idx=1)
    # 外缘微挑矮胸墙压顶沿（形成清晰阳光顶面高光与微缩建筑秩序感）
    add_tapered_box(bm, -4.0, -0.025, y_back=0.45, y_front_top=-0.24, y_front_bot=-0.24, z_bot=0.32, z_top=0.48, mat_idx=1)
    add_tapered_box(bm, 0.025, 4.0, y_back=0.45, y_front_top=-0.24, y_front_bot=-0.24, z_bot=0.32, z_top=0.48, mat_idx=1)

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


# 生成 2：与两侧 90 度直段护岸外坡面严丝合缝共面咬合的一体式 45 度切角护岸转角模块
def build_seawall_corner() -> None:
    clear_scene()
    mat_stone = get_or_create_slot_material("SeawallStone", (0.55, 0.52, 0.46, 1.0))
    mat_coping = get_or_create_slot_material("CopingConcrete", (0.78, 0.75, 0.68, 1.0))
    bm = bmesh.new()

    # 将岛角局部平面坐标 (du, dv) 映射到以对角线向外为 -Y 的对称 Blender 空间
    inv_sqrt2 = 1.0 / math.sqrt(2.0)

    # 定义拐角局部坐标到 Blender 顶点的正交变换函数
    def to_corner_co(du: float, dv: float, z: float) -> tuple[float, float, float]:
        # 保证左右两翼关于 X=0 完全镜像对称并使 -Y 指向外海角平分线
        return ((du - dv) * inv_sqrt2, -(du + dv) * inv_sqrt2, z)

    # 构建与直段护岸断面 100% 共面对接的 L 型 45 度斜切闭合石墙/压顶环带
    def add_mitered_corner_ring(
        d_out_top: float,
        d_out_bot: float,
        d_diag_top: float,
        d_in: float,
        d_diag_in: float,
        z_bot: float,
        z_top: float,
        mat_idx: int,
    ) -> None:
        # 计算底部相对于顶部的放坡外扩水平距离，使三面外墙斜率完全一致
        batter = d_out_bot - d_out_top
        # 组装指定标高与外扩量下的 8 顶点闭合截面环（4 外缘点 + 4 内缘点）
        def make_ring_verts(d_out: float, d_diag: float, z: float) -> list[bmesh.types.BMVert]:
            # 计算外侧 45 度切角肩部交点坐标
            shoulder_out = math.sqrt(2.0) * d_diag - d_out
            # 计算内侧 45 度切角内缘交点坐标以维持恒定压顶石宽度
            shoulder_in = math.sqrt(2.0) * d_diag_in - d_in
            # 按顺时针外缘接逆时针内缘排列闭合八边形截面点
            pts_2d = [
                (0.0, d_out),
                (shoulder_out, d_out),
                (d_out, shoulder_out),
                (d_out, 0.0),
                (d_in, 0.0),
                (d_in, shoulder_in),
                (shoulder_in, d_in),
                (0.0, d_in),
            ]
            # 生成当前标高层的 BMesh 顶点列表
            return [bm.verts.new(to_corner_co(u, v, z)) for (u, v) in pts_2d]

        # 分别创建底层与顶层各 8 个对应顶点
        bot_v = make_ring_verts(d_out_bot, d_diag_top + batter, z_bot)
        # 创建顶层截面环顶点
        top_v = make_ring_verts(d_out_top, d_diag_top, z_top)
        # 依次缝合 8 个侧面（含三面放坡外墙、两处对接端面与三面内壁）
        n_ring = len(bot_v)
        for idx in range(n_ring):
            # 取环上相邻下一顶点索引完成闭合四边形缝合
            nxt = (idx + 1) % n_ring
            side_face = bm.faces.new((bot_v[idx], bot_v[nxt], top_v[nxt], top_v[idx]))
            side_face.material_index = mat_idx
        # 用三组连续四边形封盖顶面与底面，避免凹多边形三角化跨越内角产生破面
        for q in ((0, 1, 6, 7), (1, 2, 5, 6), (2, 3, 4, 5)):
            # 创建顶面对应分段四边形
            ft = bm.faces.new((top_v[q[0]], top_v[q[1]], top_v[q[2]], top_v[q[3]]))
            ft.material_index = mat_idx
            # 创建底面反向绕序分段四边形
            fb = bm.faces.new((bot_v[q[3]], bot_v[q[2]], bot_v[q[1]], bot_v[q[0]]))
            fb.material_index = mat_idx

    # 主体切角石砌护岸（断面 4.35/5.65/2.50 与 4m 退让直段护岸毫米级完全共面，彻底消除 V 字黑坑）
    add_mitered_corner_ring(
        d_out_top=4.35,
        d_out_bot=5.65,
        d_diag_top=4.68,
        d_in=2.50,
        d_diag_in=2.40,
        z_bot=-5.2,
        z_top=0.05,
        mat_idx=0,
    )
    # 顶部浅色混凝土压顶缘石（内切线向岛内收至 2.35 完全盖住岛屿圆角坡口，彻底封堵转角月牙沙缝）
    add_mitered_corner_ring(
        d_out_top=4.54,
        d_out_bot=4.50,
        d_diag_top=4.87,
        d_in=2.75,
        d_diag_in=2.35,
        z_bot=0.02,
        z_top=0.34,
        mat_idx=1,
    )
    # 外缘连续转角矮胸墙沿，与直段护岸外沿 0.48m 压顶精确共面平接
    add_mitered_corner_ring(
        d_out_top=4.54,
        d_out_bot=4.54,
        d_diag_top=4.87,
        d_in=3.85,
        d_diag_in=4.18,
        z_bot=0.32,
        z_top=0.48,
        mat_idx=1,
    )

    finalize_and_export_glb(
        "prop_diorama_seawall_corner",
        bm,
        [mat_stone, mat_coping],
        PROPS_GLB_DIR / "prop_diorama_seawall_corner.glb",
        uv_tile_meters=4.5,
        bevel_width=0.05,
        skip_corner_end_caps=True,
    )
    write_model_json(
        "model_prop_diorama_seawall_corner",
        "prop_diorama_seawall_corner.glb",
        {
            "SeawallStone": "mat_diorama_seawall_stone",
            "CopingConcrete": "mat_diorama_concrete_pad",
        },
    )


# 生成 3：标准 20m 宽 × 16m 长跨海钢混桥梁段（深炭黑柏油双黄白标线车道 + 暖白人行道与护栏 + 水下桥墩）
def build_bridge_deck() -> None:
    clear_scene()
    mat_asphalt = get_or_create_slot_material("BridgeAsphalt", (0.18, 0.19, 0.21, 1.0))
    mat_concrete = get_or_create_slot_material("CopingConcrete", (0.86, 0.83, 0.76, 1.0))
    mat_stone = get_or_create_slot_material("SeawallStone", (0.58, 0.55, 0.49, 1.0))
    mat_yellow = get_or_create_slot_material("RoadMarkYellow", (0.95, 0.76, 0.24, 1.0))
    mat_white = get_or_create_slot_material("RoadMarkWhite", (0.94, 0.93, 0.90, 1.0))
    bm = bmesh.new()

    # 中央 14.4m 宽深色柏油行车道面板（桥面标高 Z=+0.08 防止与底层地形 Z 冲突）
    add_tapered_box(bm, -7.2, 7.2, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=-0.55, z_top=0.08, mat_idx=0)
    # 双黄中心实线（清晰微缩公路视觉语言，替代突兀灰水泥块）
    add_tapered_box(bm, -0.34, -0.14, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=0.072, z_top=0.105, mat_idx=3)
    add_tapered_box(bm, 0.14, 0.34, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=0.072, z_top=0.105, mat_idx=3)
    # 双向白色虚线车道分隔线与外侧路肩白边线
    for side in (-1.0, 1.0):
        # 白色虚线（每 16m 两段）
        for dy in (-4.0, 4.0):
            add_tapered_box(bm, side * 3.65 - 0.11, side * 3.65 + 0.11, y_back=dy + 2.0, y_front_top=dy - 2.0, y_front_bot=dy - 2.0, z_bot=0.072, z_top=0.105, mat_idx=4)
        # 白色外侧路肩连续标线
        add_tapered_box(bm, side * 6.72 - 0.10, side * 6.72 + 0.10, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=0.072, z_top=0.105, mat_idx=4)

    # 桥体下方主承重混凝土箱梁（包裹桥底）
    add_tapered_box(bm, -9.6, 9.6, y_back=8.0, y_front_top=-8.0, y_front_bot=-8.0, z_bot=-1.35, z_top=-0.45, mat_idx=1)
    # 两侧加宽抬高暖白混凝土人行道沿与防撞护栏墙，与深黑沥青路面形成高对比明暗层次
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
        [mat_asphalt, mat_concrete, mat_stone, mat_yellow, mat_white],
        PROPS_GLB_DIR / "prop_diorama_bridge_deck.glb",
        uv_tile_meters=6.0,
        bevel_width=0.04,
    )
    write_model_json(
        "model_prop_diorama_bridge_deck",
        "prop_diorama_bridge_deck.glb",
        {
            "BridgeAsphalt": "mat_diorama_bridge_asphalt",
            "CopingConcrete": "mat_diorama_concrete_pad",
            "SeawallStone": "mat_diorama_seawall_stone",
            "RoadMarkYellow": "mat_diorama_road_yellow",
            "RoadMarkWhite": "mat_diorama_road_white",
        },
    )


# 生成 3D：标准 20m × 16m 被炸断跨海桥梁残骸段（保留水下石墩与两端断裂碎梁，中间完全敞开露出水面）
def build_bridge_destroyed() -> None:
    clear_scene()
    mat_asphalt = get_or_create_slot_material("BridgeAsphalt", (0.16, 0.17, 0.19, 1.0))
    mat_concrete = get_or_create_slot_material("CopingConcrete", (0.72, 0.69, 0.64, 1.0))
    mat_stone = get_or_create_slot_material("SeawallStone", (0.50, 0.47, 0.43, 1.0))
    bm = bmesh.new()

    # 保留两端 2.6m 倾斜坍塌的断桥残端与两侧断护栏，中央 10.8m 完全断裂塌入水中
    for end_sign in (-1.0, 1.0):
        y_outer = end_sign * 8.0
        y_inner = end_sign * 5.2
        y_lo = min(y_outer, y_inner)
        y_hi = max(y_outer, y_inner)
        # 断裂主梁与破损路面残端
        add_tapered_box(bm, -7.2, 7.2, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=-0.75, z_top=-0.06, mat_idx=0)
        add_tapered_box(bm, -9.6, 9.6, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=-1.45, z_top=-0.55, mat_idx=1)
        # 两侧断裂人行道与护栏残桩
        for side in (-1.0, 1.0):
            x0 = side * 7.2 if side > 0 else -10.0
            x1 = 10.0 if side > 0 else side * 7.2
            add_tapered_box(bm, x0, x1, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=-0.50, z_top=0.22, mat_idx=1)
            gx0 = 9.25 if side > 0 else -10.0
            gx1 = 10.0 if side > 0 else -9.25
            add_tapered_box(bm, gx0, gx1, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=0.18, z_top=0.68, mat_idx=1)
        # 几块跌落至断口边缘的混凝土碎块
        for rx in (-4.8, -1.2, 2.4, 5.2):
            add_tapered_box(bm, rx - 0.9, rx + 0.9, y_back=end_sign * 5.3 + 0.7, y_front_top=end_sign * 5.3 - 0.7, y_front_bot=end_sign * 5.3 - 0.9, z_bot=-1.35, z_top=-0.25, mat_idx=1)

    # 水下石砌桥墩保留直立于水中，清晰指示桥梁可修复位置
    for side in (-1.0, 1.0):
        px0 = 6.2 if side > 0 else -9.8
        px1 = 9.8 if side > 0 else -6.2
        add_tapered_box(bm, px0, px1, y_back=2.1, y_front_top=-2.1, y_front_bot=-2.45, z_bot=-5.6, z_top=-1.25, mat_idx=2)

    finalize_and_export_glb(
        "prop_diorama_bridge_destroyed",
        bm,
        [mat_asphalt, mat_concrete, mat_stone],
        PROPS_GLB_DIR / "prop_diorama_bridge_destroyed.glb",
        uv_tile_meters=5.0,
        bevel_width=0.03,
    )
    write_model_json(
        "model_prop_diorama_bridge_destroyed",
        "prop_diorama_bridge_destroyed.glb",
        {
            "BridgeAsphalt": "mat_diorama_bridge_asphalt",
            "CopingConcrete": "mat_diorama_concrete_pad",
            "SeawallStone": "mat_diorama_seawall_stone",
        },
    )


# 生成 3B：标准 20m × 20m 跨海桥梁 T 字交汇路口（-X/+X 主干贯通，-Y 支路全敞开，含连贯双黄引线、白边线与路口停止线）
def build_bridge_t_junction() -> None:
    clear_scene()
    # 创建柏油路面、混凝土路缘护栏、石砌桥墩、黄线与白线五材质槽
    mat_asphalt = get_or_create_slot_material("BridgeAsphalt", (0.18, 0.19, 0.21, 1.0))
    mat_concrete = get_or_create_slot_material("CopingConcrete", (0.86, 0.83, 0.76, 1.0))
    mat_stone = get_or_create_slot_material("SeawallStone", (0.58, 0.55, 0.49, 1.0))
    mat_yellow = get_or_create_slot_material("RoadMarkYellow", (0.95, 0.76, 0.24, 1.0))
    mat_white = get_or_create_slot_material("RoadMarkWhite", (0.94, 0.93, 0.90, 1.0))
    bm = bmesh.new()

    # 铺设全幅贯通的柏油 T 字路口面板（横贯 -10..+10 且向 -Y 支路全敞开，无阻挡隔离带）
    add_tapered_box(bm, -10.0, 10.0, y_back=7.2, y_front_top=-7.2, y_front_bot=-7.2, z_bot=-0.55, z_top=0.08, mat_idx=0)
    # 向 -Y 支路方向延伸柏油行车道至路口前沿，严密衔接支桥柏油面板
    add_tapered_box(bm, -7.2, 7.2, y_back=-7.2, y_front_top=-10.0, y_front_bot=-10.0, z_bot=-0.55, z_top=0.08, mat_idx=0)

    # +Y 封闭侧连续白边线
    add_tapered_box(bm, -10.0, 10.0, y_back=6.82, y_front_top=6.62, y_front_bot=6.62, z_bot=0.072, z_top=0.105, mat_idx=4)
    # -X / +X 两侧入口短白边线、双黄中线引线与白色路口停止线
    for sx in (-1.0, 1.0):
        x_lo = 7.4 if sx > 0 else -10.0
        x_hi = 10.0 if sx > 0 else -7.4
        add_tapered_box(bm, x_lo, x_hi, y_back=-6.62, y_front_top=-6.82, y_front_bot=-6.82, z_bot=0.072, z_top=0.105, mat_idx=4)
        add_tapered_box(bm, x_lo, x_hi, y_back=-0.14, y_front_top=-0.34, y_front_bot=-0.34, z_bot=0.072, z_top=0.105, mat_idx=3)
        add_tapered_box(bm, x_lo, x_hi, y_back=0.34, y_front_top=0.14, y_front_bot=0.14, z_bot=0.072, z_top=0.105, mat_idx=3)
        # 白色路口停车标线
        sb_x = sx * 7.25
        add_tapered_box(bm, sb_x - 0.22, sb_x + 0.22, y_back=6.40, y_front_top=-6.40, y_front_bot=-6.40, z_bot=0.072, z_top=0.105, mat_idx=4)
    # -Y 支路双黄中线引线、两侧短白边线与白色路口停止线
    add_tapered_box(bm, -0.34, -0.14, y_back=-7.4, y_front_top=-10.0, y_front_bot=-10.0, z_bot=0.072, z_top=0.105, mat_idx=3)
    add_tapered_box(bm, 0.14, 0.34, y_back=-7.4, y_front_top=-10.0, y_front_bot=-10.0, z_bot=0.072, z_top=0.105, mat_idx=3)
    for sx in (-1.0, 1.0):
        add_tapered_box(bm, sx * 6.72 - 0.10, sx * 6.72 + 0.10, y_back=-7.2, y_front_top=-10.0, y_front_bot=-10.0, z_bot=0.072, z_top=0.105, mat_idx=4)
    add_tapered_box(bm, -6.40, 6.40, y_back=-7.03, y_front_top=-7.47, y_front_bot=-7.47, z_bot=0.072, z_top=0.105, mat_idx=4)

    # 路口下方承重混凝土箱梁基座（支撑 T 字交汇整体跨度）
    add_tapered_box(bm, -9.6, 9.6, y_back=9.6, y_front_top=-9.6, y_front_bot=-9.6, z_bot=-1.35, z_top=-0.45, mat_idx=1)
    # 封闭背侧（+Y）连续浅灰混凝土人行道沿
    add_tapered_box(bm, -10.0, 10.0, y_back=10.0, y_front_top=7.2, y_front_bot=7.2, z_bot=-0.45, z_top=0.34, mat_idx=1)
    # 封闭背侧（+Y）连续防撞护栏胸墙
    add_tapered_box(bm, -10.0, 10.0, y_back=10.0, y_front_top=9.25, y_front_bot=9.25, z_bot=0.30, z_top=0.88, mat_idx=1)
    # 在封闭背侧护栏等距布置柱墩与相邻直桥保持一致节律
    for px in (-8.0, -4.0, 0.0, 4.0, 8.0):
        add_tapered_box(bm, px - 0.42, px + 0.42, y_back=10.08, y_front_top=9.17, y_front_bot=9.17, z_bot=0.28, z_top=1.08, mat_idx=1)
    # 在 -Y 支路左右两个内转角布置 L 型人行道转角与收口短护栏，让主桥与支桥护栏平齐拐弯不挡车道
    for sx in (-1.0, 1.0):
        # 计算左右转角人行道块横坐标区间
        cx0 = 7.2 if sx > 0 else -10.0
        cx1 = 10.0 if sx > 0 else -7.2
        # 转角抬高人行道基台
        add_tapered_box(bm, cx0, cx1, y_back=-7.2, y_front_top=-10.0, y_front_bot=-10.0, z_bot=-0.45, z_top=0.34, mat_idx=1)
        # 计算角部护栏收口柱墩横坐标区间（主桥与支桥外护栏精确汇交于角点，不遮挡人行道转角）
        gx0 = 9.25 if sx > 0 else -10.0
        gx1 = 10.0 if sx > 0 else -9.25
        # 转角收口立柱墩精准衔接两条正交外护栏并保持人行道拐弯畅通
        add_tapered_box(bm, gx0 - 0.08, gx1 + 0.08, y_back=-9.17, y_front_top=-10.08, y_front_bot=-10.08, z_bot=0.28, z_top=1.08, mat_idx=1)
    # 在路口四角水下布置四座厚实石砌承重桥墩直抵海底
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            # 计算单个角墩的水平边界坐标
            px0 = 6.2 if sx > 0 else -9.8
            px1 = 9.8 if sx > 0 else -6.2
            py0 = 6.2 if sy > 0 else -9.8
            py1 = 9.8 if sy > 0 else -6.2
            # 挤出略微放坡的水下石砌角墩
            add_tapered_box(bm, px0, px1, y_back=py1, y_front_top=py0, y_front_bot=py0, z_bot=-5.6, z_top=-1.25, mat_idx=2)

    finalize_and_export_glb(
        "prop_diorama_bridge_t_junction",
        bm,
        [mat_asphalt, mat_concrete, mat_stone, mat_yellow, mat_white],
        PROPS_GLB_DIR / "prop_diorama_bridge_t_junction.glb",
        uv_tile_meters=6.0,
        bevel_width=0.04,
    )
    write_model_json(
        "model_prop_diorama_bridge_t_junction",
        "prop_diorama_bridge_t_junction.glb",
        {
            "BridgeAsphalt": "mat_diorama_bridge_asphalt",
            "CopingConcrete": "mat_diorama_concrete_pad",
            "SeawallStone": "mat_diorama_seawall_stone",
            "RoadMarkYellow": "mat_diorama_road_yellow",
            "RoadMarkWhite": "mat_diorama_road_white",
        },
    )


# 生成 3C：标准 20m × 20m 跨海桥梁四向全敞开十字路口（含四向双黄引线、白边线与白色停止线）
def build_bridge_cross() -> None:
    clear_scene()
    # 创建柏油、混凝土、石砌桥墩、黄线与白线五材质槽
    mat_asphalt = get_or_create_slot_material("BridgeAsphalt", (0.18, 0.19, 0.21, 1.0))
    mat_concrete = get_or_create_slot_material("CopingConcrete", (0.86, 0.83, 0.76, 1.0))
    mat_stone = get_or_create_slot_material("SeawallStone", (0.58, 0.55, 0.49, 1.0))
    mat_yellow = get_or_create_slot_material("RoadMarkYellow", (0.95, 0.76, 0.24, 1.0))
    mat_white = get_or_create_slot_material("RoadMarkWhite", (0.94, 0.93, 0.90, 1.0))
    bm = bmesh.new()

    # 横向与纵向十字贯通柏油路口面板（四向无任何护栏或中央隔离带阻拦）
    add_tapered_box(bm, -10.0, 10.0, y_back=7.2, y_front_top=-7.2, y_front_bot=-7.2, z_bot=-0.55, z_top=0.08, mat_idx=0)
    add_tapered_box(bm, -7.2, 7.2, y_back=10.0, y_front_top=-10.0, y_front_bot=-10.0, z_bot=-0.55, z_top=0.08, mat_idx=0)

    # 四向入口双黄引线、路肩白边线与白色路口停止线
    for s in (-1.0, 1.0):
        # X 方向两侧入口
        x_lo = 7.4 if s > 0 else -10.0
        x_hi = 10.0 if s > 0 else -7.4
        add_tapered_box(bm, x_lo, x_hi, y_back=-0.14, y_front_top=-0.34, y_front_bot=-0.34, z_bot=0.072, z_top=0.105, mat_idx=3)
        add_tapered_box(bm, x_lo, x_hi, y_back=0.34, y_front_top=0.14, y_front_bot=0.14, z_bot=0.072, z_top=0.105, mat_idx=3)
        for sy in (-1.0, 1.0):
            add_tapered_box(bm, x_lo, x_hi, y_back=sy * 6.72 + 0.10, y_front_top=sy * 6.72 - 0.10, y_front_bot=sy * 6.72 - 0.10, z_bot=0.072, z_top=0.105, mat_idx=4)
        sb_x = s * 7.25
        add_tapered_box(bm, sb_x - 0.22, sb_x + 0.22, y_back=6.40, y_front_top=-6.40, y_front_bot=-6.40, z_bot=0.072, z_top=0.105, mat_idx=4)

        # Y 方向两侧入口
        y_lo = 7.4 if s > 0 else -10.0
        y_hi = 10.0 if s > 0 else -7.4
        add_tapered_box(bm, -0.34, -0.14, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=0.072, z_top=0.105, mat_idx=3)
        add_tapered_box(bm, 0.14, 0.34, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=0.072, z_top=0.105, mat_idx=3)
        for sx in (-1.0, 1.0):
            add_tapered_box(bm, sx * 6.72 - 0.10, sx * 6.72 + 0.10, y_back=y_hi, y_front_top=y_lo, y_front_bot=y_lo, z_bot=0.072, z_top=0.105, mat_idx=4)
        sb_y = s * 7.25
        add_tapered_box(bm, -6.40, 6.40, y_back=sb_y + 0.22, y_front_top=sb_y - 0.22, y_front_bot=sb_y - 0.22, z_bot=0.072, z_top=0.105, mat_idx=4)

    # 十字路口下方主承重箱梁
    add_tapered_box(bm, -9.6, 9.6, y_back=9.6, y_front_top=-9.6, y_front_bot=-9.6, z_bot=-1.35, z_top=-0.45, mat_idx=1)
    # 在四个外角布置 L 型人行道转角、收口护栏立柱与水下石砌角墩
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            # 计算当前角块人行道坐标范围
            cx0 = 7.2 if sx > 0 else -10.0
            cx1 = 10.0 if sx > 0 else -7.2
            cy0 = 7.2 if sy > 0 else -10.0
            cy1 = 10.0 if sy > 0 else -7.2
            # 角部人行道垫台
            add_tapered_box(bm, cx0, cx1, y_back=cy1, y_front_top=cy0, y_front_bot=cy0, z_bot=-0.45, z_top=0.34, mat_idx=1)
            # 计算角部收口防撞柱墩位置（四向相邻直桥外护栏于四角柱墩处精准收口，人行道转角畅通）
            gx0 = 9.25 if sx > 0 else -10.0
            gx1 = 10.0 if sx > 0 else -9.25
            gy0 = 9.25 if sy > 0 else -10.0
            gy1 = 10.0 if sy > 0 else -9.25
            # 四角收口防撞柱墩
            add_tapered_box(bm, gx0 - 0.08, gx1 + 0.08, y_back=gy1 + 0.08, y_front_top=gy0 - 0.08, y_front_bot=gy0 - 0.08, z_bot=0.28, z_top=1.08, mat_idx=1)
            # 水下石砌角墩直插海底
            px0 = 6.2 if sx > 0 else -9.8
            px1 = 9.8 if sx > 0 else -6.2
            py0 = 6.2 if sy > 0 else -9.8
            py1 = 9.8 if sy > 0 else -6.2
            add_tapered_box(bm, px0, px1, y_back=py1, y_front_top=py0, y_front_bot=py0, z_bot=-5.6, z_top=-1.25, mat_idx=2)

    finalize_and_export_glb(
        "prop_diorama_bridge_cross",
        bm,
        [mat_asphalt, mat_concrete, mat_stone, mat_yellow, mat_white],
        PROPS_GLB_DIR / "prop_diorama_bridge_cross.glb",
        uv_tile_meters=6.0,
        bevel_width=0.04,
    )
    write_model_json(
        "model_prop_diorama_bridge_cross",
        "prop_diorama_bridge_cross.glb",
        {
            "BridgeAsphalt": "mat_diorama_bridge_asphalt",
            "CopingConcrete": "mat_diorama_concrete_pad",
            "SeawallStone": "mat_diorama_seawall_stone",
            "RoadMarkYellow": "mat_diorama_road_yellow",
            "RoadMarkWhite": "mat_diorama_road_white",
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


# 主流程：依次导出全部八件通用微缩沙盘硬表面（含 T 字/十字路口及断桥残骸）与饱满绿篱资产
def main() -> None:
    build_seawall_straight()
    build_seawall_corner()
    build_bridge_deck()
    # 导出被炸断的跨海桥梁残骸模块（供可炸断桥段/维修恢复系统实时切换）
    build_bridge_destroyed()
    # 导出跨海桥梁 T 字三向敞开路口模块
    build_bridge_t_junction()
    # 导出跨海桥梁四向全敞开十字路口模块
    build_bridge_cross()
    build_building_pad()
    build_hedge_cluster()
    print("[CNC-KIT] All 8 modular diorama .glb assets and .model.json files generated.")


if __name__ == "__main__":
    main()
