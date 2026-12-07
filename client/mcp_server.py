#!/usr/bin/env python3
"""
Zero-dependency MCP (Model Context Protocol) stdio server for WorldBox AI God.
Connects any MCP-compatible AI client (Claude Desktop, Cursor, Antigravity, etc.)
to the local WorldBoxAIBridge HTTP server (default: http://127.0.0.1:19876).
"""
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("WORLDBOX_BRIDGE_URL", "http://127.0.0.1:19876").rstrip("/")


def http_req(method: str, path: str, body=None, timeout: float = 15.0):
    url = BASE + path
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    r = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(r, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            return json.loads(raw)
        except Exception:
            return {"ok": False, "error": f"HTTP {e.code}: {raw}"}
    except Exception as e:
        return {"ok": False, "error": str(e)}


TOOLS = [
    {
        "name": "worldbox_get_world",
        "description": "Get macro WorldBox state: year, era, speed, paused, kingdoms, cities, active wars, alliances, population & deaths.",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "worldbox_get_map",
        "description": "Get a coarse ASCII terrain/city map grid and habitable land coordinates.",
        "inputSchema": {
            "type": "object",
            "properties": {"size": {"type": "integer", "default": 16, "description": "Grid dimension (4-48)"}},
        },
    },
    {
        "name": "worldbox_get_units",
        "description": "Search alive heroes/units by name or list top units by kills, age, or level.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Optional substring filter on unit name"},
                "sort": {"type": "string", "enum": ["kills", "age", "level"], "default": "kills"},
                "top": {"type": "integer", "default": 15},
            },
        },
    },
    {
        "name": "worldbox_get_logs",
        "description": "Read recent in-game WorldLog historical events.",
        "inputSchema": {
            "type": "object",
            "properties": {"limit": {"type": "integer", "default": 20}},
        },
    },
    {
        "name": "worldbox_list_assets",
        "description": "List valid WorldBox asset IDs (powers, drops, actors, eras, time_scales, biomes, disasters).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "type": {
                    "type": "string",
                    "enum": ["powers", "drops", "actors", "eras", "time_scales", "biomes", "disasters"],
                }
            },
            "required": ["type"],
        },
    },
    {
        "name": "worldbox_set_speed",
        "description": "Set simulation speed (x1, x2, x3, x5, x10, x20, x40) and/or pause/resume.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "speed": {"type": "string"},
                "paused": {"type": "boolean"},
            },
        },
    },
    {
        "name": "worldbox_spawn",
        "description": "Spawn units (human, elf, orc, dwarf, dragon, demon, necromancer, UFO, crabzilla, etc.) near (x, y).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "unit": {"type": "string"},
                "x": {"type": "integer"},
                "y": {"type": "integer"},
                "count": {"type": "integer", "default": 5},
                "spread": {"type": "integer", "default": 4},
            },
            "required": ["unit", "x", "y"],
        },
    },
    {
        "name": "worldbox_drop",
        "description": "Drop divine effects (blessing, coffee, madness, plague, zombie_infection, rain, fire, etc.) around (x, y).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "drop": {"type": "string"},
                "x": {"type": "integer"},
                "y": {"type": "integer"},
                "count": {"type": "integer", "default": 15},
                "radius": {"type": "integer", "default": 6},
            },
            "required": ["drop", "x", "y"],
        },
    },
    {
        "name": "worldbox_disaster",
        "description": "Trigger disasters (meteor, nuke, lightning, or any GodPower ID) at (x, y).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "type": {"type": "string"},
                "x": {"type": "integer"},
                "y": {"type": "integer"},
                "count": {"type": "integer", "default": 1},
            },
            "required": ["type", "x", "y"],
        },
    },
    {
        "name": "worldbox_diplomacy",
        "description": "Control kingdom diplomacy: war, total_war, peace, peace_all, alliance, or city rebellion.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "action": {"type": "string", "enum": ["war", "total_war", "peace", "peace_all", "alliance", "rebellion"]},
                "kingdom1": {"type": "string", "description": "Kingdom ID or name"},
                "kingdom2": {"type": "string", "description": "Second kingdom ID or name"},
                "war_id": {"type": "integer"},
                "city": {"type": "string", "description": "City ID or name (for rebellion)"},
            },
            "required": ["action"],
        },
    },
    {
        "name": "worldbox_set_era",
        "description": "Change the World Age (age_hope, age_sun, age_dark, age_tears, age_moon, age_chaos, age_wonders, age_ice, age_ash, age_despair, or next).",
        "inputSchema": {
            "type": "object",
            "properties": {"era": {"type": "string"}},
            "required": ["era"],
        },
    },
    {
        "name": "worldbox_camera",
        "description": "Focus the WorldBox camera on (x, y) and/or adjust zoom.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "x": {"type": "number"},
                "y": {"type": "number"},
                "zoom": {"type": "number"},
            },
        },
    },
    {
        "name": "worldbox_new_world",
        "description": "Generate a brand new WorldBox map.",
        "inputSchema": {
            "type": "object",
            "properties": {"template": {"type": "string"}},
        },
    },
    {
        "name": "worldbox_close_ui",
        "description": "Close any active in-game modal/welcome popup window so simulation resumes.",
        "inputSchema": {"type": "object", "properties": {}},
    },
]


