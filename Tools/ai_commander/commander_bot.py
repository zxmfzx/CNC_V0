#!/usr/bin/env python3
"""
Reference External AI Commander for CNC_V0 (connects via TcpJsonlStreamChannel 127.0.0.1:19790).

Supports two modes:
  1. --mode heuristic : Zero-key local tactical commander driven dynamically by MATCH_INIT entityCards.
  2. --mode llm       : Streams battle digests to DeepSeek / Gemini OpenAI-compatible API and emits TACTICAL_INTENT JSONL.
"""
from __future__ import annotations

import argparse
import json
import os
import socket
import sys
import urllib.request
from typing import Any


SYSTEM_PROMPT = (
    "You are an RTS tactical commander playing symmetrically under Fog of War. "
    "Respond ONLY with a single JSON object: "
    '{"thoughtSummary": "...", "commands": [{"commandId": "c1", "seatId": 2, "kind": "ProduceEntity|PlaceStructure|AttackMove|Deploy|SetReflexStance", '
    '"entityIds": [], "defId": "...", "semanticZoneId": "..."}]}'
)


class HeuristicPlanner:
    def __init__(self) -> None:
        self.seq = 0
        self.faction_id: str = ""
        self.topology_zones: list[str] = []
        self.primary_combat_unit_id: str = ""
        self.primary_combat_cost: int = 1000

    def on_match_init(self, payload: dict[str, Any]) -> None:
        self.faction_id = payload.get("factionId", "")
        zones = payload.get("topology", {}).get("namedZones", [])
        self.topology_zones = [z.get("id", "") for z in zones if z.get("id")]

        # Dynamically select primary combat unit from MATCH_INIT entityCards (zero hardcoded unit IDs).
        cards = payload.get("entityCards", [])
        for card in cards:
            if card.get("factionId") != self.faction_id:
                continue
            if card.get("category") in ("Vehicle", "Infantry"):
                role = (card.get("aiCard") or {}).get("role", "")
                if role not in ("BaseBuilder", "Economy"):
                    self.primary_combat_unit_id = card.get("id", "")
                    self.primary_combat_cost = max(100, int(card.get("cost", 800)))
                    break

    def decide(self, seat_id: int, digest: dict[str, Any]) -> dict[str, Any] | None:
        self.seq += 1
        econ = digest.get("economy", {})
        funds = int(econ.get("funds", 0))
        entities = digest.get("observedEntities", [])

        own_units = [e for e in entities if e.get("ownerSeatId") == seat_id and not e.get("isStructure")]

        commands: list[dict[str, Any]] = []
        thought = "Holding tactical posture."

        # 1. Deploy MCV if present
        mcvs = [u for u in own_units if "mcv" in u.get("defId", "").lower()]
        if mcvs:
            commands.append({
                "commandId": f"bot_{self.seq}_deploy",
                "seatId": seat_id,
                "kind": "Deploy",
                "entityIds": [mcvs[0]["entityId"]],
            })
            thought = "Deploying MCV to establish Construction Yard."

        # 2. Produce faction combat unit when affordable
        elif self.primary_combat_unit_id and funds >= self.primary_combat_cost:
            commands.append({
                "commandId": f"bot_{self.seq}_prod",
                "seatId": seat_id,
                "kind": "ProduceEntity",
                "defId": self.primary_combat_unit_id,
            })
            thought = f"Funds={funds}: queueing {self.primary_combat_unit_id}."

        # 3. Push combat squad when >= 2 mobile combat units exist
        combat_ids = [
            u["entityId"]
            for u in own_units
            if "harvester" not in u.get("defId", "").lower() and "miner" not in u.get("defId", "").lower()
        ]
        if len(combat_ids) >= 2:
            target_zone = self.topology_zones[0] if self.topology_zones else "center_pass"
            commands.append({
                "commandId": f"bot_{self.seq}_push",
                "seatId": seat_id,
                "kind": "AttackMove",
                "entityIds": combat_ids,
                "semanticZoneId": target_zone,
            })
            thought += f" Advancing {len(combat_ids)} combat units toward '{target_zone}'."

        if not commands:
            return None
        return {"thoughtSummary": thought, "commands": commands}


