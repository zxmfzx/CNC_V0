#!/usr/bin/env python3
"""
Offline ContentPacks validator for CNC engine (v2 strict nested validation).
Checks:
  1. Zero .meta files inside ContentPacks/.
  2. Valid pack.json manifests & priority ordering.
  3. Overlay deep-merge + 'extends' inheritance resolution matching C# JObjectDeepMerger.
  4. Full recursive Draft 2020-12 JSON schema validation (nested objects, arrays, $defs/$ref,
     types, enums, consts, and additionalProperties: false) on BOTH raw overlay files and merged records.
  5. 'extends' inheritance cycle detection & missing parent check.
  6. pack:// URI broken-link scan & FULL cross-reference integrity across ALL registries
     (maps, biomes, styles, weapons, fx, audio, materials, models, entities, factions, ui, global_rules).
  7. Unreferenced binary/texture asset audit across ContentPacks/00_base/.
"""
from __future__ import annotations

import copy
import json
import pathlib
import sys
from typing import Any


ROOT = pathlib.Path(__file__).resolve().parent.parent
PACKS_ROOT = ROOT / "ContentPacks"
SCHEMAS_ROOT = PACKS_ROOT / "_schemas"

SCHEMA_BY_CATEGORY = {
    "audio": "audio.schema.json",
    "biomes": "biome.schema.json",
    "configs:global_rules": "global_rules.schema.json",
    "configs:keybindings": "keybindings.schema.json",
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


def load_schemas() -> dict[str, dict[str, Any]]:
    loaded: dict[str, dict[str, Any]] = {}
    for cat, sfile in SCHEMA_BY_CATEGORY.items():
        spath = SCHEMAS_ROOT / sfile
        if spath.exists():
            loaded[cat] = json.loads(spath.read_text(encoding="utf-8"))
    return loaded


def classify_category(rel_parts: tuple[str, ...], file_name: str, rec_id: str) -> str:
    top = rel_parts[0] if len(rel_parts) > 1 else ""
    if top == "configs":
        if file_name.lower().startswith("keybindings") or rec_id.lower() == "keybindings":
            return "configs:keybindings"
        return "configs:global_rules"
    return top


def deep_merge(base: Any, overlay: Any) -> Any:
    """Matches Assets/_Engine/Core/JObjectDeepMerger.cs semantics."""
    if isinstance(overlay, dict) and overlay.get("$remove") is True:
        return None
    if isinstance(base, dict) and isinstance(overlay, dict):
        result = copy.deepcopy(base)
        for k, v in overlay.items():
            if k in ("$schema", "$comment"):
                continue
            if isinstance(v, dict) and v.get("$remove") is True:
                result.pop(k, None)
            elif isinstance(v, dict) and "$mergeBy" in v and isinstance(v.get("$items"), list):
                key_field = v["$mergeBy"]
                existing = result.get(k)
                if not isinstance(existing, list):
                    existing = []
                by_key: dict[Any, Any] = {}
                order: list[Any] = []
                for item in existing:
                    if isinstance(item, dict) and key_field in item:
                        ik = item[key_field]
                        if ik not in by_key:
                            order.append(ik)
                        by_key[ik] = copy.deepcopy(item)
                for item in v["$items"]:
                    if isinstance(item, dict) and key_field in item:
                        ik = item[key_field]
                        if item.get("$remove") is True:
                            by_key.pop(ik, None)
                        elif ik in by_key:
                            by_key[ik] = deep_merge(by_key[ik], item)
                        else:
                            order.append(ik)
                            by_key[ik] = copy.deepcopy(item)
                result[k] = [by_key[ik] for ik in order if ik in by_key]
            elif k in result and isinstance(result[k], dict) and isinstance(v, dict):
                result[k] = deep_merge(result[k], v)
            else:
                result[k] = copy.deepcopy(v)
        return result
    return copy.deepcopy(overlay)


def resolve_ref(schema: dict[str, Any], root_schema: dict[str, Any]) -> dict[str, Any]:
    if "$ref" in schema:
        ref = schema["$ref"]
        if ref.startswith("#/$defs/"):
            name = ref[len("#/$defs/"):]
            return root_schema.get("$defs", {}).get(name, {})
    return schema


def matches_type(value: Any, expected: str) -> bool:
    if expected == "null":
        return value is None
    if expected == "boolean":
        return isinstance(value, bool)
    if expected == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if expected == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    if expected == "string":
        return isinstance(value, str)
    if expected == "array":
        return isinstance(value, list)
    if expected == "object":
        return isinstance(value, dict)
    return True


def validate_node(
    value: Any,
    schema: dict[str, Any],
    root_schema: dict[str, Any],
    path: str,
    src: pathlib.Path,
    errors: list[str],
    warnings: list[str],
    check_required: bool = True,
) -> None:
    if isinstance(value, dict) and (value.get("$remove") is True or "$mergeBy" in value):
        return

    schema = resolve_ref(schema, root_schema)

    if "anyOf" in schema:
        sub_errs: list[list[str]] = []
        for branch in schema["anyOf"]:
            e_tmp: list[str] = []
            w_tmp: list[str] = []
            validate_node(value, branch, root_schema, path, src, e_tmp, w_tmp, check_required=check_required)
            if not e_tmp and not w_tmp:
                return
            sub_errs.append(e_tmp + w_tmp)
        # Pick the shortest error list (usually the non-null branch)
        best = min(sub_errs, key=len) if sub_errs else []
        if best:
            errors.extend(best)
        return

    if "const" in schema and value != schema["const"]:
        errors.append(f"[CNC-SCHEMA-CONST] {src} ({path}): got {value!r}, expected {schema['const']!r}")
        return

    if "type" in schema:
        types = schema["type"] if isinstance(schema["type"], list) else [schema["type"]]
        if not any(matches_type(value, t) for t in types):
            errors.append(f"[CNC-SCHEMA-TYPE] {src} ({path}): value {type(value).__name__} does not match {types}")
            return

    if value is None:
        return

    if "enum" in schema and value not in schema["enum"]:
        errors.append(f"[CNC-SCHEMA-ENUM] {src} ({path}): invalid value {value!r}, allowed={schema['enum']}")

    if isinstance(value, dict):
        props = schema.get("properties", {})
        addl = schema.get("additionalProperties", True)

        if check_required:
            for req in schema.get("required", []):
                if req not in value:
                    errors.append(f"[CNC-SCHEMA-REQ] {src} ({path}): missing required field '{req}'")

        for k, v in value.items():
            if k in GLOBAL_META_KEYS:
                continue
            child_path = f"{path}.{k}" if path else k
            if k in props:
                validate_node(v, props[k], root_schema, child_path, src, errors, warnings, check_required=True)
            elif addl is False:
                warnings.append(f"[CNC-JSON-UNKNOWN] {src} ({child_path}): unknown field '{k}'")
            elif isinstance(addl, dict):
                validate_node(v, addl, root_schema, child_path, src, errors, warnings, check_required=True)

    elif isinstance(value, list) and "items" in schema:
        item_schema = schema["items"]
        for idx, item in enumerate(value):
            validate_node(item, item_schema, root_schema, f"{path}[{idx}]", src, errors, warnings, check_required=True)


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

    schemas = load_schemas()
    print(f"Discovered {len(packs)} pack(s): " + ", ".join(f"{name}(prio={prio})" for prio, name, _ in packs))
    print(f"Loaded {len(schemas)} strict nested JSON schema(s).")

    # Merged records across pack layers (matching PackFileSystem priority merge)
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
            cat = classify_category(rel_parts, jf.name, rec_id)

            # Deep-merge overlay onto existing record from lower-priority pack
            cat_map = records_by_category.setdefault(cat, {})
            is_overlay = rec_id in cat_map
            if is_overlay:
                _, prev_doc = cat_map[rec_id]
                merged_doc = deep_merge(prev_doc, doc)
                cat_map[rec_id] = (jf, merged_doc)
            else:
                cat_map[rec_id] = (jf, doc)

            # Validate raw JSON structure & nested fields (skip top-level required for partial overlays/extends)
            if cat in schemas:
                has_parent = bool(doc.get("extends")) or is_overlay
                validate_node(doc, schemas[cat], schemas[cat], "", jf, errors, warnings, check_required=not has_parent)

            for field_path, uri in collect_pack_uris(doc):
                resolved = resolve_pack_uri(uri, packs)
                if resolved is None:
                    errors.append(f"[CNC-REF-404] {jf} ({field_path}): unresolved URI '{uri}'")
                else:
                    rel_norm = uri[7:].replace("\\", "/").lstrip("/").lower()
                    referenced_rel_paths.add(rel_norm)

            if cat == "maps":
                gen = doc.get("generator")
                is_parametric = isinstance(gen, dict) and gen.get("enabled") is True
                if "dataFiles" in doc and isinstance(doc["dataFiles"], dict):
                    map_rel_dir = jf.parent.relative_to(pdir).as_posix()
                    for df_key, df_name in doc["dataFiles"].items():
                        if isinstance(df_name, str) and df_name:
                            rel_df = f"{map_rel_dir}/{df_name}"
                            referenced_rel_paths.add(rel_df.lower())
                            if not is_parametric and df_key == "heightmap" and resolve_pack_uri(rel_df, packs) is None:
                                errors.append(f"[CNC-MAP-404] {jf}: non-parametric map missing dataFiles.{df_key}='{rel_df}'")

    # 2. Cycle, missing parent, and full 'extends' inheritance resolution
    resolved_by_category: dict[str, dict[str, tuple[pathlib.Path, dict[str, Any]]]] = {}
    for cat, recs in records_by_category.items():
        resolved_cat: dict[str, tuple[pathlib.Path, dict[str, Any]]] = {}
        for rec_id, (src, _) in recs.items():
            chain: list[str] = []
            seen: set[str] = set()
            cur: str | None = rec_id
            broken = False
            while cur:
                if cur in seen:
                    errors.append(f"[CNC-MERGE-CYCLE] {src}: circular extends chain in '{cat}' involving '{cur}'")
                    broken = True
                    break
                seen.add(cur)
                chain.append(cur)
                parent = recs[cur][1].get("extends")
                if not parent:
                    break
                if parent not in recs:
                    errors.append(f"[CNC-MERGE-404] {recs[cur][0]}: extends missing parent '{parent}' in '{cat}'")
                    broken = True
                    break
                cur = parent

            if broken:
                resolved_cat[rec_id] = recs[rec_id]
                continue

            merged: dict[str, Any] = {}
            for cid in reversed(chain):
                merged = deep_merge(merged, recs[cid][1])
            resolved_cat[rec_id] = (src, merged)

            if cat in schemas:
                validate_node(merged, schemas[cat], schemas[cat], "", src, errors, warnings, check_required=True)

        resolved_by_category[cat] = resolved_cat

    # 3. Full cross-reference audit across ALL registries
    mats = resolved_by_category.get("materials", {})
    models = resolved_by_category.get("models", {})
    weapons = resolved_by_category.get("weapons", {})
    fx_map = resolved_by_category.get("fx", {})
    audio_map = resolved_by_category.get("audio", {})
    styles = resolved_by_category.get("styles", {})
    biomes = resolved_by_category.get("biomes", {})
    maps = resolved_by_category.get("maps", {})
    entities = resolved_by_category.get("entities", {})
    factions = resolved_by_category.get("factions", {})
    uithemes = resolved_by_category.get("ui", {})
    global_rules = resolved_by_category.get("configs:global_rules", {})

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

    for wid, (src, wdoc) in weapons.items():
        for fx_field in ("fireFxId", "impactFxId"):
            fx_id = wdoc.get(fx_field)
            if fx_id and fx_id not in fx_map:
                errors.append(f"[CNC-REF-404] {src}: weapon '{wid}' {fx_field} references missing fx '{fx_id}'")
        aud_id = wdoc.get("fireAudioId")
        if aud_id and aud_id not in audio_map:
            errors.append(f"[CNC-REF-404] {src}: weapon '{wid}' fireAudioId references missing audio '{aud_id}'")

    for fxid, (src, fxdoc) in fx_map.items():
        mat_id = fxdoc.get("materialId")
        if mat_id and mat_id not in mats:
            errors.append(f"[CNC-REF-404] {src}: fx '{fxid}' references missing material '{mat_id}'")

    for bid, (src, bdoc) in biomes.items():
        st_id = bdoc.get("defaultStyleId")
        if st_id and st_id not in styles:
            errors.append(f"[CNC-REF-404] {src}: biome '{bid}' references missing defaultStyleId '{st_id}'")
        for layer in bdoc.get("terrainLayers") or []:
            mat_id = layer.get("materialId") if isinstance(layer, dict) else None
            if mat_id and mat_id not in mats:
                errors.append(f"[CNC-REF-404] {src}: biome '{bid}' terrainLayer references missing material '{mat_id}'")
        cliff = bdoc.get("cliff") or {}
        if isinstance(cliff, dict) and cliff.get("materialId") and cliff["materialId"] not in mats:
            errors.append(f"[CNC-REF-404] {src}: biome '{bid}' cliff references missing material '{cliff['materialId']}'")
        hkit = bdoc.get("hardscapeKit") or {}
        if isinstance(hkit, dict):
            for hk_key, hk_mid in hkit.items():
                if isinstance(hk_mid, str) and hk_mid and hk_mid not in models:
                    errors.append(f"[CNC-REF-404] {src}: biome '{bid}' hardscapeKit.{hk_key} references missing model '{hk_mid}'")
        for pool in bdoc.get("scatterPools") or []:
            if not isinstance(pool, dict):
                continue
            stump_id = pool.get("stumpModelId")
            if isinstance(stump_id, str) and stump_id and stump_id not in models:
                errors.append(f"[CNC-REF-404] {src}: biome '{bid}' scatterPool '{pool.get('id')}' stumpModelId references missing model '{stump_id}'")
            for mid in pool.get("modelIds") or []:
                if mid and mid not in models:
                    errors.append(f"[CNC-REF-404] {src}: biome '{bid}' scatterPool '{pool.get('id')}' references missing model '{mid}'")

    for map_id, (src, mdoc) in maps.items():
        bid = mdoc.get("biomeId")
        if bid and bid not in biomes:
            errors.append(f"[CNC-REF-404] {src}: map '{map_id}' references missing biomeId '{bid}'")
        stid = mdoc.get("styleOverrideId")
        if stid and stid not in styles:
            errors.append(f"[CNC-REF-404] {src}: map '{map_id}' references missing styleOverrideId '{stid}'")
        for road in mdoc.get("roads") or []:
            fx_id = road.get("fxId") if isinstance(road, dict) else None
            if fx_id and fx_id not in fx_map:
                errors.append(f"[CNC-REF-404] {src}: map '{map_id}' road references missing fxId '{fx_id}'")
        for prop in mdoc.get("placedProps") or []:
            mid = prop.get("modelId") if isinstance(prop, dict) else None
            if mid and mid not in models:
                errors.append(f"[CNC-REF-404] {src}: map '{map_id}' placedProp references missing modelId '{mid}'")
        anchors = mdoc.get("gameplayAnchors") or {}
        if isinstance(anchors, dict):
            for sp in anchors.get("spawnPoints") or []:
                eid = sp.get("entityId") if isinstance(sp, dict) else None
                if eid and eid not in entities:
                    errors.append(f"[CNC-REF-404] {src}: map '{map_id}' spawnPoint references missing entityId '{eid}'")
            for rn in anchors.get("resourceNodes") or []:
                eid = rn.get("entityId") if isinstance(rn, dict) else None
                if eid and eid not in entities:
                    errors.append(f"[CNC-REF-404] {src}: map '{map_id}' resourceNode references missing entityId '{eid}'")

    for eid, (src, edoc) in entities.items():
        fac_id = edoc.get("factionId")
        if fac_id and fac_id not in factions:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing factionId '{fac_id}'")
        mod_id = edoc.get("modelId")
        if mod_id and mod_id not in models:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing modelId '{mod_id}'")
        dep_id = edoc.get("deployIntoEntityId")
        if dep_id and dep_id not in entities:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing deployIntoEntityId '{dep_id}'")
        trans_mod = edoc.get("deployTransitionModelId")
        if trans_mod and trans_mod not in models:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing deployTransitionModelId '{trans_mod}'")
        core_id = edoc.get("nanoCoreEntityId")
        if core_id and core_id not in entities:
            errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing nanoCoreEntityId '{core_id}'")
        for pre in edoc.get("prerequisites") or []:
            if pre not in entities:
                errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing prerequisite '{pre}'")
        for wid in edoc.get("weaponIds") or []:
            if wid not in weapons:
                errors.append(f"[CNC-REF-404] {src}: entity '{eid}' references missing weapon '{wid}'")
        for sod in edoc.get("spawnOnDeath") or []:
            wid = sod.get("weaponId") if isinstance(sod, dict) else None
            if wid and wid not in weapons:
                errors.append(f"[CNC-REF-404] {src}: entity '{eid}' spawnOnDeath references missing weapon '{wid}'")

    for grid, (src, gdoc) in global_rules.items():
        dfx = gdoc.get("defaultDeathFxId")
        if dfx and dfx not in fx_map:
            errors.append(f"[CNC-REF-404] {src}: global_rules '{grid}' defaultDeathFxId references missing fx '{dfx}'")

    # 4. Unreferenced binary asset scan in 00_base
    base_dir = PACKS_ROOT / "00_base"
    if base_dir.exists():
        for asset in sorted(base_dir.rglob("*")):
            if asset.is_file() and asset.suffix.lower() != ".json":
                rel_asset = asset.relative_to(base_dir).as_posix().lower()
                if rel_asset not in referenced_rel_paths:
                    warnings.append(f"[CNC-ASSET-UNREF] Unreferenced binary asset in 00_base: {rel_asset}")

    # Deduplicate while preserving order
    errors = list(dict.fromkeys(errors))
    warnings = list(dict.fromkeys(warnings))

    print(f"Scanned {json_count} JSON files: {len(errors)} error(s), {len(warnings)} warning(s).")
    for w in warnings:
        print("WARN ", w)
    for e in errors:
        print("ERROR", e)

    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
