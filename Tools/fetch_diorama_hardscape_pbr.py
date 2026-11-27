#!/usr/bin/env python3
"""
CNC_V0 通用微缩沙盘硬景 CC0 PBR 贴图拉取与材质生成工具。
从 Poly Haven 公开 API 拉取 CC0 1K 实拍扫描硬景贴图（砌石护岸、风化混凝土、桥面沥青、砖石铺装），
统一打包为标准 ORM（R=AO, G=Roughness, B=Metallic）并写入 ContentPacks/00_base/。
"""
from __future__ import annotations

import io
import json
import urllib.request
from pathlib import Path
from typing import Any

import numpy as np
from PIL import Image, ImageFilter

# 定位工程根目录与基础内容包输出路径
REPO_ROOT = Path(__file__).resolve().parent.parent
# 基础内容包目录
BASE_PACK = REPO_ROOT / "ContentPacks" / "00_base"
# 硬景贴图输出目录
TEX_DIR = BASE_PACK / "textures" / "hardscape"
# 材质配置输出目录
MAT_DIR = BASE_PACK / "materials"
# 本地下载缓存目录，避免重复联网拉取
CACHE_DIR = REPO_ROOT / "Temp" / "cc0_hardscape_cache"
# 请求 Poly Haven API 使用的标识头
USER_AGENT = "CNC_V0_HardscapePipeline/1.0 (CC0 PolyHaven Fetcher)"

# 定义四套全地图通用的微缩沙盘硬景 CC0 PBR 配方（含明度标定以防发黑炭化）
HARDSCAPE_SPECS: list[dict[str, Any]] = [
    {
        "mat_id": "mat_diorama_seawall_stone",
        "prefix": "hardscape_seawall_stone",
        "ph_id": "old_stone_wall",
        "size": 1024,
        "tint_hex": "#FFFFFF",
        "target_albedo_hex": "#BDB6A8",
        "normal_scale": 1.35,
        "roughness_remap": [0.58, 0.90],
        "metallic_remap": [0.0, 0.0],
        "ao_strength": 0.72,
        "delight": 0.30,
        "sat_mul": 0.88,
    },
    {
        "mat_id": "mat_diorama_concrete_pad",
        "prefix": "hardscape_concrete_pad",
        "ph_id": "concrete_floor_worn_001",
        "size": 1024,
        "tint_hex": "#FFFFFF",
        "target_albedo_hex": "#DFD9CC",
        "normal_scale": 1.05,
        "roughness_remap": [0.56, 0.88],
        "metallic_remap": [0.0, 0.0],
        "ao_strength": 0.65,
        "delight": 0.28,
        "sat_mul": 0.85,
    },
    {
        "mat_id": "mat_diorama_bridge_asphalt",
        "prefix": "hardscape_bridge_asphalt",
        "ph_id": "asphalt_02",
        "size": 1024,
        "tint_hex": "#FFFFFF",
        "target_albedo_hex": "#7A7E84",
        "normal_scale": 1.15,
        "roughness_remap": [0.52, 0.86],
        "metallic_remap": [0.0, 0.0],
        "ao_strength": 0.68,
        "delight": 0.25,
        "sat_mul": 0.82,
    },
    {
        "mat_id": "mat_diorama_brick_plaza",
        "prefix": "hardscape_brick_plaza",
        "ph_id": "herringbone_pavement_02",
        "size": 1024,
        "tint_hex": "#FFFFFF",
        "target_albedo_hex": "#C28B72",
        "normal_scale": 1.25,
        "roughness_remap": [0.55, 0.88],
        "metallic_remap": [0.0, 0.0],
        "ao_strength": 0.72,
        "delight": 0.26,
        "sat_mul": 0.90,
    },
]


# 向 Poly Haven API 发起带重试的 JSON 查询
def fetch_json(url: str) -> dict[str, Any]:
    # 记录最后一次网络异常便于失败时抛出
    last_err: Exception | None = None
    # 最多尝试四次以应对偶发网络抖动
    for _ in range(4):
        try:
            # 组装带 User-Agent 的 HTTP 请求
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            # 拉取并解析 UTF-8 JSON 响应体
            with urllib.request.urlopen(req, timeout=30) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except Exception as exc:
            last_err = exc
    raise RuntimeError(f"无法获取 Poly Haven 元数据: {url}") from last_err