def query_llm_endpoint(endpoint: str, model: str, api_key: str, perception_line: str) -> dict[str, Any] | None:
    body = json.dumps({
        "model": model,
        "temperature": 0.2,
        "response_format": {"type": "json_object"},
        "messages": [
            {"role": "system", "content": SYSTEM_PROMPT},
            {"role": "user", "content": perception_line},
        ],
    }).encode("utf-8")

    req = urllib.request.Request(
        endpoint,
        data=body,
        headers={
            "Content-Type": "application/json",
            "Authorization": f"Bearer {api_key}",
        },
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=25) as resp:
        raw = json.loads(resp.read().decode("utf-8"))
    content = raw["choices"][0]["message"]["content"]
    return json.loads(content)


def run_client(host: str, port: int, mode: str, endpoint: str, model: str, api_key: str) -> int:
    planner = HeuristicPlanner()
    print(f"[AI-COMMANDER] Connecting to {host}:{port} (mode={mode})...")
    with socket.create_connection((host, port), timeout=15) as sock:
        sock_file = sock.makefile("rw", encoding="utf-8", newline="\n")
        seq = 0
        for line in sock_file:
            line = line.strip()
            if not line:
                continue
            env = json.loads(line)
            pkt_type = env.get("type")
            seat_id = int(env.get("seatId", 2))
            payload = env.get("payload", {})

            if pkt_type == "MATCH_INIT":
                planner.on_match_init(payload)
                print(
                    f"[AI-COMMANDER] MATCH_INIT received for map={payload.get('mapId')}, "
                    f"faction={planner.faction_id}, unit={planner.primary_combat_unit_id}"
                )
                continue

            if pkt_type not in ("HEARTBEAT_DIGEST", "URGENT_EVENT"):
                continue

            intent = (
                query_llm_endpoint(endpoint, model, api_key, line)
                if mode == "llm"
                else planner.decide(seat_id, payload)
            )
            if intent:
                seq += 1
                out_env = {
                    "schemaVersion": 1,
                    "seq": seq,
                    "type": "TACTICAL_INTENT",
                    "seatId": seat_id,
                    "worldTick": env.get("worldTick", 0),
                    "matchTimeSec": env.get("matchTimeSec", 0.0),
                    "payload": intent,
                }
                sock_file.write(json.dumps(out_env, separators=(",", ":")) + "\n")
                sock_file.flush()
                print(f"[AI-COMMANDER] Sent intent #{seq}: {intent.get('thoughtSummary')}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="CNC External AI Commander")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=19790)
    parser.add_argument("--mode", choices=("heuristic", "llm"), default="heuristic")
    parser.add_argument("--endpoint", default="https://api.deepseek.com/v1/chat/completions")
    parser.add_argument("--model", default="deepseek-chat")
    parser.add_argument("--api-key-env", default="DEEPSEEK_API_KEY")
    parser.add_argument("--self-test", action="store_true", help="Run offline planner self-check and exit")
    args = parser.parse_args()

    if args.self_test:
        p = HeuristicPlanner()
        p.on_match_init({
            "factionId": "faction_soviet",
            "topology": {"namedZones": [{"id": "base_sw"}]},
            "entityCards": [{"id": "unit_soviet_hammer_tank", "factionId": "faction_soviet", "category": "Vehicle", "cost": 1000, "aiCard": {"role": "AntiArmor"}}],
        })
        out = p.decide(2, {"economy": {"funds": 2000}, "observedEntities": [{"entityId": 5, "ownerSeatId": 2, "defId": "unit_allied_mcv", "isStructure": False}]})
        assert out is not None and out["commands"][0]["kind"] == "Deploy"
        print("OK commander_bot.py self-test passed.")
        return 0

    api_key = os.environ.get(args.api_key_env, "")
    return run_client(args.host, args.port, args.mode, args.endpoint, args.model, api_key)


if __name__ == "__main__":
    sys.exit(main())
