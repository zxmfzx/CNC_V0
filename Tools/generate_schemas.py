#!/usr/bin/env python3
"""
Generates complete, nested Draft 2020-12 JSON Schemas in ContentPacks/_schemas/
directly from the authoritative C# [JsonProperty] Spec classes in:
  - Assets/_Engine/Core/Specs/*.cs
  - Assets/_Engine/MapData/MapSpecs.cs

Run this whenever C# Spec classes change to keep all 14 schemas 100% synchronized.
"""
from __future__ import annotations

import json
import pathlib
import re
from typing import Any


ROOT = pathlib.Path(__file__).resolve().parent.parent
SCHEMAS_ROOT = ROOT / "ContentPacks" / "_schemas"
SPEC_SOURCES = [
    ROOT / "Assets/_Engine/Core/Specs/SimulationSpecs.cs",
    ROOT / "Assets/_Engine/Core/Specs/KeybindingsSpec.cs",
    ROOT / "Assets/_Engine/Core/Specs/PresentationSpecs.cs",
    ROOT / "Assets/_Engine/Core/Specs/UiThemeSpecs.cs",
    ROOT / "Assets/_Engine/MapData/MapSpecs.cs",
]

ROOT_SPECS = [
    ("AudioSpec", "audio.schema.json", ["schemaVersion", "id"]),
    ("BiomeSpec", "biome.schema.json", ["schemaVersion", "id"]),
    ("EntitySpec", "entity.schema.json", ["schemaVersion", "id"]),
    ("FactionSpec", "faction.schema.json", ["schemaVersion", "id"]),
    ("FxSpec", "fx.schema.json", ["schemaVersion", "id"]),
    ("GlobalRulesSpec", "global_rules.schema.json", ["schemaVersion", "id"]),
    ("HouseColorPaletteSpec", "house_colors.schema.json", ["schemaVersion", "id"]),
    ("KeybindingsSpec", "keybindings.schema.json", ["schemaVersion", "id"]),
    ("MapSpec", "map.schema.json", ["schemaVersion", "id", "biomeId", "bounds"]),
    ("MaterialSpec", "material.schema.json", ["schemaVersion", "id"]),
    ("ModelSpec", "model.schema.json", ["schemaVersion", "id"]),
    ("StyleSpec", "style.schema.json", ["schemaVersion", "id"]),
    ("UiThemeSpec", "uitheme.schema.json", ["schemaVersion", "id"]),
    ("WeaponSpec", "weapon.schema.json", ["schemaVersion", "id"]),
]

CLASS_RE = re.compile(r"public\s+(?:sealed\s+)?class\s+(\w+)")
PROP_RE = re.compile(
    r'\[JsonProperty\("([^"]+)"\)\]\s*public\s+(.+?)\s+(\w+)\s*\{'
)

# Extra value constraints (enums / consts) aligned with engine contracts
FIELD_OVERRIDES: dict[tuple[str, str], dict[str, Any]] = {
    ("*", "schemaVersion"): {"type": "integer", "const": 1},
    ("EntitySpec", "category"): {
        "type": "string",
        "enum": ["Infantry", "Vehicle", "Aircraft", "Ship", "Naval", "Structure"],
    },
    ("EntityLocomotorSpec", "domain"): {
        "type": "string",
        "enum": ["Land", "Amphibious", "Naval", "Air"],
    },
    ("WeaponSpec", "deliveryType"): {
        "type": "string",
        "enum": ["Instant", "Ballistic", "Hitscan", "Beam", "Missile"],
    },
    ("FxSpec", "kind"): {
        "type": "string",
        "enum": ["ParticleBurst", "Decal", "SplineRoadDecal", "Trail", "Beam"],
    },
    ("KeybindingsSpec", "toolModeBehavior"): {
        "type": "string",
        "enum": ["CursorToggle", "InstantOnSelected"],
    },
    ("UiThemeCardOverlaySpec", "progressMode"): {
        "type": "string",
        "enum": ["RadialClockwise", "VerticalTopDown", "VerticalBottomUp"],
    },
}

BUILTIN_STRUCT_DEFS: dict[str, dict[str, Any]] = {
    "RectF": {
        "type": "object",
        "additionalProperties": False,
        "properties": {
            "minX": {"type": "number"},
            "minZ": {"type": "number"},
            "maxX": {"type": "number"},
            "maxZ": {"type": "number"},
            "MinX": {"type": "number"},
            "MinZ": {"type": "number"},
            "MaxX": {"type": "number"},
            "MaxZ": {"type": "number"},
        },
    }
}


def parse_spec_classes() -> dict[str, list[tuple[str, str, bool]]]:
    """Returns class_name -> list of (json_name, cs_type, has_non_null_initializer)."""
    classes: dict[str, list[tuple[str, str, bool]]] = {}
    for path in SPEC_SOURCES:
        text = path.read_text(encoding="utf-8")
        current_class: str | None = None
        brace_depth = 0
        class_body_depth = 0
        entered_body = False
        for raw_line in text.splitlines():
            line = raw_line.split("//", 1)[0]
            if current_class is None:
                m_cls = CLASS_RE.search(line)
                if m_cls:
                    current_class = m_cls.group(1)
                    classes[current_class] = []
                    entered_body = False
                    if "{" in line:
                        brace_depth += line.count("{") - line.count("}")
                        class_body_depth = brace_depth
                        entered_body = True
                    continue
                brace_depth += line.count("{") - line.count("}")
            else:
                m_prop = PROP_RE.search(line)
                if m_prop:
                    json_name, cs_type, _ = m_prop.groups()
                    after_prop = line[m_prop.end():]
                    has_init = "=" in after_prop and "= null" not in after_prop
                    classes[current_class].append((json_name, cs_type.strip(), has_init))

                opens = line.count("{")
                closes = line.count("}")
                if not entered_body and opens > 0:
                    brace_depth += opens - closes
                    class_body_depth = brace_depth
                    entered_body = True
                else:
                    brace_depth += opens - closes
                    if entered_body and brace_depth < class_body_depth:
                        current_class = None
                        entered_body = False
    return classes


