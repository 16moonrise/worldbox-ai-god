#!/usr/bin/env python3
"""WorldBox AI God CLI — talks to WorldBoxAIBridge (default: http://127.0.0.1:19876)."""
import argparse
import json
import os
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("WORLDBOX_BRIDGE_URL", "http://127.0.0.1:19876").rstrip("/")


def req(method: str, path: str, body=None, timeout: float = 15.0):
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


def cmd_ping(args):
    print(json.dumps(req("GET", "/api/ping"), ensure_ascii=False, indent=2))


def cmd_world(args):
    res = req("GET", "/api/world")
    if args.json or not res.get("ok"):
        print(json.dumps(res, ensure_ascii=False, indent=2))
        return
    print(
        f"World: {res.get('world_name')} | Year {res.get('year')}, Month {res.get('month')} | "
        f"Era: {res.get('era')} | Speed: {res.get('speed')} | Paused: {res.get('paused')}"
    )
    print(
        f"Map: {res.get('width')}x{res.get('height')} | Alive Units: {res.get('total_units')} | "
        f"Total Deaths: {res.get('total_deaths')} | Kingdoms Created/Destroyed: "
        f"{res.get('kingdoms_created')}/{res.get('kingdoms_destroyed')}"
    )
    kingdoms = res.get("kingdoms", [])
    print(f"\n--- Kingdoms ({len(kingdoms)}) ---")
    for k in sorted(kingdoms, key=lambda x: x.get("population", 0), reverse=True):
        wars = ", ".join(k.get("active_wars", [])) or "peace"
        ally = f" | Alliance: {k['alliance_name']}" if k.get("alliance_name") else ""
        pos = f"({k.get('center_x')},{k.get('center_y')})" if "center_x" in k else "(no city)"
        print(
            f"  [{k['id']}] {k['name']} ({k['species']}) pop={k['population']} army={k['warriors']} "
            f"cities={k['cities_count']} pos={pos} king={k.get('king','-')} wars=[{wars}]{ally}"
        )
    wars = res.get("wars", [])
    if wars:
        print(f"\n--- Active Wars ({len(wars)}) ---")
        for w in wars:
            print(
                f"  [{w['id']}] {w['name']} (dur={w['duration']}y): "
                f"{w['attackers']} ({w['attackers_warriors']}) vs {w['defenders']} ({w['defenders_warriors']})"
            )
    alliances = res.get("alliances", [])
    if alliances:
        print(f"\n--- Alliances ({len(alliances)}) ---")
        for a in alliances:
            print(f"  [{a['id']}] {a['name']}: {a['kingdoms']} (pop={a['population']}, army={a['warriors']})")


def cmd_units(args):
    q = urllib.parse.urlencode({"name": args.name or "", "sort": args.sort, "top": args.top})
    res = req("GET", f"/api/units?{q}")
    if args.json or not res.get("ok"):
        print(json.dumps(res, ensure_ascii=False, indent=2))
        return
    print(f"Matched {res.get('matched', 0)} units (showing top {len(res.get('units', []))}):")
    for u in res.get("units", []):
        traits = ", ".join(u.get("traits", [])[:6])
        print(
            f"  {u['name']} ({u['species']}) | {u['kingdom'] or 'Wild'} / {u['city'] or '-'} | "
            f"age={u['age']} lv={u['level']} kills={u['kills']} pos=({u['x']},{u['y']}) traits=[{traits}]"
        )


def cmd_logs(args):
    res = req("GET", f"/api/logs?limit={args.limit}")
    if args.json or not res.get("ok"):
        print(json.dumps(res, ensure_ascii=False, indent=2))
        return
    print(f"Recent WorldLog ({res.get('count', 0)}):")
    for entry in res.get("logs", []):
        txt = entry.get("text") or f"{entry.get('asset_id')} ({entry.get('special1')}, {entry.get('special2')})"
        print(f"  [Year {entry.get('year')}] {txt}")


def cmd_map(args):
    res = req("GET", f"/api/map_grid?size={args.size}")
    if args.json or not res.get("ok"):
        print(json.dumps(res, ensure_ascii=False, indent=2))
        return
    print(f"Map {res['width']}x{res['height']} ({res['legend']})")
    for row in res["rows_top_to_bottom"]:
        print("  " + row)
    if res.get("land_samples"):
        pts = ", ".join(f"({p['x']},{p['y']})" for p in res["land_samples"][:10])
        print(f"Land sample coords: {pts}")


def cmd_assets(args):
    res = req("GET", f"/api/assets?type={args.type}")
    if args.json or not res.get("ok"):
        print(json.dumps(res, ensure_ascii=False, indent=2))
        return
    ids = res.get("ids", [])
    if args.filter:
        ids = [i for i in ids if args.filter.lower() in i.lower()]
    print(f"Assets ({args.type}, {len(ids)}): " + ", ".join(ids[:120]))


def cmd_speed(args):
    body = {}
    if args.speed:
        body["speed"] = args.speed
    if args.pause:
        body["paused"] = True
    elif args.resume:
        body["paused"] = False
    print(json.dumps(req("POST", "/api/speed", body), ensure_ascii=False))


def cmd_spawn(args):
    body = {"unit": args.unit, "x": args.x, "y": args.y, "count": args.count, "spread": args.spread}
    print(json.dumps(req("POST", "/api/spawn", body), ensure_ascii=False))


