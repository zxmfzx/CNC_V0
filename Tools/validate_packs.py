#!/usr/bin/env python3
"""
Offline ContentPacks validator for CNC engine.
Checks:
  1. Zero .meta files inside ContentPacks/.
  2. Valid pack.json manifests & priority ordering.
  3. Valid JSON syntax & schemaVersion on all *.json files.
  4. 'extends' inheritance cycle detection & missing parent check.
  5. pack:// URI broken-link scan across styles, materials, models, fx, audio, maps.
"""
from __future__ import annotations

import json
import pathlib
import sys
from typing import Any


ROOT = pathlib.Path(__file__).resolve().parent.parent
PACKS_ROOT = ROOT / "ContentPacks"


def load_packs() -> list[tuple[int, str, pathlib.Path]]:
    packs: list[tuple[int, str, pathlib.Path]] = []
    if not PACKS_ROOT.exists():
        print(f"[CNC-PACK-404] Missing ContentPacks root: {PACKS_ROOT}")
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
    meta_files = list(PACKS_ROOT.rglob("*.meta"))
    for mf in meta_files:
        errors.append(f"[CNC-PACK-META] Forbidden .meta file inside ContentPacks: {mf}")

    packs = load_packs()
    if not packs:
        errors.append("[CNC-PACK-404] No valid content packs discovered.")
        for e in errors:
            print(e)
        return 1

    print(f"Discovered {len(packs)} pack(s): " + ", ".join(f"{name}(prio={prio})" for prio, name, _ in packs))

    records_by_category: dict[str, dict[str, tuple[pathlib.Path, dict[str, Any]]]] = {}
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
            if not isinstance(ver, int) or ver < 1:
                errors.append(f"[CNC-SCHEMA-001] {jf}: missing or invalid schemaVersion={ver!r}")

            rel_parent = jf.relative_to(pdir).parts[0] if len(jf.relative_to(pdir).parts) > 1 else ""
            rec_id = doc.get("id") or jf.stem.split(".")[0]
            records_by_category.setdefault(rel_parent, {})[rec_id] = (jf, doc)

            for field_path, uri in collect_pack_uris(doc):
                if resolve_pack_uri(uri, packs) is None:
                    warnings.append(f"[CNC-REF-404] {jf} ({field_path}): unresolved URI '{uri}'")

    # Cycle detection per category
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

    print(f"Scanned {json_count} JSON files: {len(errors)} error(s), {len(warnings)} warning(s).")
    for w in warnings:
        print("WARN ", w)
    for e in errors:
        print("ERROR", e)

    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