def split_generic_args(arg_str: str) -> list[str]:
    parts: list[str] = []
    depth = 0
    buf: list[str] = []
    for ch in arg_str:
        if ch == "<":
            depth += 1
        elif ch == ">":
            depth -= 1
        elif ch == "," and depth == 0:
            parts.append("".join(buf).strip())
            buf = []
            continue
        buf.append(ch)
    if buf:
        parts.append("".join(buf).strip())
    return parts


def cs_type_to_schema(
    cs_type: str,
    nullable: bool,
    classes: dict[str, list[tuple[str, str, bool]]],
    defs_collector: dict[str, Any],
) -> dict[str, Any]:
    cs_type = cs_type.strip()

    def maybe_nullable(sch: dict[str, Any]) -> dict[str, Any]:
        if not nullable:
            return sch
        if "$ref" in sch:
            return {"anyOf": [sch, {"type": "null"}]}
        if "type" in sch:
            t = sch["type"]
            if isinstance(t, str) and t != "null":
                copy = dict(sch)
                copy["type"] = [t, "null"]
                return copy
        return {"anyOf": [sch, {"type": "null"}]}

    if cs_type == "string":
        return maybe_nullable({"type": "string"})
    if cs_type in ("int", "long"):
        return {"type": "integer"}
    if cs_type in ("float", "double"):
        return {"type": "number"}
    if cs_type == "bool":
        return {"type": "boolean"}

    if cs_type.endswith("[]"):
        elem = cs_type[:-2]
        return maybe_nullable({
            "type": "array",
            "items": cs_type_to_schema(elem, False, classes, defs_collector),
        })

    if cs_type.startswith("List<") and cs_type.endswith(">"):
        inner = cs_type[5:-1]
        return maybe_nullable({
            "type": "array",
            "items": cs_type_to_schema(inner, False, classes, defs_collector),
        })

    if cs_type.startswith("Dictionary<") and cs_type.endswith(">"):
        args = split_generic_args(cs_type[11:-1])
        val_schema = cs_type_to_schema(args[1], False, classes, defs_collector)
        return maybe_nullable({
            "type": "object",
            "additionalProperties": val_schema,
        })

    if cs_type in BUILTIN_STRUCT_DEFS:
        defs_collector[cs_type] = BUILTIN_STRUCT_DEFS[cs_type]
        return maybe_nullable({"$ref": f"#/$defs/{cs_type}"})

    if cs_type in classes:
        if cs_type not in defs_collector:
            # Reserve slot before recursing to avoid infinite cycles
            defs_collector[cs_type] = {}
            defs_collector[cs_type] = build_object_schema(cs_type, classes, defs_collector)
        return maybe_nullable({"$ref": f"#/$defs/{cs_type}"})

    return {"type": ["object", "null"] if nullable else "object"}


def build_object_schema(
    class_name: str,
    classes: dict[str, list[tuple[str, str, bool]]],
    defs_collector: dict[str, Any],
) -> dict[str, Any]:
    props: dict[str, Any] = {}
    for json_name, cs_type, has_init in classes[class_name]:
        if (class_name, json_name) in FIELD_OVERRIDES:
            props[json_name] = dict(FIELD_OVERRIDES[(class_name, json_name)])
            continue
        if ("*", json_name) in FIELD_OVERRIDES:
            props[json_name] = dict(FIELD_OVERRIDES[("*", json_name)])
            continue

        is_ref_type = cs_type not in ("int", "long", "float", "double", "bool")
        nullable = is_ref_type and (not has_init or json_name == "extends")
        props[json_name] = cs_type_to_schema(cs_type, nullable, classes, defs_collector)

    return {
        "type": "object",
        "additionalProperties": False,
        "properties": props,
    }


def main() -> int:
    classes = parse_spec_classes()
    SCHEMAS_ROOT.mkdir(parents=True, exist_ok=True)

    for class_name, filename, required in ROOT_SPECS:
        if class_name not in classes:
            raise RuntimeError(f"Spec class '{class_name}' not found in C# sources.")
        defs: dict[str, Any] = {}
        root_obj = build_object_schema(class_name, classes, defs)
        schema_doc: dict[str, Any] = {
            "$schema": "https://json-schema.org/draft/2020-12/schema",
            "title": f"CNC {class_name}",
            "type": "object",
            "additionalProperties": False,
            "required": required,
            "properties": root_obj["properties"],
        }
        if defs:
            schema_doc["$defs"] = {k: defs[k] for k in sorted(defs.keys())}

        out_path = SCHEMAS_ROOT / filename
        out_path.write_text(json.dumps(schema_doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"Wrote {out_path.name} ({len(root_obj['properties'])} top props, {len(defs)} nested $defs)")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
