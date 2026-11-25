#!/usr/bin/env python3
"""
Offline ContentPacks validator for CNC engine (v1 strict).
Checks:
  1. Zero .meta files inside ContentPacks/.
  2. Valid pack.json manifests & priority ordering.
  3. Valid JSON syntax, strict schemaVersion == 1, non-empty id, and top-level schema key audit.
  4. 'extends' inheritance cycle detection & missing parent check.
  5. pack:// URI broken-link scan & cross-reference integrity across all registries.
  6. Unreferenced binary/texture asset audit across ContentPacks/00_base/.
"""
from __future__ import annotations

import json
import pathlib
import sys
from typing import Any


ROOT = pathlib.Path(__file__).resolve().parent.parent
PACKS_ROOT = ROOT / "ContentPacks"
SCHEMAS_ROOT = PACKS_ROOT / "_schemas"

SCHEMA_BY_FOLDER = {
    "audio": "audio.schema.json",
    "biomes": "biome.schema.json",
    "configs": "global_rules.schema.json",
    "entities": "entity.schema.json",
    "factions": "faction.schema.json",
    "fx": "fx.schema.json",
    "maps": "map.schema.json",
    "materials": "material.schema.json",
    "models": "model.schema.json",
    "palettes": "house_colors.schema.json",
    "styles": "style.schema.json",
    "ui": "uitheme.schema.json",
    "weapons": "weapon.schema.json",
}
GLOBAL_META_KEYS = {"$schema", "$comment", "$mergeBy", "$items", "$remove"}


def load_packs() -> list[tuple[int, str, pathlib.Path]]:
    packs: list[tuple[int, str, pathlib.Path]] = []
    if not PACKS_ROOT.exists():
        return packs

    for child in sorted(PACKS_ROOT.iterdir()):
        if not child.is_dir() or child.name.startswith("_"):
            continue
        manifest = child / "pack.json"
        if not manifest.exists():
            continue
        data = json.loads(manifest.read_text(encoding="utf-8"))
        priority = int(data.get("priority", 0))
        packs.append((priority, child.name, child))

    packs.sort(key=lambda item: (item[0], item[1]))
    return packs


def load_known_top_keys() -> dict[str, set[str]]:
    known: dict[str, set[str]] = {}
    for folder, sfile in SCHEMA_BY_FOLDER.items():
        spath = SCHEMAS_ROOT / sfile
        if spath.exists():
            sdoc = json.loads(spath.read_text(encoding="utf-8"))
            known[folder] = set(sdoc.get("properties", {}).keys()) | GLOBAL_META_KEYS
    return known


def resolve_pack_uri(uri: str, packs: list[tuple[int, str, pathlib.Path]]) -> pathlib.Path | None:
    if not uri or not isinstance(uri, str):
        return None
    rel = uri[7:] if uri.lower().startswith("pack://") else uri
    rel = rel.replace("\\", "/").lstrip("/")
    for _, _, pdir in reversed(packs):
        candidate = pdir / rel
        if candidate.exists():
            return candidate
    return None


def collect_pack_uris(node: Any, prefix: str = "") -> list[tuple[str, str]]:
    found: list[tuple[str, str]] = []
    if isinstance(node, dict):
        for k, v in node.items():
            path = f"{prefix}.{k}" if prefix else k
            found.extend(collect_pack_uris(v, path))
    elif isinstance(node, list):
        for idx, item in enumerate(node):
            found.extend(collect_pack_uris(item, f"{prefix}[{idx}]"))
    elif isinstance(node, str) and node.lower().startswith("pack://"):
        found.append((prefix, node))
    return found