# 下载指定 URL 字节流并落盘到本地缓存目录
def download_bytes(url: str, cache_name: str) -> bytes:
    # 确保临时缓存目录存在
    CACHE_DIR.mkdir(parents=True, exist_ok=True)
    # 计算缓存文件完整路径
    cached = CACHE_DIR / cache_name
    # 若本地已有有效缓存则直接复用
    if cached.exists() and cached.stat().st_size > 1024:
        return cached.read_bytes()
    # 记录最后一次下载错误
    last_err: Exception | None = None
    # 最多重试四次下载贴图资源
    for _ in range(4):
        try:
            # 构建 HTTP 请求头
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            # 读取完整贴图二进制内容
            with urllib.request.urlopen(req, timeout=60) as resp:
                data = resp.read()
            # 写入本地缓存避免后续重复拉取
            cached.write_bytes(data)
            return data
        except Exception as exc:
            last_err = exc
    raise RuntimeError(f"下载贴图失败: {url}") from last_err


# 从 Poly Haven 文件清单中按通道优先级与分辨率挑选下载链接
def pick_channel_url(files_json: dict[str, Any], candidates: list[str], res: str, prefer_png: bool = False) -> tuple[str, str] | None:
    # 按通道特性选择无损 PNG 或高压缩 JPG 以兼顾画质与下载速度
    fmt_order = ("png", "jpg") if prefer_png else ("jpg", "png")
    # 按候选通道名称依次匹配
    for ch in candidates:
        if ch not in files_json:
            continue
        # 取出该通道下的各分辨率映射
        res_map = files_json[ch]
        # 优先匹配目标 1k 分辨率，缺失时再回退到 2k
        for r in (res, "1k", "2k"):
            if r not in res_map:
                continue
            fmt_map = res_map[r]
            # 按指定格式顺序返回可用直链
            for fmt in fmt_order:
                if fmt in fmt_map and "url" in fmt_map[fmt]:
                    return ch, fmt_map[fmt]["url"]
    return None


# 加载远程贴图并缩放到目标边长与色彩模式
def load_image(url: str, cache_name: str, target_size: int, mode: str) -> Image.Image:
    # 下载或读取缓存字节
    raw = download_bytes(url, cache_name)
    # 解码图像并转换到目标像素通道模式
    img = Image.open(io.BytesIO(raw)).convert(mode)
    # 统一高质量缩放到目标贴图尺寸
    if img.size != (target_size, target_size):
        img = img.resize((target_size, target_size), Image.Resampling.LANCZOS)
    return img


# 对实拍漫反射贴图执行温和去光斑均衡与微缩饱和度校准
def calibrate_hardscape_albedo(img: Image.Image, delight: float, sat_mul: float) -> Image.Image:
    # 转换为浮点 0..1 数组进行通道运算
    arr = np.asarray(img, dtype=np.float32) / 255.0
    # 按 Rec.709 权重计算像素亮度
    luma = 0.2126 * arr[:, :, 0] + 0.7152 * arr[:, :, 1] + 0.0722 * arr[:, :, 2]
    # 计算整图平均亮度作为均衡基准
    mean_luma = float(np.mean(luma))
    # 降采样并高斯模糊提取低频拍照阴影斑块
    blur_img = Image.fromarray(np.clip(luma * 255.0, 0, 255).astype(np.uint8), mode="L")
    small = blur_img.resize((64, 64), Image.Resampling.BILINEAR).filter(ImageFilter.GaussianBlur(radius=4))
    low_freq = np.asarray(small.resize(img.size, Image.Resampling.BICUBIC), dtype=np.float32) / 255.0
    # 将低频阴影偏移向均值温和拉平，保留高频砖石细节
    ratio = np.clip(mean_luma / np.maximum(low_freq, 0.06), 0.70, 1.38)
    arr = np.clip(arr * (1.0 + (ratio - 1.0) * delight)[:, :, None], 0.0, 1.0)
    # 按设定倍率收敛色彩饱和度防止过艳
    luma2 = 0.2126 * arr[:, :, 0] + 0.7152 * arr[:, :, 1] + 0.0722 * arr[:, :, 2]
    arr = luma2[:, :, None] + (arr - luma2[:, :, None]) * sat_mul
    # 转回 8-bit sRGB 图像输出
    return Image.fromarray(np.clip(arr * 255.0, 0, 255).astype(np.uint8), mode="RGB")