def call_tool(name: str, args: dict):
    args = args or {}
    if name == "worldbox_get_world":
        return http_req("GET", "/api/world")
    if name == "worldbox_get_map":
        return http_req("GET", f"/api/map_grid?size={int(args.get('size', 16))}")
    if name == "worldbox_get_units":
        q = urllib.parse.urlencode({
            "name": args.get("name", ""),
            "sort": args.get("sort", "kills"),
            "top": int(args.get("top", 15)),
        })
        return http_req("GET", f"/api/units?{q}")
    if name == "worldbox_get_logs":
        return http_req("GET", f"/api/logs?limit={int(args.get('limit', 20))}")
    if name == "worldbox_list_assets":
        return http_req("GET", f"/api/assets?type={urllib.parse.quote(str(args.get('type', 'powers')))}")
    if name == "worldbox_set_speed":
        return http_req("POST", "/api/speed", args)
    if name == "worldbox_spawn":
        return http_req("POST", "/api/spawn", args)
    if name == "worldbox_drop":
        return http_req("POST", "/api/drop", args)
    if name == "worldbox_disaster":
        return http_req("POST", "/api/disaster", args)
    if name == "worldbox_diplomacy":
        return http_req("POST", "/api/diplomacy", args)
    if name == "worldbox_set_era":
        return http_req("POST", "/api/era", args)
    if name == "worldbox_camera":
        return http_req("POST", "/api/camera", args)
    if name == "worldbox_new_world":
        return http_req("POST", "/api/world/new", args)
    if name == "worldbox_close_ui":
        return http_req("POST", "/api/ui/close", {})
    return {"ok": False, "error": f"Unknown tool: {name}"}


def send(msg: dict):
    sys.stdout.write(json.dumps(msg, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main():
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except Exception:
            continue

        req_id = req.get("id")
        method = req.get("method", "")
        params = req.get("params") or {}

        if method == "initialize":
            send({
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "worldbox-ai-god", "version": "1.1.0"},
                },
            })
        elif method == "notifications/initialized":
            continue
        elif method == "tools/list":
            send({"jsonrpc": "2.0", "id": req_id, "result": {"tools": TOOLS}})
        elif method == "tools/call":
            tname = params.get("name", "")
            targs = params.get("arguments") or {}
            res = call_tool(tname, targs)
            send({
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": [{"type": "text", "text": json.dumps(res, ensure_ascii=False, indent=2)}],
                    "isError": not res.get("ok", True),
                },
            })
        elif req_id is not None:
            send({
                "jsonrpc": "2.0",
                "id": req_id,
                "error": {"code": -32601, "message": f"Method not found: {method}"},
            })


if __name__ == "__main__":
    main()
