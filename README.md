# WorldBox AI God (`worldbox-ai-god`)

Let any AI agent (Claude, Gemini, GPT, Cursor, Antigravity, etc.) connect directly into **WorldBox - God Simulator** as an autonomous Creator God — observing kingdoms, wars, alliances, heroes, and world logs in real time, and intervening with spawns, blessings, disasters, diplomacy, World Ages, and Crabzilla.

> 让任意 AI 大模型直接深度接入 **WorldBox（世界盒子）** 担任造物主：实时读取王国、城市、战争、联盟、英雄与世界历史日志，并用神力、外交、纪元切换、天灾与蟹斯拉推动文明演化。

---

## Compatibility & Requirements / 版本与环境要求

| Component / 组件 | Tested / Required Version | Notes / 说明 |
|---|---|---|
| **WorldBox** | **v0.51.2** (Build `719`, `0.51.x`) | Unity `2022.3.60f1` (64-bit Mono). Uses reflection for resilience across minor patches. |
| **Mod Loader** | **BepInEx 5.4.23.2 (win_x64)** | Requires `HideManagerGameObject = true` in `BepInEx.cfg` (auto-configured by `install.ps1`). |
| **OS** | Windows 10 / 11 (64-bit) | — |
| **Client (CLI / MCP)** | **Python 3.8+** | Zero external dependencies (standard library only). |
| **Building from source** | Built-in Windows `.NET Framework 4.x csc.exe` | No `.NET SDK` installation required. |

---

## Architecture

```
AI Client (MCP / CLI)
   │  stdio (client/mcp_server.py)  or  CLI (client/god.py)
   ▼
HTTP REST API (http://127.0.0.1:19876)
   │  Main-thread dispatch queue (zero UI hijacking, runs in background)
   ▼
WorldBoxAIBridge.dll (BepInEx 5 plugin inside WorldBox Unity Mono)
```

### Features
- **Zero-dependency Python MCP Server** (`client/mcp_server.py`) — works with Claude Desktop, Cursor, Antigravity, etc., with no `pip install` needed.
- **Ergonomic CLI** (`client/god.py`) — human- & LLM-friendly summaries for world state, ASCII map grid, hero search, and WorldLog history.
- **Non-intrusive BepInEx 5 Plugin** (`plugin/WorldBoxAIBridge.cs`) — pure reflection against `Assembly-CSharp.dll` (tested on WorldBox `0.51.x` / Unity `2022.3`), works even in non-ASCII / Chinese install paths, keeps simulating in the background (`Application.runInBackground = true`), and exposes port & background settings via `BepInEx/config/com.worldboxaigod.bridge.cfg`.

---

## Quick Start (Windows)

### 1. Install BepInEx 5 + Plugin (One Command)

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -GameDir "C:\Program Files (x86)\Steam\steamapps\common\worldbox"
```

What `install.ps1` does:
1. Downloads and extracts **BepInEx 5.4.23.2 (win_x64)** if not already installed.
2. Enables `HideManagerGameObject = true` in `BepInEx\config\BepInEx.cfg` (required so Unity 2022 scene transitions don't unload the HTTP bridge).
3. Compiles `plugin/WorldBoxAIBridge.cs` using Windows' built-in `.NET Framework csc.exe` (no .NET SDK required!) and copies `WorldBoxAIBridge.dll` into `BepInEx\plugins\`.

### 2. Launch WorldBox & Verify

Start `worldbox.exe`, wait for the world to load, then run:

```powershell
python client\god.py ping
python client\god.py close_ui
python client\god.py world
python client\god.py map --size 16
```

### 3. Connect Your AI via MCP

Add to your MCP client config (e.g. Claude Desktop / Cursor / Antigravity):

```json
{
  "mcpServers": {
    "worldbox-ai-god": {
      "command": "python",
      "args": ["C:/path/to/worldbox-ai-god/client/mcp_server.py"]
    }
  }
}
```

---

## CLI & HTTP API Reference

| Action | CLI (`python client/god.py ...`) | HTTP Endpoint |
|---|---|---|
| Health check | `ping` | `GET /api/ping` |
| Macro world state | `world [--json]` | `GET /api/world` |
| ASCII terrain map | `map --size 16` | `GET /api/map_grid?size=16` |
| Search heroes / top units | `units [--name Okhoz] [--sort kills\|age\|level]` | `GET /api/units` |
| World history logs | `logs --limit 20` | `GET /api/logs?limit=20` |
| List valid asset IDs | `assets powers\|drops\|actors\|eras\|time_scales` | `GET /api/assets?type=...` |
| Speed & pause | `speed x5 --resume` / `speed --pause` | `POST /api/speed` |
| Spawn units/bosses | `spawn human 115 220 --count 12` / `spawn crabzilla 128 128 --count 1` | `POST /api/spawn` |
| Drop divine effects | `drop blessing 115 220 --count 15` | `POST /api/drop` |
| Disasters | `disaster meteor 128 128` / `disaster lightning 128 128 --count 5` | `POST /api/disaster` |
| Diplomacy | `diplomacy war --k1 1 --k2 2` / `alliance` / `total_war` / `peace_all` / `rebellion --city ...` | `POST /api/diplomacy` |
| World Age | `era age_chaos` / `era age_ice` / `era age_wonders` | `POST /api/era` |
| Camera focus | `camera 128 128 --zoom 75` | `POST /api/camera` |
| Generate new map | `new_world` | `POST /api/world/new` |
| Close modal popup | `close_ui` | `POST /api/ui/close` |

---

## Configuration

After the first launch, edit `BepInEx\config\com.worldboxaigod.bridge.cfg`:

```ini
[General]
RunInBackground = true

[Server]
Port = 19876
```

If you change the port, set `WORLDBOX_BRIDGE_URL=http://127.0.0.1:<port>` before running `god.py` or `mcp_server.py`.

---

## License

MIT — see [LICENSE](LICENSE). WorldBox game assets and DLLs are **not** included in this repository.