# 拉取单个硬景材质并生成贴图集与对应 mat.json
def process_hardscape_spec(spec: dict[str, Any]) -> None:
    # 提取当前配方标识与目标分辨率
    ph_id = spec["ph_id"]
    prefix = spec["prefix"]
    size = int(spec["size"])
    # 查询该资产在 Poly Haven 的各通道文件列表
    files_json = fetch_json(f"https://api.polyhaven.com/files/{ph_id}")

    # 定位 1K 分辨率通道链接（法线优先无损 PNG，漫反射与 ARM 使用高质量 JPG 大幅提速）
    alb_pick = pick_channel_url(files_json, ["Diffuse", "diffuse", "albedo"], "1k", prefer_png=False)
    nrm_pick = pick_channel_url(files_json, ["nor_gl", "Normal", "nor_dx"], "1k", prefer_png=True)
    arm_pick = pick_channel_url(files_json, ["arm"], "1k", prefer_png=False)
    ao_pick = pick_channel_url(files_json, ["AO", "ao"], "1k", prefer_png=False)
    rough_pick = pick_channel_url(files_json, ["Rough", "rough"], "1k", prefer_png=False)

    if alb_pick is None or nrm_pick is None:
        raise RuntimeError(f"资产 {ph_id} 缺少必要的 Diffuse 或 Normal 通道")

    # 下载并校准漫反射贴图
    alb_img = load_image(alb_pick[1], f"{ph_id}_alb.img", size, "RGB")
    alb_img = calibrate_hardscape_albedo(alb_img, float(spec["delight"]), float(spec["sat_mul"]))
    # 下载切线空间法线贴图
    nrm_img = load_image(nrm_pick[1], f"{ph_id}_nrm.img", size, "RGB")
    # 若匹配到 DirectX 法线则翻转绿色通道统一为 OpenGL/Unity 规范
    if nrm_pick[0] == "nor_dx":
        nrm_arr = np.asarray(nrm_img, dtype=np.uint8).copy()
        nrm_arr[:, :, 1] = 255 - nrm_arr[:, :, 1]
        nrm_img = Image.fromarray(nrm_arr, mode="RGB")

    # 优先复用 Poly Haven 预打包的 ARM（即 R=AO, G=Rough, B=Metal）贴图
    if arm_pick is not None:
        orm_img = load_image(arm_pick[1], f"{ph_id}_arm.img", size, "RGB")
    else:
        # 若无打包 ARM 则分别下载 AO 与 Roughness 手动合成 ORM
        ao_ch = np.asarray(load_image(ao_pick[1], f"{ph_id}_ao.img", size, "L"), dtype=np.uint8) if ao_pick else np.full((size, size), 230, dtype=np.uint8)
        rough_ch = np.asarray(load_image(rough_pick[1], f"{ph_id}_rough.img", size, "L"), dtype=np.uint8) if rough_pick else np.full((size, size), 195, dtype=np.uint8)
        metal_ch = np.zeros((size, size), dtype=np.uint8)
        orm_img = Image.fromarray(np.stack([ao_ch, rough_ch, metal_ch], axis=-1), mode="RGB")

    # 确保目标贴图与材质目录存在
    TEX_DIR.mkdir(parents=True, exist_ok=True)
    MAT_DIR.mkdir(parents=True, exist_ok=True)

    # 落盘三张标准 PBR 贴图文件
    alb_path = TEX_DIR / f"{prefix}_alb.png"
    nrm_path = TEX_DIR / f"{prefix}_nrm.png"
    orm_path = TEX_DIR / f"{prefix}_orm.png"
    alb_img.save(alb_path, optimize=True)
    nrm_img.save(nrm_path, optimize=True)
    orm_img.save(orm_path, optimize=True)

    # 生成严格符合 material.schema.json 的材质配置（使用 UnitBuilding 防止护岸/桥面随风摆动）
    mat_doc = {
        "schemaVersion": 1,
        "id": spec["mat_id"],
        "shaderProfile": "UnitBuilding",
        "workflow": "StandardOrm",
        "textures": {
            "albedo": {"uri": f"pack://textures/hardscape/{prefix}_alb.png", "srgb": True},
            "normal": {"uri": f"pack://textures/hardscape/{prefix}_nrm.png", "srgb": False},
            "orm": {"uri": f"pack://textures/hardscape/{prefix}_orm.png", "srgb": False},
        },
        "pbr": {
            "albedoTintHex": spec["tint_hex"],
            # 写入物理标定目标固有色，确保实拍贴图在不同光源下明度一致
            "targetAlbedoHex": spec["target_albedo_hex"],
            "normalScale": float(spec["normal_scale"]),
            "roughnessRemap": spec["roughness_remap"],
            "metallicRemap": spec["metallic_remap"],
            "aoStrength": float(spec["ao_strength"]),
            "alphaCutoff": 0.0,
        },
    }
    # 写出材质 JSON 文件
    mat_path = MAT_DIR / f"{spec['mat_id']}.mat.json"
    mat_path.write_text(json.dumps(mat_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"[CNC-HARDSCAPE] Generated {spec['mat_id']} from Poly Haven '{ph_id}' -> {alb_path.name}")


# 脚本主入口：依次拉取并生成全部四套通用硬景材质
def main() -> int:
    # 遍历配方清单逐套处理
    for spec in HARDSCAPE_SPECS:
        process_hardscape_spec(spec)
    print("[CNC-HARDSCAPE] All 4 CC0 hardscape PBR material sets ready.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