def main() -> int:
    errors: list[str] = []
    warnings: list[str] = []

    if not PACKS_ROOT.exists():
        print(f"[CNC-PACK-404] Missing {PACKS_ROOT}")
        return 1

    # 1. Verify zero .meta pollution
    for mf in PACKS_ROOT.rglob("*.meta"):
        errors.append(f"[CNC-PACK-META] Forbidden .meta file inside ContentPacks: {mf}")

    packs = load_packs()
    if not packs:
        print("[CNC-PACK-404] No valid content packs discovered.")
        return 1

    known_top_keys = load_known_top_keys()
    print(f"Discovered {len(packs)} pack(s): " + ", ".join(f"{name}(prio={prio})" for prio, name, _ in packs))

    records_by_category: dict[str, dict[str, tuple[pathlib.Path, dict[str, Any]]]] = {}
    referenced_rel_paths: set[str] = set()
    json_count = 0

    for _, _, pdir in packs:
        for jf in sorted(pdir.rglob("*.json")):
            if jf.name == "pack.json":
                continue
            json_count += 1
            try:
                doc = json.loads(jf.read_text(encoding="utf-8"))
            except Exception as exc:
                errors.append(f"[CNC-JSON-400] {jf}: {exc}")
                continue

            if not isinstance(doc, dict):
                errors.append(f"[CNC-JSON-400] {jf}: root must be JSON object")
                continue

            ver = doc.get("schemaVersion")
            if ver != 1:
                errors.append(f"[CNC-SCHEMA-001] {jf}: invalid schemaVersion={ver!r} (expected 1)")

            rec_id = doc.get("id")
            if not isinstance(rec_id, str) or not rec_id.strip():
                errors.append(f"[CNC-SCHEMA-002] {jf}: missing non-empty 'id'")
                continue

            rel_parts = jf.relative_to(pdir).parts
            rel_parent = rel_parts[0] if len(rel_parts) > 1 else ""
            records_by_category.setdefault(rel_parent, {})[rec_id] = (jf, doc)

            if rel_parent in known_top_keys:
                for k in doc.keys():
                    if k not in known_top_keys[rel_parent]:
                        warnings.append(f"[CNC-JSON-UNKNOWN] {jf}: unknown top-level field '{k}'")

            for field_path, uri in collect_pack_uris(doc):
                resolved = resolve_pack_uri(uri, packs)
                if resolved is None:
                    errors.append(f"[CNC-REF-404] {jf} ({field_path}): unresolved URI '{uri}'")
                else:
                    rel_norm = uri[7:].replace("\\", "/").lstrip("/").lower()
                    referenced_rel_paths.add(rel_norm)

            if rel_parent == "maps" and "dataFiles" in doc and isinstance(doc["dataFiles"], dict):
                map_rel_dir = jf.parent.relative_to(pdir).as_posix()
                for df_name in doc["dataFiles"].values():
                    if isinstance(df_name, str) and df_name:
                        referenced_rel_paths.add(f"{map_rel_dir}/{df_name}".lower())

    # 2. Cycle & missing parent check per category
    for cat, recs in records_by_category.items():
        for rec_id, (src, _) in recs.items():
            seen: set[str] = set()
            cur = rec_id
            while cur:
                if cur in seen:
                    errors.append(f"[CNC-MERGE-CYCLE] {src}: circular extends chain in '{cat}' involving '{cur}'")
                    break
                seen.add(cur)
                parent = recs[cur][1].get("extends")
                if not parent:
                    break
                if parent not in recs:
                    errors.append(f"[CNC-MERGE-404] {recs[cur][0]}: extends missing parent '{parent}' in '{cat}'")
                    break
                cur = parent

    # 3. Cross-reference audit
    mats = records_by_category.get("materials", {})
    models = records_by_category.get("models", {})
    weapons = records_by_category.get("weapons", {})
    entities = records_by_category.get("entities", {})
    factions = records_by_category.get("factions", {})
    uithemes = records_by_category.get("ui", {})

    for mid, (src, mdoc) in models.items():
        for slot, mat_id in (mdoc.get("materialSlots") or {}).items():
            if mat_id and mat_id not in mats:
                errors.append(f"[CNC-REF-404] {src}: model '{mid}' slot '{slot}' references missing material '{mat_id}'")

    for fid, (src, fdoc) in factions.items():
        ut_id = fdoc.get("uiThemeId")
        if ut_id and ut_id not in uithemes:
            errors.append(f"[CNC-REF-404] {src}: faction '{fid}' references missing uiThemeId '{ut_id}'")
        se_id = fdoc.get("startingEntityId")
        if se_id and se_id not in entities:
            errors.append(f"[CNC-REF-404] {src}: faction '{fid}' references missing startingEntityId '{se_id}'")

    for eid, (src, edoc) in entities.items():
        mod_id = edoc.get("modelId")
        if mod_id and mod_id not in models:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing modelId '{mod_id}'")
        dep_id = edoc.get("deployIntoEntityId")
        if dep_id and dep_id not in entities:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing deployIntoEntityId '{dep_id}'")
        for pre in edoc.get("prerequisites") or []:
            if pre not in entities:
                errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing prerequisite '{pre}'")
        for wid in edoc.get("weaponIds") or []:
            if wid not in weapons:
                errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing weapon '{wid}'")

    # 4. Unreferenced binary asset scan in 00_base
    base_dir = PACKS_ROOT / "00_base"
    if base_dir.exists():
        for asset in sorted(base_dir.rglob("*")):
            if asset.is_file() and asset.suffix.lower() != ".json":
                rel_asset = asset.relative_to(base_dir).as_posix().lower()
                if rel_asset not in referenced_rel_paths:
                    warnings.append(f"[CNC-ASSET-UNREF] Unreferenced binary asset in 00_base: {rel_asset}")

    print(f"Scanned {json_count} JSON files: {len(errors)} error(s), {len(warnings)} warning(s).")
    for w in warnings:
        print("WARN ", w)
    for e in errors:
        print("ERROR", e)

    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