def cmd_drop(args):
    body = {"drop": args.drop, "x": args.x, "y": args.y, "count": args.count, "radius": args.radius}
    print(json.dumps(req("POST", "/api/drop", body), ensure_ascii=False))


def cmd_disaster(args):
    body = {"type": args.type, "x": args.x, "y": args.y, "count": args.count}
    print(json.dumps(req("POST", "/api/disaster", body), ensure_ascii=False))


def cmd_diplomacy(args):
    body = {"action": args.action}
    if args.kingdom1:
        body["kingdom1"] = args.kingdom1
    if args.kingdom2:
        body["kingdom2"] = args.kingdom2
    if args.war_id is not None:
        body["war_id"] = args.war_id
    if args.city:
        body["city"] = args.city
    print(json.dumps(req("POST", "/api/diplomacy", body), ensure_ascii=False))


def cmd_era(args):
    print(json.dumps(req("POST", "/api/era", {"era": args.era}), ensure_ascii=False))


def cmd_camera(args):
    body = {}
    if args.x is not None and args.y is not None:
        body["x"] = args.x
        body["y"] = args.y
    if args.zoom is not None:
        body["zoom"] = args.zoom
    print(json.dumps(req("POST", "/api/camera", body), ensure_ascii=False))


def cmd_new_world(args):
    body = {"template": args.template} if args.template else {}
    print(json.dumps(req("POST", "/api/world/new", body), ensure_ascii=False))


def cmd_power(args):
    body = {"power": args.power, "x": args.x, "y": args.y}
    print(json.dumps(req("POST", "/api/power", body), ensure_ascii=False))


def cmd_close_ui(args):
    print(json.dumps(req("POST", "/api/ui/close", {}), ensure_ascii=False))


def main():
    p = argparse.ArgumentParser(description="WorldBox AI God CLI")
    sub = p.add_subparsers(dest="cmd", required=True)

    sub.add_parser("ping").set_defaults(func=cmd_ping)

    s = sub.add_parser("world")
    s.add_argument("--json", action="store_true")
    s.set_defaults(func=cmd_world)

    s = sub.add_parser("units")
    s.add_argument("--name", default="")
    s.add_argument("--sort", choices=["kills", "age", "level"], default="kills")
    s.add_argument("--top", type=int, default=15)
    s.add_argument("--json", action="store_true")
    s.set_defaults(func=cmd_units)

    s = sub.add_parser("logs")
    s.add_argument("--limit", type=int, default=20)
    s.add_argument("--json", action="store_true")
    s.set_defaults(func=cmd_logs)

    s = sub.add_parser("map")
    s.add_argument("--size", type=int, default=16)
    s.add_argument("--json", action="store_true")
    s.set_defaults(func=cmd_map)

    s = sub.add_parser("assets")
    s.add_argument("type", choices=["powers", "drops", "actors", "eras", "time_scales", "biomes", "disasters"])
    s.add_argument("--filter", default="")
    s.add_argument("--json", action="store_true")
    s.set_defaults(func=cmd_assets)

    s = sub.add_parser("speed")
    s.add_argument("speed", nargs="?")
    s.add_argument("--pause", action="store_true")
    s.add_argument("--resume", action="store_true")
    s.set_defaults(func=cmd_speed)

    s = sub.add_parser("spawn")
    s.add_argument("unit")
    s.add_argument("x", type=int)
    s.add_argument("y", type=int)
    s.add_argument("--count", type=int, default=5)
    s.add_argument("--spread", type=int, default=4)
    s.set_defaults(func=cmd_spawn)

    s = sub.add_parser("drop")
    s.add_argument("drop")
    s.add_argument("x", type=int)
    s.add_argument("y", type=int)
    s.add_argument("--count", type=int, default=15)
    s.add_argument("--radius", type=int, default=6)
    s.set_defaults(func=cmd_drop)

    s = sub.add_parser("disaster")
    s.add_argument("type")
    s.add_argument("x", type=int)
    s.add_argument("y", type=int)
    s.add_argument("--count", type=int, default=1)
    s.set_defaults(func=cmd_disaster)

    s = sub.add_parser("diplomacy")
    s.add_argument("action", choices=["war", "total_war", "peace", "peace_all", "alliance", "rebellion"])
    s.add_argument("--k1", dest="kingdom1")
    s.add_argument("--k2", dest="kingdom2")
    s.add_argument("--war-id", type=int)
    s.add_argument("--city")
    s.set_defaults(func=cmd_diplomacy)

    s = sub.add_parser("era")
    s.add_argument("era")
    s.set_defaults(func=cmd_era)

    s = sub.add_parser("camera")
    s.add_argument("x", type=float, nargs="?")
    s.add_argument("y", type=float, nargs="?")
    s.add_argument("--zoom", type=float)
    s.set_defaults(func=cmd_camera)

    s = sub.add_parser("new_world")
    s.add_argument("--template")
    s.set_defaults(func=cmd_new_world)

    s = sub.add_parser("power")
    s.add_argument("power")
    s.add_argument("x", type=int)
    s.add_argument("y", type=int)
    s.set_defaults(func=cmd_power)

    sub.add_parser("close_ui").set_defaults(func=cmd_close_ui)

    args = p.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
