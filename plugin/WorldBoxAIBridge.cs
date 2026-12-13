using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace WorldBoxAIBridge
{
    [BepInPlugin("com.worldboxaigod.bridge", "WorldBox AI God Bridge", "2.4.0")]
    public class BridgePlugin : BaseUnityPlugin
    {
        private ConfigEntry<int> _cfgPort;
        private ConfigEntry<bool> _cfgRunInBackground;

        private string _listenPrefix;
        private HttpListener _listener;
        private Thread _listenerThread;
        private volatile bool _running;
        private readonly ConcurrentQueue<WorkItem> _mainThreadQueue = new ConcurrentQueue<WorkItem>();

        // ==================== v2.0 Systems State ====================
        private class SquadOrder
        {
            public string Squad = "main";
            public float Ratio = 1.0f;
            public string Action = "attack";
            public int X;
            public int Y;
        }

        private class KingdomPolicy
        {
            public string Kingdom;
            public string Policy = "DEVELOP";
            public string TargetKingdom = "";
            public int TargetX;
            public int TargetY;
            public List<SquadOrder> Squads = new List<SquadOrder>();

            // v2.3 Programmable Country Doctrine.
            public float ConscriptRatio = 0.30f;   // clamped 0.0f..0.60f
            public float RetreatHpPct = 0.25f;     // clamped 0.0f..0.50f
            public int ScoutCount = 2;             // clamped 0..5
            public bool AutoEngageMonsters = true;
        }

        private class HighValueObjective
        {
            public int Id;
            public string Name;
            public string Type; // "relic_altar" | "rich_vein"
            public int X;
            public int Y;
            public string OwnerKingdom = "";
            public string ContestingKingdom = "";
            public int Progress = 0; // 0..100
            public bool Completed = false;
        }

        private readonly Dictionary<string, KingdomPolicy> _kingdomPolicies = new Dictionary<string, KingdomPolicy>(StringComparer.OrdinalIgnoreCase);
        private readonly List<HighValueObjective> _objectives = new List<HighValueObjective>();
        private readonly Dictionary<string, long> _avatars = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _oracles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // ==================== v2.3 Fog of War Overlay State ====================
        private const int FogTexSize = 128;
        private string _fogOverlayKingdom = "";
        private Texture2D _fogTex;
        private byte[] _exploredMask;
        private readonly Dictionary<string, byte[]> _exploredMasks = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private float _nextFogTexUpdate = 0f;
        private static readonly HashSet<string> ThreatAssetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dragon", "ufo", "crabzilla", "demon", "cold_one", "necromancer",
            "cybercore", "greg", "bandit", "skeleton", "zombie"
        };

        private int _nextObjectiveId = 1;
        private float _nextV2TickTime = 0f;
        private readonly System.Random _rng = new System.Random();

        private Type _tConfig;
        private Type _tWorld;
        private Type _tMapBox;
        private Type _tDate;
        private Type _tAssetManager;
        private Type _tActionLibrary;
        private Type _tMeteorite;
        private Type _tWarTypeLibrary;
        private Type _tWarWinner;
        private Type _tScrollWindow;
        private Type _tDBGetter;
        private Type _tWorldLogMsgExt;
        private Type _tUnitProfession;
        private Type _tMapAction;
        private Type _tTileLibrary;

        // v2.4 tile_* terrain painting: cached TileType assets resolved from AssetManager.tiles.
        private readonly Dictionary<string, object> _tileTypeCache = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private class WorkItem
        {
            public Func<JToken> Action;
            public ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public string ResponseJson;
            public int StatusCode = 200;
        }

        private void Awake()
        {
            _cfgPort = Config.Bind("Server", "Port", 19876, "Localhost HTTP port for the AI God bridge.");
            _cfgRunInBackground = Config.Bind("General", "RunInBackground", true, "Keep WorldBox simulating when the window is unfocused.");
            _listenPrefix = "http://127.0.0.1:" + _cfgPort.Value + "/";

            Logger.LogInfo("[WorldBoxAIBridge] Initializing v2.4.0...");
            DontDestroyOnLoad(this.gameObject);
            this.gameObject.hideFlags = HideFlags.HideAndDontSave;
            if (_cfgRunInBackground.Value)
            {
                Application.runInBackground = true;
            }

            ResolveGameTypes();
            StartServer();
            Logger.LogInfo("[WorldBoxAIBridge] HTTP Bridge listening on " + _listenPrefix);
        }

        private void ResolveGameTypes()
        {
            _tConfig = Type.GetType("Config, Assembly-CSharp");
            _tWorld = Type.GetType("World, Assembly-CSharp");
            _tMapBox = Type.GetType("MapBox, Assembly-CSharp");
            _tDate = Type.GetType("Date, Assembly-CSharp");
            _tAssetManager = Type.GetType("AssetManager, Assembly-CSharp");
            _tActionLibrary = Type.GetType("ActionLibrary, Assembly-CSharp");
            _tMeteorite = Type.GetType("Meteorite, Assembly-CSharp");
            _tWarTypeLibrary = Type.GetType("WarTypeLibrary, Assembly-CSharp");
            _tWarWinner = Type.GetType("WarWinner, Assembly-CSharp");
            _tScrollWindow = Type.GetType("ScrollWindow, Assembly-CSharp");
            _tDBGetter = Type.GetType("db.DBGetter, Assembly-CSharp");
            _tWorldLogMsgExt = Type.GetType("WorldLogMessageExtensions, Assembly-CSharp");
            _tUnitProfession = Type.GetType("UnitProfession, Assembly-CSharp");
            _tMapAction = Type.GetType("MapAction, Assembly-CSharp");
            _tTileLibrary = Type.GetType("TileLibrary, Assembly-CSharp");

            if (_tMapBox != null)
                Logger.LogInfo("[WorldBoxAIBridge] Resolved Assembly-CSharp types OK.");
            else
                Logger.LogError("[WorldBoxAIBridge] Failed to resolve MapBox from Assembly-CSharp!");
        }

        private void StartServer()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(_listenPrefix);
                _listener.Start();
                _running = true;
                _listenerThread = new Thread(ListenLoop);
                _listenerThread.IsBackground = true;
                _listenerThread.Start();
            }
            catch (Exception ex)
            {
                Logger.LogError("[WorldBoxAIBridge] Failed to start HTTP server: " + ex);
            }
        }

        private void OnApplicationQuit()
        {
            StopServer();
        }

        private void StopServer()
        {
            _running = false;
            try
            {
                if (_listener != null && _listener.IsListening)
                {
                    _listener.Stop();
                    _listener.Close();
                }
            }
            catch { }
        }

        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    var ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Logger.LogWarning("[WorldBoxAIBridge] Listener error: " + ex.Message);
                }
            }
        }

        private void Update()
        {
            int processed = 0;
            WorkItem item;
            while (processed < 12 && _mainThreadQueue.TryDequeue(out item))
            {
                processed++;
                try
                {
                    var token = item.Action();
                    item.ResponseJson = token.ToString(Formatting.None);
                    item.StatusCode = 200;
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    var err = new JObject(
                        new JProperty("ok", false),
                        new JProperty("error", inner.Message),
                        new JProperty("type", inner.GetType().Name)
                    );
                    item.ResponseJson = err.ToString(Formatting.None);
                    item.StatusCode = 500;
                }
                finally
                {
                    item.Done.Set();
                }
            }

            // v2.0 periodic main-thread tick (every 1.5s, zero LLM tokens)
            if (Time.unscaledTime >= _nextV2TickTime)
            {
                _nextV2TickTime = Time.unscaledTime + 1.5f;
                try
                {
                    TickV2Systems();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("[WorldBoxAIBridge] TickV2Systems error: " + ex.Message);
                }
            }

            // v2.3 fog overlay texture refresh (at most once per 1.0s).
            if (!string.IsNullOrEmpty(_fogOverlayKingdom) && Time.unscaledTime >= _nextFogTexUpdate)
            {
                _nextFogTexUpdate = Time.unscaledTime + 1.0f;
                try
                {
                    UpdateFogOverlayTexture();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("[WorldBoxAIBridge] Fog overlay error: " + ex.Message);
                }
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            string responseJson = "{\"ok\":false,\"error\":\"internal\"}";
            int statusCode = 500;
            try
            {
                var req = ctx.Request;
                string path = (req.Url.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";
                string method = req.HttpMethod.ToUpperInvariant();

                JObject body = new JObject();
                if (method == "POST" || method == "PUT")
                {
                    using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
                    {
                        string raw = reader.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            body = JObject.Parse(raw);
                        }
                    }
                }

                var query = req.QueryString;
                var item = new WorkItem
                {
                    Action = () => Dispatch(method, path, query, body)
                };
                _mainThreadQueue.Enqueue(item);

                if (item.Done.Wait(15000))
                {
                    responseJson = item.ResponseJson;
                    statusCode = item.StatusCode;
                }
                else
                {
                    responseJson = "{\"ok\":false,\"error\":\"main thread timeout\"}";
                    statusCode = 504;
                }
            }
            catch (Exception ex)
            {
                responseJson = new JObject(
                    new JProperty("ok", false),
                    new JProperty("error", ex.Message)
                ).ToString(Formatting.None);
                statusCode = 400;
            }

            try
            {
                byte[] buf = Encoding.UTF8.GetBytes(responseJson);
                ctx.Response.StatusCode = statusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = buf.Length;
                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        private JToken Dispatch(string method, string path, System.Collections.Specialized.NameValueCollection query, JObject body)
        {
            if (_tMapBox == null) ResolveGameTypes();

            if (path == "/api/ping" || path == "/")
                return HandlePing();
            if (path == "/api/world" && method == "GET")
                return HandleWorldOverview();
            if (path == "/api/map_grid" && method == "GET")
            {
                int size = 16;
                int.TryParse(query["size"] ?? "16", out size);
                size = Math.Max(4, Math.Min(48, size));
                return HandleMapGrid(size);
            }
            if (path == "/api/units" && method == "GET")
            {
                string nameFilter = query["name"] ?? "";
                string sortBy = (query["sort"] ?? "kills").ToLowerInvariant();
                int top = 15;
                int.TryParse(query["top"] ?? "15", out top);
                top = Math.Max(1, Math.Min(50, top));
                return HandleUnits(nameFilter, sortBy, top);
            }
            if (path == "/api/logs" && method == "GET")
            {
                int limit = 25;
                int.TryParse(query["limit"] ?? "25", out limit);
                limit = Math.Max(1, Math.Min(100, limit));
                return HandleLogs(limit);
            }
            if (path == "/api/assets" && method == "GET")
                return HandleAssets(query["type"] ?? "powers");
            if (path == "/api/speed" && method == "POST")
                return HandleSpeed(body);
            if (path == "/api/spawn" && method == "POST")
                return HandleSpawn(body);
            if (path == "/api/drop" && method == "POST")
                return HandleDrop(body);
            if (path == "/api/disaster" && method == "POST")
                return HandleDisaster(body);
            if (path == "/api/diplomacy" && method == "POST")
                return HandleDiplomacy(body);
            if (path == "/api/era" && method == "POST")
                return HandleEra(body);
            if (path == "/api/camera" && method == "POST")
                return HandleCamera(body);
            if (path == "/api/world/new" && method == "POST")
                return HandleNewWorld(body);
            if (path == "/api/power" && method == "POST")
                return HandlePower(body);
            if (path == "/api/ui/close" && method == "POST")
                return HandleCloseUI();

            // ==================== v2.0 Endpoints ====================
            if (path == "/api/policy" && method == "GET")
                return HandleGetPolicies();
            if (path == "/api/policy" && method == "POST")
                return HandleSetPolicy(body);
            if (path == "/api/fog_view" && method == "GET")
            {
                string kName = query["kingdom"] ?? "";
                int radius = 180;
                int.TryParse(query["radius"] ?? "180", out radius);
                radius = Math.Max(40, Math.Min(600, radius));
                return HandleFogView(kName, radius);
            }
            if (path == "/api/objectives" && method == "GET")
                return HandleGetObjectives();
            if (path == "/api/objectives" && method == "POST")
                return HandleObjectivesAction(body);
            if (path == "/api/avatar" && method == "GET")
                return HandleGetAvatar(query["king_id"] ?? "", query["kingdom"] ?? "");
            if (path == "/api/avatar" && method == "POST")
                return HandleBindAvatar(body);
            if (path == "/api/oracle" && method == "GET")
                return HandleGetOracle(query["kingdom"] ?? "");
            if (path == "/api/oracle" && method == "POST")
                return HandlePostOracle(body);

            return new JObject(
                new JProperty("ok", false),
                new JProperty("error", "Unknown endpoint: " + method + " " + path)
            );
        }

        // ==================== Reflection Helpers ====================

        private object GetWorld()
        {
            if (_tWorld != null)
            {
                var w = GetPropOrField(_tWorld, null, "world");
                if (w != null) return w;
            }
            if (_tMapBox != null)
            {
                return GetPropOrField(_tMapBox, null, "instance");
            }
            return null;
        }

        private static object GetPropOrField(Type t, object obj, string name)
        {
            if (t == null) return null;
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            var p = t.GetProperty(name, flags);
            if (p != null) return p.GetValue(obj, null);
            var f = t.GetField(name, flags);
            if (f != null) return f.GetValue(obj);
            return null;
        }

        private static object GetMember(object obj, string name)
        {
            if (obj == null) return null;
            return GetPropOrField(obj.GetType(), obj, name);
        }

        private static void SetPropOrField(Type t, object obj, string name, object val)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            var p = t.GetProperty(name, flags);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            var f = t.GetField(name, flags);
            if (f != null) { f.SetValue(obj, val); return; }
        }

        private static object Call(object obj, string methodName, params object[] args)
        {
            if (obj == null) return null;
            return CallType(obj.GetType(), obj, methodName, args);
        }

        private static object CallStatic(Type t, string methodName, params object[] args)
        {
            if (t == null) return null;
            return CallType(t, null, methodName, args);
        }

        private static object CallType(Type t, object obj, string methodName, params object[] args)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            var methods = t.GetMethods(flags).Where(m => m.Name == methodName).ToArray();
            MethodInfo chosen = null;
            foreach (var m in methods)
            {
                var ps = m.GetParameters();
                if (ps.Length == args.Length)
                {
                    bool match = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (args[i] != null && !ps[i].ParameterType.IsAssignableFrom(args[i].GetType()))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) { chosen = m; break; }
                }
            }
            if (chosen == null)
            {
                foreach (var m in methods)
                {
                    var ps = m.GetParameters();
                    int reqCount = ps.Count(p => !p.IsOptional);
                    if (args.Length >= reqCount && args.Length <= ps.Length)
                    {
                        chosen = m;
                        var padded = new object[ps.Length];
                        for (int i = 0; i < ps.Length; i++)
                            padded[i] = i < args.Length ? args[i] : ps[i].DefaultValue;
                        args = padded;
                        break;
                    }
                }
            }
            if (chosen == null)
                throw new MissingMethodException(t.FullName, methodName + " with " + args.Length + " args");
            return chosen.Invoke(obj, args);
        }

        private static string SafeStr(object o) { return o == null ? "" : o.ToString(); }
        private static int SafeInt(object o) { return o == null ? 0 : Convert.ToInt32(o); }
        private static long SafeLong(object o) { return o == null ? 0L : Convert.ToInt64(o); }
        private static double SafeDouble(object o) { return o == null ? 0.0 : Convert.ToDouble(o); }
        private static bool SafeBool(object o) { return o != null && Convert.ToBoolean(o); }

        // WorldBox wildlife factions (dog, scorpion, crab, cow, etc.) are kingdoms too,
        // but they must never be treated as civilizations by objectives or fog of war.
        private bool IsCivilizedKingdom(object k)
        {
            if (k == null) return false;
            if (!SafeBool(Call(k, "isCiv"))) return false;
            return !string.Equals(SafeStr(GetMember(k, "name")), "neutral", StringComparison.OrdinalIgnoreCase);
        }

        private object GetTile(object world, int x, int y)
        {
            int w = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int h = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            x = Math.Max(0, Math.Min(w - 1, x));
            y = Math.Max(0, Math.Min(h - 1, y));
            return Call(world, "GetTile", x, y);
        }

        private bool IsLandTile(object tile)
        {
            if (tile == null) return false;
            var tt = GetMember(tile, "Type");
            if (tt == null) return false;
            bool ground = SafeBool(GetMember(tt, "ground"));
            bool liquid = SafeBool(GetMember(tt, "liquid"));
            bool lava = SafeBool(GetMember(tt, "lava"));
            return ground && !liquid && !lava;
        }

        private object FindNearestLandTile(object world, int cx, int cy, int maxRadius)
        {
            var center = GetTile(world, cx, cy);
            if (IsLandTile(center)) return center;
            int w = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int h = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            for (int r = 1; r <= maxRadius; r += 2)
            {
                for (int dx = -r; dx <= r; dx += Math.Max(1, r / 3))
                {
                    int[] dys = { -r, r };
                    foreach (int dy in dys)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if (nx >= 0 && nx < w && ny >= 0 && ny < h)
                        {
                            var t = GetTile(world, nx, ny);
                            if (IsLandTile(t)) return t;
                        }
                    }
                }
                for (int dy = -r; dy <= r; dy += Math.Max(1, r / 3))
                {
                    int[] dxs = { -r, r };
                    foreach (int dx in dxs)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if (nx >= 0 && nx < w && ny >= 0 && ny < h)
                        {
                            var t = GetTile(world, nx, ny);
                            if (IsLandTile(t)) return t;
                        }
                    }
                }
            }
            return center;
        }

        // ==================== Endpoint Handlers ====================

        private bool IsMapReady(object world)
        {
            if (world == null || _tMapBox == null) return false;
            return SafeInt(GetPropOrField(_tMapBox, null, "width")) > 0 &&
                   SafeInt(GetPropOrField(_tMapBox, null, "height")) > 0;
        }

        private JToken HandlePing()
        {
            var world = GetWorld();
            int width = _tMapBox != null ? SafeInt(GetPropOrField(_tMapBox, null, "width")) : 0;
            int height = _tMapBox != null ? SafeInt(GetPropOrField(_tMapBox, null, "height")) : 0;
            bool loaded = SafeBool(GetPropOrField(_tConfig, null, "game_loaded")) && world != null && width > 0 && height > 0;
            int year = 0, month = 0;
            if (loaded && _tDate != null)
            {
                try { year = SafeInt(CallStatic(_tDate, "getCurrentYear")); } catch { }
                try { month = SafeInt(CallStatic(_tDate, "getCurrentMonth")); } catch { }
            }
            return new JObject(
                new JProperty("ok", true),
                new JProperty("bridge_version", "2.4.0"),
                new JProperty("game", "WorldBox"),
                new JProperty("version", SafeStr(GetPropOrField(_tConfig, null, "versionCodeText"))),
                new JProperty("world_loaded", loaded),
                new JProperty("paused", SafeBool(GetPropOrField(_tConfig, null, "paused"))),
                new JProperty("year", year),
                new JProperty("month", month),
                new JProperty("width", width),
                new JProperty("height", height)
            );
        }

        private JToken HandleWorldOverview()
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded yet"));

            var mapStats = GetMember(world, "map_stats");
            var tsAsset = GetPropOrField(_tConfig, null, "time_scale_asset");
            string speedId = tsAsset != null ? SafeStr(GetMember(tsAsset, "id")) : "";

            int width = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int height = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            int year = SafeInt(CallStatic(_tDate, "getCurrentYear"));
            int month = SafeInt(CallStatic(_tDate, "getCurrentMonth"));

            var kingdomsArr = new JArray();
            var kingdomsMgr = GetMember(world, "kingdoms") as IEnumerable;
            if (kingdomsMgr != null)
            {
                foreach (var k in kingdomsMgr)
                {
                    if (k == null) continue;
                    var ko = new JObject(
                        new JProperty("id", SafeLong(Call(k, "getID"))),
                        new JProperty("name", SafeStr(GetMember(k, "name"))),
                        new JProperty("species", SafeStr(Call(k, "getSpecies"))),
                        new JProperty("population", SafeInt(Call(k, "getPopulationPeople"))),
                        new JProperty("warriors", SafeInt(Call(k, "countTotalWarriors"))),
                        new JProperty("motto", SafeStr(Call(k, "getMotto"))),
                        new JProperty("civilized", IsCivilizedKingdom(k))
                    );

                    var king = GetMember(k, "king");
                    if (king != null) ko["king"] = SafeStr(GetMember(king, "name"));

                    var alliance = Call(k, "getAlliance");
                    if (alliance != null)
                    {
                        ko["alliance_id"] = SafeLong(Call(alliance, "getID"));
                        ko["alliance_name"] = SafeStr(GetMember(alliance, "name"));
                    }

                    int cityCount = 0, sumX = 0, sumY = 0;
                    var kCities = Call(k, "getCities") as IEnumerable;
                    if (kCities != null)
                    {
                        foreach (var c in kCities)
                        {
                            cityCount++;
                            var ct = Call(c, "getTile", false);
                            if (ct != null)
                            {
                                sumX += SafeInt(GetMember(ct, "x"));
                                sumY += SafeInt(GetMember(ct, "y"));
                            }
                        }
                    }
                    ko["cities_count"] = cityCount;
                    if (cityCount > 0)
                    {
                        ko["center_x"] = sumX / cityCount;
                        ko["center_y"] = sumY / cityCount;
                    }

                    var enemiesArr = new JArray();
                    var kWars = Call(k, "getWars", false) as IEnumerable;
                    if (kWars != null)
                    {
                        foreach (var w in kWars)
                        {
                            if (w != null && !SafeBool(Call(w, "hasEnded")))
                                enemiesArr.Add(SafeStr(GetMember(w, "name")));
                        }
                    }
                    ko["active_wars"] = enemiesArr;
                    kingdomsArr.Add(ko);
                }
            }

            var citiesArr = new JArray();
            var citiesMgr = GetMember(world, "cities") as IEnumerable;
            if (citiesMgr != null)
            {
                foreach (var c in citiesMgr)
                {
                    if (c == null) continue;
                    var ct = Call(c, "getTile", false);
                    var ck = GetMember(c, "kingdom");
                    var leader = GetMember(c, "leader");
                    citiesArr.Add(new JObject(
                        new JProperty("id", SafeLong(Call(c, "getID"))),
                        new JProperty("name", SafeStr(GetMember(c, "name"))),
                        new JProperty("kingdom_id", ck != null ? SafeLong(Call(ck, "getID")) : 0L),
                        new JProperty("kingdom_name", ck != null ? SafeStr(GetMember(ck, "name")) : ""),
                        new JProperty("species", SafeStr(Call(c, "getSpecies"))),
                        new JProperty("population", SafeInt(Call(c, "getPopulationPeople"))),
                        new JProperty("food", SafeInt(Call(c, "getTotalFood"))),
                        new JProperty("loyalty", SafeInt(Call(c, "getCachedLoyalty"))),
                        new JProperty("x", ct != null ? SafeInt(GetMember(ct, "x")) : 0),
                        new JProperty("y", ct != null ? SafeInt(GetMember(ct, "y")) : 0),
                        new JProperty("leader", leader != null ? SafeStr(GetMember(leader, "name")) : "")
                    ));
                }
            }

            var warsArr = new JArray();
            var warsMgr = GetMember(world, "wars");
            if (warsMgr != null)
            {
                var activeWars = Call(warsMgr, "getActiveWars") as IEnumerable;
                if (activeWars != null)
                {
                    foreach (var w in activeWars)
                    {
                        if (w == null) continue;
                        var attackers = new JArray();
                        var atks = Call(w, "getAttackers") as IEnumerable;
                        if (atks != null) foreach (var ak in atks) attackers.Add(SafeStr(GetMember(ak, "name")));
                        var defenders = new JArray();
                        var defs = Call(w, "getDefenders") as IEnumerable;
                        if (defs != null) foreach (var dk in defs) defenders.Add(SafeStr(GetMember(dk, "name")));

                        warsArr.Add(new JObject(
                            new JProperty("id", SafeLong(Call(w, "getID"))),
                            new JProperty("name", SafeStr(GetMember(w, "name"))),
                            new JProperty("year_started", SafeInt(Call(w, "getYearStarted"))),
                            new JProperty("duration", SafeInt(Call(w, "getDuration"))),
                            new JProperty("attackers", attackers),
                            new JProperty("defenders", defenders),
                            new JProperty("attackers_warriors", SafeInt(Call(w, "countAttackersWarriors"))),
                            new JProperty("defenders_warriors", SafeInt(Call(w, "countDefendersWarriors")))
                        ));
                    }
                }
            }

            var alliancesArr = new JArray();
            var alliancesMgr = GetMember(world, "alliances") as IEnumerable;
            if (alliancesMgr != null)
            {
                foreach (var a in alliancesMgr)
                {
                    if (a == null) continue;
                    var aKingdoms = new JArray();
                    var kList = GetMember(a, "kingdoms_list") as IEnumerable;
                    if (kList != null) foreach (var ak in kList) aKingdoms.Add(SafeStr(GetMember(ak, "name")));
                    alliancesArr.Add(new JObject(
                        new JProperty("id", SafeLong(Call(a, "getID"))),
                        new JProperty("name", SafeStr(GetMember(a, "name"))),
                        new JProperty("kingdoms", aKingdoms),
                        new JProperty("population", SafeInt(Call(a, "countPopulation"))),
                        new JProperty("warriors", SafeInt(Call(a, "countWarriors")))
                    ));
                }
            }

            int totalUnits = 0;
            var unitsMgr = GetMember(world, "units");
            if (unitsMgr != null)
            {
                var aliveList = GetMember(unitsMgr, "units_only_alive") as ICollection;
                if (aliveList != null) totalUnits = aliveList.Count;
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("world_name", mapStats != null ? SafeStr(GetMember(mapStats, "name")) : ""),
                new JProperty("year", year),
                new JProperty("month", month),
                new JProperty("era", mapStats != null ? SafeStr(GetMember(mapStats, "world_age_id")) : ""),
                new JProperty("era_progress", mapStats != null ? SafeDouble(GetMember(mapStats, "current_age_progress")) : 0.0),
                new JProperty("paused", SafeBool(GetPropOrField(_tConfig, null, "paused"))),
                new JProperty("speed", speedId),
                new JProperty("width", width),
                new JProperty("height", height),
                new JProperty("total_units", totalUnits),
                new JProperty("total_deaths", mapStats != null ? SafeLong(GetMember(mapStats, "deaths")) : 0L),
                new JProperty("kingdoms_created", mapStats != null ? SafeLong(GetMember(mapStats, "kingdomsCreated")) : 0L),
                new JProperty("kingdoms_destroyed", mapStats != null ? SafeLong(GetMember(mapStats, "kingdomsDestroyed")) : 0L),
                new JProperty("kingdoms", kingdomsArr),
                new JProperty("cities", citiesArr),
                new JProperty("wars", warsArr),
                new JProperty("alliances", alliancesArr)
            );
        }

        private JToken HandleUnits(string nameFilter, string sortBy, int top)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            var unitsMgr = GetMember(world, "units") as IEnumerable;
            var rows = new List<JObject>();
            string nf = (nameFilter ?? "").ToLowerInvariant();

            if (unitsMgr != null)
            {
                foreach (var u in unitsMgr)
                {
                    if (u == null) continue;
                    try { if (!SafeBool(Call(u, "isAlive"))) continue; } catch { }
                    string uname = SafeStr(Call(u, "getName"));
                    if (!string.IsNullOrEmpty(nf) && !uname.ToLowerInvariant().Contains(nf))
                        continue;

                    var data = GetMember(u, "data");
                    int kills = data != null ? SafeInt(GetMember(data, "kills")) : 0;
                    string assetId = data != null ? SafeStr(GetMember(data, "asset_id")) : "";
                    int age = SafeInt(Call(u, "getAge"));
                    int level = SafeInt(GetMember(u, "level"));
                    var tile = GetMember(u, "current_tile");
                    var k = GetMember(u, "kingdom");
                    var c = GetMember(u, "city");

                    var traitsArr = new JArray();
                    var traits = Call(u, "getTraits") as IEnumerable;
                    if (traits != null)
                    {
                        foreach (var tr in traits)
                        {
                            string tid = SafeStr(GetMember(tr, "id"));
                            if (!string.IsNullOrEmpty(tid)) traitsArr.Add(tid);
                        }
                    }

                    rows.Add(new JObject(
                        new JProperty("name", uname),
                        new JProperty("species", assetId),
                        new JProperty("kingdom", k != null ? SafeStr(GetMember(k, "name")) : ""),
                        new JProperty("city", c != null ? SafeStr(GetMember(c, "name")) : ""),
                        new JProperty("age", age),
                        new JProperty("level", level),
                        new JProperty("kills", kills),
                        new JProperty("x", tile != null ? SafeInt(GetMember(tile, "x")) : 0),
                        new JProperty("y", tile != null ? SafeInt(GetMember(tile, "y")) : 0),
                        new JProperty("traits", traitsArr)
                    ));
                }
            }

            IEnumerable<JObject> ordered = rows;
            if (sortBy == "age") ordered = rows.OrderByDescending(r => r["age"].Value<int>());
            else if (sortBy == "level") ordered = rows.OrderByDescending(r => r["level"].Value<int>());
            else ordered = rows.OrderByDescending(r => r["kills"].Value<int>()).ThenByDescending(r => r["level"].Value<int>());

            var resultArr = new JArray();
            foreach (var r in ordered.Take(top)) resultArr.Add(r);

            return new JObject(
                new JProperty("ok", true),
                new JProperty("matched", rows.Count),
                new JProperty("units", resultArr)
            );
        }

        private JToken HandleLogs(int limit)
        {
            if (_tDBGetter == null)
                return new JObject(new JProperty("ok", false), new JProperty("error", "DBGetter type not available"));

            var listPool = CallStatic(_tDBGetter, "getWorldLogMessages");
            var arr = new JArray();
            try
            {
                var enumerable = listPool as IEnumerable;
                if (enumerable != null)
                {
                    var items = new List<object>();
                    foreach (var m in enumerable) items.Add(m);
                    int start = Math.Max(0, items.Count - limit);
                    for (int i = items.Count - 1; i >= start; i--)
                    {
                        var m = items[i];
                        string text = "";
                        if (_tWorldLogMsgExt != null)
                        {
                            try { text = SafeStr(CallStatic(_tWorldLogMsgExt, "getFormatedText", m, null)); } catch { }
                        }
                        int ts = SafeInt(GetMember(m, "timestamp"));
                        int year = _tDate != null ? SafeInt(CallStatic(_tDate, "getYear", (double)ts)) : 0;
                        arr.Add(new JObject(
                            new JProperty("year", year),
                            new JProperty("asset_id", SafeStr(GetMember(m, "asset_id"))),
                            new JProperty("text", text),
                            new JProperty("special1", SafeStr(GetMember(m, "special1"))),
                            new JProperty("special2", SafeStr(GetMember(m, "special2")))
                        ));
                    }
                }
            }
            finally
            {
                var disp = listPool as IDisposable;
                if (disp != null) disp.Dispose();
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("count", arr.Count),
                new JProperty("logs", arr)
            );
        }

        private JToken HandleMapGrid(int size)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            int w = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int h = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            var rows = new JArray();
            var landSamples = new JArray();

            for (int gy = size - 1; gy >= 0; gy--)
            {
                var sb = new StringBuilder(size);
                int ty = (int)((gy + 0.5) * h / size);
                for (int gx = 0; gx < size; gx++)
                {
                    int tx = (int)((gx + 0.5) * w / size);
                    var tile = GetTile(world, tx, ty);
                    char ch = '?';
                    if (tile != null)
                    {
                        var tt = GetMember(tile, "Type");
                        bool hasCity = SafeBool(Call(tile, "hasCity"));
                        bool ocean = tt != null && SafeBool(GetMember(tt, "ocean"));
                        bool liquid = tt != null && SafeBool(GetMember(tt, "liquid"));
                        bool lava = tt != null && SafeBool(GetMember(tt, "lava"));
                        bool mountain = tt != null && SafeBool(GetMember(tt, "mountains"));
                        bool ground = tt != null && SafeBool(GetMember(tt, "ground"));

                        if (hasCity) ch = '#';
                        else if (lava) ch = '!';
                        else if (ocean || liquid) ch = '~';
                        else if (mountain) ch = '^';
                        else if (ground)
                        {
                            ch = '.';
                            if (landSamples.Count < 16)
                                landSamples.Add(new JObject(new JProperty("x", tx), new JProperty("y", ty)));
                        }
                        else ch = ',';
                    }
                    sb.Append(ch);
                }
                rows.Add(sb.ToString());
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("width", w),
                new JProperty("height", h),
                new JProperty("grid_size", size),
                new JProperty("legend", "~ water, . land, ^ mountain, # city, ! lava"),
                new JProperty("rows_top_to_bottom", rows),
                new JProperty("land_samples", landSamples)
            );
        }

        private JToken HandleAssets(string type)
        {
            string fieldName = "powers";
            if (type == "drops") fieldName = "drops";
            else if (type == "actors" || type == "units") fieldName = "actor_library";
            else if (type == "eras" || type == "ages") fieldName = "era_library";
            else if (type == "time_scales" || type == "speeds") fieldName = "time_scales";
            else if (type == "biomes") fieldName = "biome_library";
            else if (type == "disasters") fieldName = "disasters";

            var lib = GetPropOrField(_tAssetManager, null, fieldName);
            var list = GetMember(lib, "list") as IEnumerable;
            var ids = new JArray();
            if (list != null)
            {
                foreach (var item in list)
                {
                    string id = SafeStr(GetMember(item, "id"));
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
            }
            return new JObject(
                new JProperty("ok", true),
                new JProperty("type", type),
                new JProperty("count", ids.Count),
                new JProperty("ids", ids)
            );
        }

        private JToken HandleSpeed(JObject body)
        {
            if (body["paused"] != null)
                SetPropOrField(_tConfig, null, "paused", body["paused"].Value<bool>());
            if (body["speed"] != null)
                CallStatic(_tConfig, "setWorldSpeed", body["speed"].Value<string>(), false);

            var tsAsset = GetPropOrField(_tConfig, null, "time_scale_asset");
            return new JObject(
                new JProperty("ok", true),
                new JProperty("paused", SafeBool(GetPropOrField(_tConfig, null, "paused"))),
                new JProperty("speed", tsAsset != null ? SafeStr(GetMember(tsAsset, "id")) : "")
            );
        }

        private JToken HandleSpawn(JObject body)
        {
            var world = GetWorld();
            if (!IsMapReady(world)) return new JObject(new JProperty("ok", false), new JProperty("error", "Map not generated yet"));

            string unitId = body["unit"] != null ? body["unit"].Value<string>() : "human";
            int x = body["x"] != null ? body["x"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            int y = body["y"] != null ? body["y"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            int count = body["count"] != null ? Math.Max(1, Math.Min(100, body["count"].Value<int>())) : 1;
            int spread = body["spread"] != null ? Math.Max(0, Math.Min(30, body["spread"].Value<int>())) : 4;
            bool snapLand = body["snap_land"] == null || body["snap_land"].Value<bool>();

            var baseTile = snapLand ? FindNearestLandTile(world, x, y, 60) : GetTile(world, x, y);
            int bx = SafeInt(GetMember(baseTile, "x"));
            int by = SafeInt(GetMember(baseTile, "y"));

            var unitsMgr = GetMember(world, "units");
            var rng = new System.Random();
            int spawned = 0;
            for (int i = 0; i < count; i++)
            {
                int ox = spread > 0 ? rng.Next(-spread, spread + 1) : 0;
                int oy = spread > 0 ? rng.Next(-spread, spread + 1) : 0;
                var t = GetTile(world, bx + ox, by + oy);
                if (snapLand && !IsLandTile(t)) t = baseTile;
                var actor = Call(unitsMgr, "spawnNewUnit", unitId, t, false, true, 0f, null, false, true);
                if (actor != null) spawned++;
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("unit", unitId),
                new JProperty("spawned", spawned),
                new JProperty("x", bx),
                new JProperty("y", by)
            );
        }

        private JToken HandleDrop(JObject body)
        {
            var world = GetWorld();
            if (!IsMapReady(world)) return new JObject(new JProperty("ok", false), new JProperty("error", "Map not generated yet"));

            string dropId = body["drop"] != null ? body["drop"].Value<string>() : "blessing";
            var dropsLib = GetPropOrField(_tAssetManager, null, "drops");
            if (dropsLib != null && Call(dropsLib, "get", dropId) == null)
            {
                return new JObject(new JProperty("ok", false), new JProperty("error", "Unknown drop: " + dropId));
            }
            int x = body["x"] != null ? body["x"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            int y = body["y"] != null ? body["y"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            int count = body["count"] != null ? Math.Max(1, Math.Min(100, body["count"].Value<int>())) : 10;
            int radius = body["radius"] != null ? Math.Max(0, Math.Min(40, body["radius"].Value<int>())) : 6;

            var dropMgr = GetMember(world, "drop_manager");
            var rng = new System.Random();
            int dropped = 0;
            for (int i = 0; i < count; i++)
            {
                int ox = radius > 0 ? rng.Next(-radius, radius + 1) : 0;
                int oy = radius > 0 ? rng.Next(-radius, radius + 1) : 0;
                var t = GetTile(world, x + ox, y + oy);
                if (t != null)
                {
                    Call(dropMgr, "spawn", t, dropId, 5f, -1f, -1L);
                    dropped++;
                }
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("drop", dropId),
                new JProperty("dropped", dropped),
                new JProperty("x", x),
                new JProperty("y", y)
            );
        }

        private JToken HandleDisaster(JObject body)
        {
            var world = GetWorld();
            if (!IsMapReady(world)) return new JObject(new JProperty("ok", false), new JProperty("error", "Map not generated yet"));

            string type = (body["type"] != null ? body["type"].Value<string>() : "lightning").ToLowerInvariant();
            int x = body["x"] != null ? body["x"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            int y = body["y"] != null ? body["y"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            int count = body["count"] != null ? Math.Max(1, Math.Min(20, body["count"].Value<int>())) : 1;

            var rng = new System.Random();
            for (int i = 0; i < count; i++)
            {
                int ox = count > 1 ? rng.Next(-8, 9) : 0;
                int oy = count > 1 ? rng.Next(-8, 9) : 0;
                var tile = GetTile(world, x + ox, y + oy);
                if (type == "meteor" || type == "meteorite")
                {
                    CallStatic(_tMeteorite, "spawnMeteorite", tile, null);
                }
                else if (type == "nuke" || type == "atomic_bomb")
                {
                    CallStatic(_tActionLibrary, "startNuke", null, tile);
                }
                else if (type == "lightning")
                {
                    CallStatic(_tMapBox, "spawnLightningBig", tile, 0.25f, null);
                }
                else
                {
                    InvokePowerById(world, type, tile);
                }
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("disaster", type),
                new JProperty("count", count),
                new JProperty("x", x),
                new JProperty("y", y)
            );
        }

        private object FindKingdom(object world, JToken key)
        {
            if (key == null) return null;
            string s = key.ToString();
            long id;
            bool isNum = long.TryParse(s, out id);
            var kingdoms = GetMember(world, "kingdoms") as IEnumerable;
            if (kingdoms == null) return null;
            foreach (var k in kingdoms)
            {
                if (k == null) continue;
                if (isNum && SafeLong(Call(k, "getID")) == id) return k;
                if (string.Equals(SafeStr(GetMember(k, "name")), s, StringComparison.OrdinalIgnoreCase)) return k;
            }
            return null;
        }

        private object FindCity(object world, JToken key)
        {
            if (key == null) return null;
            string s = key.ToString();
            long id;
            bool isNum = long.TryParse(s, out id);
            var cities = GetMember(world, "cities") as IEnumerable;
            if (cities == null) return null;
            foreach (var c in cities)
            {
                if (c == null) continue;
                if (isNum && SafeLong(Call(c, "getID")) == id) return c;
                if (string.Equals(SafeStr(GetMember(c, "name")), s, StringComparison.OrdinalIgnoreCase)) return c;
            }
            return null;
        }

        private JToken HandleDiplomacy(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            string action = (body["action"] != null ? body["action"].Value<string>() : "").ToLowerInvariant();
            var diplomacy = GetMember(world, "diplomacy");
            var wars = GetMember(world, "wars");
            var alliances = GetMember(world, "alliances");

            if (action == "war")
            {
                var k1 = FindKingdom(world, body["kingdom1"]);
                var k2 = FindKingdom(world, body["kingdom2"]);
                if (k1 == null || k2 == null) return new JObject(new JProperty("ok", false), new JProperty("error", "Kingdom not found"));
                var warType = GetPropOrField(_tWarTypeLibrary, null, "whisper_of_war") ?? GetPropOrField(_tWarTypeLibrary, null, "normal");
                var war = Call(diplomacy, "startWar", k1, k2, warType, true);
                return new JObject(
                    new JProperty("ok", war != null),
                    new JProperty("action", "war"),
                    new JProperty("war_name", war != null ? SafeStr(GetMember(war, "name")) : "")
                );
            }
            if (action == "total_war")
            {
                var k1 = FindKingdom(world, body["kingdom1"]);
                if (k1 == null) return new JObject(new JProperty("ok", false), new JProperty("error", "Kingdom not found"));
                var warType = GetPropOrField(_tWarTypeLibrary, null, "spite");
                var war = Call(diplomacy, "startTotalWar", k1, warType);
                return new JObject(new JProperty("ok", war != null), new JProperty("action", "total_war"));
            }
            if (action == "peace_all")
            {
                Call(wars, "stopAllWars");
                return new JObject(new JProperty("ok", true), new JProperty("action", "peace_all"));
            }
            if (action == "peace")
            {
                long warId = body["war_id"] != null ? body["war_id"].Value<long>() : 0L;
                var activeWars = Call(wars, "getActiveWars") as IEnumerable;
                object targetWar = null;
                if (activeWars != null)
                {
                    foreach (var w in activeWars)
                    {
                        if (SafeLong(Call(w, "getID")) == warId) { targetWar = w; break; }
                    }
                }
                if (targetWar == null) return new JObject(new JProperty("ok", false), new JProperty("error", "War not found"));
                object peaceEnum = Enum.Parse(_tWarWinner, "Peace");
                Call(wars, "endWar", targetWar, peaceEnum);
                return new JObject(new JProperty("ok", true), new JProperty("action", "peace"), new JProperty("war_id", warId));
            }
            if (action == "alliance")
            {
                var k1 = FindKingdom(world, body["kingdom1"]);
                var k2 = FindKingdom(world, body["kingdom2"]);
                if (k1 == null || k2 == null) return new JObject(new JProperty("ok", false), new JProperty("error", "Kingdom not found"));
                bool ok = SafeBool(Call(alliances, "forceAlliance", k1, k2));
                return new JObject(new JProperty("ok", ok), new JProperty("action", "alliance"));
            }
            if (action == "rebellion")
            {
                var city = FindCity(world, body["city"]);
                if (city == null) return new JObject(new JProperty("ok", false), new JProperty("error", "City not found"));
                var newK = Call(city, "makeOwnKingdom", null, true, false);
                return new JObject(
                    new JProperty("ok", newK != null),
                    new JProperty("action", "rebellion"),
                    new JProperty("new_kingdom", newK != null ? SafeStr(GetMember(newK, "name")) : "")
                );
            }

            return new JObject(new JProperty("ok", false), new JProperty("error", "Unknown diplomacy action: " + action));
        }

        private JToken HandleEra(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            var eraMgr = GetMember(world, "era_manager");
            string eraId = body["era"] != null ? body["era"].Value<string>() : "next";
            if (eraId == "next")
            {
                Call(eraMgr, "startNextAge", 0f);
            }
            else
            {
                var eraLib = GetPropOrField(_tAssetManager, null, "era_library");
                var ageAsset = Call(eraLib, "get", eraId);
                if (ageAsset == null) return new JObject(new JProperty("ok", false), new JProperty("error", "Unknown era: " + eraId));
                Call(eraMgr, "setCurrentAge", ageAsset, true);
            }

            var cur = Call(eraMgr, "getCurrentAge");
            return new JObject(
                new JProperty("ok", true),
                new JProperty("era", cur != null ? SafeStr(GetMember(cur, "id")) : "")
            );
        }

        private JToken HandleCamera(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            var moveCam = GetMember(world, "move_camera");
            if (body["x"] != null && body["y"] != null)
            {
                float x = body["x"].Value<float>();
                float y = body["y"].Value<float>();
                Call(moveCam, "focusOn", new Vector3(x, y, 0f));
            }
            if (body["zoom"] != null)
            {
                float z = body["zoom"].Value<float>();
                Call(moveCam, "setTargetZoom", z);
            }
            return new JObject(new JProperty("ok", true));
        }

        private JToken HandleNewWorld(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            if (body["template"] != null)
                Call(world, "generateMap", body["template"].Value<string>());
            else
                Call(world, "generateNewMap");
            return new JObject(new JProperty("ok", true), new JProperty("message", "Generating new world"));
        }

        private void InvokePowerById(object world, string powerId, object tile)
        {
            var powersLib = GetPropOrField(_tAssetManager, null, "powers");
            var power = Call(powersLib, "get", powerId);
            if (power == null) throw new Exception("Unknown power: " + powerId);

            var clickAction = GetMember(power, "click_action") as Delegate;
            if (clickAction != null)
            {
                clickAction.DynamicInvoke(tile, powerId);
                return;
            }
            var clickPowerAction = GetMember(power, "click_power_action") as Delegate;
            if (clickPowerAction != null)
            {
                clickPowerAction.DynamicInvoke(tile, power);
                return;
            }
            string dropId = SafeStr(GetMember(power, "drop_id"));
            if (!string.IsNullOrEmpty(dropId))
            {
                var dropMgr = GetMember(world, "drop_manager");
                Call(dropMgr, "spawn", tile, dropId, 5f, -1f, -1L);
                return;
            }
            throw new Exception("Power has no direct click_action or drop_id: " + powerId);
        }

        // v2.4: single-object powers should not be stamped across a whole brush disk.
        private static readonly HashSet<string> SingleTargetPowerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clouds", "cloud", "rain", "acid_rain", "lightning", "meteor", "meteorite",
            "nuke", "atomic_bomb", "tornado", "ufo", "dragon", "crabzilla", "demon",
            "cold_one", "necromancer", "grey_goo"
        };

        private static bool IsSingleTargetPower(string powerId)
        {
            if (string.IsNullOrEmpty(powerId)) return false;
            if (SingleTargetPowerIds.Contains(powerId)) return true;
            return powerId.StartsWith("spawn_", StringComparison.OrdinalIgnoreCase);
        }

        // Verified against Assembly-CSharp.dll:
        //   MapAction.terraformMain(WorldTile pTile, TileType pType, bool pSkipTerraform)
        // TileLibrary exposes the concrete TileType assets (mountains, hills, soil_low,
        // soil_high, deep_ocean, shallow_waters, sand, lava0..lava3).
        private static string MapPowerIdToTileTypeId(string powerId)
        {
            if (string.IsNullOrEmpty(powerId)) return "";
            string raw = powerId.Substring("tile_".Length).ToLowerInvariant();
            if (raw == "soil") return "soil_low";
            if (raw == "high_soil" || raw == "soil_high") return "soil_high";
            if (raw == "ocean") return "deep_ocean";
            if (raw == "water" || raw == "shallow_water") return "shallow_waters";
            if (raw == "mountain") return "mountains";
            if (raw == "hill") return "hills";
            return raw;
        }

        private static object TryGetLibraryAsset(object lib, string id)
        {
            if (lib == null || string.IsNullOrEmpty(id)) return null;
            try { return Call(lib, "get", id); }
            catch { return null; }
        }

        private object ResolveTileType(string tileTypeId)
        {
            if (string.IsNullOrEmpty(tileTypeId)) return null;
            object cached;
            if (_tileTypeCache.TryGetValue(tileTypeId, out cached) && cached != null) return cached;

            object result = null;
            object tileLib = GetPropOrField(_tAssetManager, null, "tiles");
            if (tileLib != null)
            {
                result = TryGetLibraryAsset(tileLib, tileTypeId);
                // "lava" is the conceptual power name; the actual assets are lava0..lava3.
                if (result == null && tileTypeId == "lava") result = TryGetLibraryAsset(tileLib, "lava0");
                if (result == null && tileTypeId == "soil") result = TryGetLibraryAsset(tileLib, "soil_low");
            }

            if (result == null && _tTileLibrary != null)
            {
                result = GetStaticTileType(tileTypeId);
                if (result == null && tileTypeId == "lava") result = GetStaticTileType("lava0");
            }

            if (result != null) _tileTypeCache[tileTypeId] = result;
            return result;
        }

        private object GetStaticTileType(string id)
        {
            if (_tTileLibrary == null) return null;
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            try
            {
                var f = _tTileLibrary.GetField(id, flags);
                if (f != null) return f.GetValue(null);
                var p = _tTileLibrary.GetProperty(id, flags);
                if (p != null) return p.GetValue(null, null);
            }
            catch { }
            return null;
        }

        private bool TryTerraformTile(object tile, string tileTypeId)
        {
            if (tile == null || _tMapAction == null) return false;
            object tileType = ResolveTileType(tileTypeId);
            if (tileType == null) return false;
            CallStatic(_tMapAction, "terraformMain", tile, tileType, false);
            return true;
        }

        private JToken HandlePower(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            string powerId = body["power"] != null ? body["power"].Value<string>() : "";
            int x = body["x"] != null ? body["x"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            int y = body["y"] != null ? body["y"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            bool radiusProvided = body["radius"] != null;
            int radius;
            if (radiusProvided)
            {
                radius = Math.Max(0, Math.Min(15, body["radius"].Value<int>()));
            }
            else
            {
                // v2.4: terrain/resource/drop powers paint a disk by default. Single-object
                // spawns (clouds, meteorites, bosses, ...) keep the radius-0 behavior.
                radius = IsSingleTargetPower(powerId) ? 0 : 3;
                if (body["brush"] != null)
                {
                    string brushStr = body["brush"].Value<string>() ?? "";
                    int idx = brushStr.LastIndexOf('_');
                    int parsed;
                    if (idx >= 0 && int.TryParse(brushStr.Substring(idx + 1), out parsed))
                    {
                        radius = Math.Max(0, Math.Min(15, parsed));
                    }
                }
            }

            string tileTypeId = "";
            if (powerId.StartsWith("tile_", StringComparison.OrdinalIgnoreCase))
            {
                tileTypeId = MapPowerIdToTileTypeId(powerId);
                if (string.IsNullOrEmpty(tileTypeId) || ResolveTileType(tileTypeId) == null)
                {
                    return new JObject(
                        new JProperty("ok", false),
                        new JProperty("error", "Unknown tile type for power: " + powerId)
                    );
                }
                if (_tMapAction == null)
                {
                    return new JObject(
                        new JProperty("ok", false),
                        new JProperty("error", "MapAction not resolved; cannot terraform tiles")
                    );
                }
            }

            int affected = 0;
            if (radius <= 0)
            {
                var tile = GetTile(world, x, y);
                if (tile != null)
                {
                    if (tileTypeId.Length > 0)
                    {
                        if (TryTerraformTile(tile, tileTypeId)) affected = 1;
                    }
                    else
                    {
                        InvokePowerById(world, powerId, tile);
                        affected = 1;
                    }
                }
            }
            else
            {
                int r2 = radius * radius;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        if (dx * dx + dy * dy > r2) continue;
                        var t = GetTile(world, x + dx, y + dy);
                        if (t == null) continue;
                        if (tileTypeId.Length > 0)
                        {
                            if (TryTerraformTile(t, tileTypeId)) affected++;
                        }
                        else
                        {
                            InvokePowerById(world, powerId, t);
                            affected++;
                        }
                    }
                }
            }

            var result = new JObject(
                new JProperty("ok", true),
                new JProperty("power", powerId),
                new JProperty("x", x),
                new JProperty("y", y),
                new JProperty("radius", radius),
                new JProperty("affected_tiles", affected)
            );
            if (tileTypeId.Length > 0) result["tile_type"] = tileTypeId;
            return result;
        }

        private JToken HandleCloseUI()
        {
            if (_tScrollWindow != null)
            {
                CallStatic(_tScrollWindow, "hideAllEvent", false);
            }
            bool active = _tScrollWindow != null && SafeBool(CallStatic(_tScrollWindow, "isWindowActive"));
            return new JObject(new JProperty("ok", true), new JProperty("window_active", active));
        }

        // ==================== v2.0 Core Implementations ====================

        private void TickV2Systems()
        {
            var world = GetWorld();
            if (world == null || !IsMapReady(world)) return;
            if (SafeBool(GetPropOrField(_tConfig, null, "paused"))) return;

            TickKingdomPolicies(world);
            TickObjectives(world);
        }

        private void TickKingdomPolicies(object world)
        {
            if (_kingdomPolicies.Count == 0) return;

            var unitsObj = GetMember(world, "units");
            if (!(unitsObj is IEnumerable)) return;

            // Group living warriors by kingdom name, and collect living population plus draft candidates.
            var warriorsByKingdom = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            var populationByKingdom = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var civiliansByKingdom = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in (IEnumerable)unitsObj)
            {
                if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                var k = GetMember(u, "kingdom");
                if (k == null) continue;
                string kName = SafeStr(GetMember(k, "name"));
                if (string.IsNullOrEmpty(kName) || !_kingdomPolicies.ContainsKey(kName)) continue;

                int population;
                populationByKingdom.TryGetValue(kName, out population);
                populationByKingdom[kName] = population + 1;

                bool isWarrior = SafeBool(Call(u, "isWarrior"));
                if (isWarrior)
                {
                    List<object> list;
                    if (!warriorsByKingdom.TryGetValue(kName, out list))
                    {
                        list = new List<object>();
                        warriorsByKingdom[kName] = list;
                    }
                    list.Add(u);
                    continue;
                }

                // Draft pool: adult commoners only. Kings and city leaders are never conscripted.
                if (!SafeBool(Call(u, "isAdult"))) continue;
                if (SafeBool(Call(u, "isKing"))) continue;
                if (SafeBool(GetMember(u, "is_profession_leader"))) continue;

                List<object> civs;
                if (!civiliansByKingdom.TryGetValue(kName, out civs))
                {
                    civs = new List<object>();
                    civiliansByKingdom[kName] = civs;
                }
                civs.Add(u);
            }

            foreach (var kv in _kingdomPolicies)
            {
                var pol = kv.Value;
                if (pol.Policy == "DEVELOP") continue;

                List<object> warriors;
                if (!warriorsByKingdom.TryGetValue(pol.Kingdom, out warriors))
                {
                    warriors = new List<object>();
                    warriorsByKingdom[pol.Kingdom] = warriors;
                }

                int population = 0;
                populationByKingdom.TryGetValue(pol.Kingdom, out population);

                List<object> civilians;
                if (!civiliansByKingdom.TryGetValue(pol.Kingdom, out civilians))
                    civilians = new List<object>();
                if (civilians.Count > 1)
                    civilians.Sort((a, b) => GetActorId(a).CompareTo(GetActorId(b)));

                if (pol.Policy == "MOBILIZE")
                {
                    // v2.3 doctrine: draft until the warrior share reaches ConscriptRatio, up to 3 adults per tick.
                    if (population >= 6 && (float)warriors.Count < (float)population * pol.ConscriptRatio)
                        ConscriptCivilians(civilians, warriors, 3);
                }
                else if (pol.Policy == "SCOUT" && warriors.Count == 0)
                {
                    // Scouting must still work with zero soldiers: press up to ScoutCount civilians as scouts.
                    if (pol.ScoutCount > 0)
                        ConscriptCivilians(civilians, warriors, pol.ScoutCount);
                }

                if (warriors.Count == 0) continue;

                // Sort deterministically by actor hash/id so squad splits remain stable
                warriors.Sort((a, b) => GetActorId(a).CompareTo(GetActorId(b)));

                // v2.3 doctrine: wounded warriors below RetreatHpPct are sent home to heal instead of attacking.
                List<object> combatWarriors = warriors;
                if (pol.RetreatHpPct > 0f)
                {
                    int homeX = 0, homeY = 0;
                    bool homeResolved = false;
                    var ready = new List<object>(warriors.Count);
                    for (int i = 0; i < warriors.Count; i++)
                    {
                        object w = warriors[i];
                        int hp = SafeInt(Call(w, "getHealth"));
                        int maxHp = SafeInt(Call(w, "getMaxHealth"));
                        if (maxHp > 0 && (float)hp / (float)maxHp < pol.RetreatHpPct)
                        {
                            if (!homeResolved)
                            {
                                ResolveKingdomCenter(world, pol.Kingdom, out homeX, out homeY);
                                homeResolved = true;
                            }
                            var homeTile = GetTile(world, homeX, homeY);
                            if (homeTile != null)
                            {
                                DriveSoldierToTile(world, w, homeTile, homeX, homeY);
                                continue;
                            }
                        }
                        ready.Add(w);
                    }
                    combatWarriors = ready;
                }
                if (combatWarriors.Count == 0) continue;

                if (pol.Squads != null && pol.Squads.Count > 0)
                {
                    int total = combatWarriors.Count;
                    int cursor = 0;
                    for (int s = 0; s < pol.Squads.Count && cursor < total; s++)
                    {
                        var sq = pol.Squads[s];
                        int count = (s == pol.Squads.Count - 1)
                            ? (total - cursor)
                            : Math.Max(1, (int)Math.Round(total * Math.Max(0.1f, Math.Min(1.0f, sq.Ratio))));
                        int end = Math.Min(total, cursor + count);
                        var targetTile = GetTile(world, sq.X, sq.Y);
                        if (targetTile != null)
                        {
                            for (int i = cursor; i < end; i++)
                                DriveSoldierToTile(world, combatWarriors[i], targetTile, sq.X, sq.Y);
                        }
                        cursor = end;
                    }
                }
                else
                {
                    int tx = pol.TargetX;
                    int ty = pol.TargetY;
                    if ((tx <= 0 && ty <= 0) && !string.IsNullOrEmpty(pol.TargetKingdom))
                    {
                        ResolveKingdomCenter(world, pol.TargetKingdom, out tx, out ty);
                    }
                    if (pol.Policy == "DEFEND_HOME" || pol.Policy == "MOBILIZE")
                    {
                        ResolveKingdomCenter(world, pol.Kingdom, out tx, out ty);
                    }

                    var targetTile = GetTile(world, tx, ty);
                    if (targetTile == null) continue;

                    // v2.3 doctrine: SCOUT dispatches exactly ScoutCount scouts (0..5).
                    int limit = combatWarriors.Count;
                    if (pol.Policy == "SCOUT")
                    {
                        limit = Math.Min(combatWarriors.Count, Math.Max(0, pol.ScoutCount));
                    }

                    for (int i = 0; i < limit; i++)
                        DriveSoldierToTile(world, combatWarriors[i], targetTile, tx, ty);
                }
            }
        }

        // Converts adult commoners into warriors via the real Actor.setProfession(UnitProfession, bool) API.
        // Returns the number actually promoted, capped at maxCount.
        private int ConscriptCivilians(List<object> civilians, List<object> warriors, int maxCount)
        {
            if (civilians == null || warriors == null || maxCount <= 0) return 0;
            if (_tUnitProfession == null) return 0;

            int added = 0;
            for (int i = 0; i < civilians.Count && added < maxCount; i++)
            {
                object c = civilians[i];
                if (c == null) continue;
                try
                {
                    object warriorProfession = Enum.Parse(_tUnitProfession, "Warrior");
                    Call(c, "setProfession", warriorProfession, true);
                    warriors.Add(c);
                    added++;
                }
                catch { }
            }
            if (added > 0)
                Logger.LogInfo("[WorldBoxAIBridge] Conscripted " + added + " civilian(s) into warriors/scouts.");
            return added;
        }

        private void DriveSoldierToTile(object world, object actor, object targetTile, int tx, int ty)
        {
            try
            {
                if (SafeBool(Call(actor, "isFighting"))) return;

                var curTile = GetMember(actor, "current_tile");
                if (curTile != null)
                {
                    int ax = SafeInt(GetMember(curTile, "x"));
                    int ay = SafeInt(GetMember(curTile, "y"));
                    int dx = ax - tx;
                    int dy = ay - ty;
                    if (dx * dx + dy * dy <= 144) return; // already within 12 tiles
                }

                // Invoke Actor.goTo(WorldTile, bool pPathOnWater, bool pWalkOnBlocks, bool pWalkOnLava, int pLimitPathfindingRegions)
                Call(actor, "goTo", targetTile, true, false, false, 0);
            }
            catch { }
        }

        private long GetActorId(object actor)
        {
            if (actor == null) return 0L;
            var data = GetMember(actor, "data");
            if (data != null)
            {
                var idObj = GetMember(data, "id");
                if (idObj is long) return (long)idObj;
                if (idObj is int) return (int)idObj;
            }
            return actor.GetHashCode();
        }

        private void ResolveKingdomCenter(object world, string kingdomName, out int cx, out int cy)
        {
            cx = SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            cy = SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            var citiesObj = GetMember(world, "cities");
            if (citiesObj is IEnumerable)
            {
                foreach (var c in (IEnumerable)citiesObj)
                {
                    if (c == null) continue;
                    var k = GetMember(c, "kingdom");
                    if (k != null && string.Equals(SafeStr(GetMember(k, "name")), kingdomName, StringComparison.OrdinalIgnoreCase))
                    {
                        var tile = GetMember(c, "getTile") ?? Call(c, "getTile", false);
                        if (tile != null)
                        {
                            cx = SafeInt(GetMember(tile, "x"));
                            cy = SafeInt(GetMember(tile, "y"));
                            return;
                        }
                    }
                }
            }
        }

        private void TickObjectives(object world)
        {
            if (_objectives.Count == 0) return;

            var unitsObj = GetMember(world, "units");
            if (!(unitsObj is IEnumerable)) return;

            foreach (var obj in _objectives)
            {
                if (obj.Completed) continue;

                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var nearbyWarriors = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);

                foreach (var u in (IEnumerable)unitsObj)
                {
                    if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                    var curTile = GetMember(u, "current_tile");
                    if (curTile == null) continue;
                    int ux = SafeInt(GetMember(curTile, "x"));
                    int uy = SafeInt(GetMember(curTile, "y"));
                    int dx = ux - obj.X;
                    int dy = uy - obj.Y;
                    if (dx * dx + dy * dy > 625) continue; // radius 25 tiles

                    var k = GetMember(u, "kingdom");
                    if (!IsCivilizedKingdom(k)) continue;
                    string kName = SafeStr(GetMember(k, "name"));
                    if (string.IsNullOrEmpty(kName)) continue;

                    int c;
                    counts.TryGetValue(kName, out c);
                    counts[kName] = c + 1;

                    List<object> wl;
                    if (!nearbyWarriors.TryGetValue(kName, out wl))
                    {
                        wl = new List<object>();
                        nearbyWarriors[kName] = wl;
                    }
                    wl.Add(u);
                }

                string topKingdom = "";
                int topCount = 0;
                int secondCount = 0;
                foreach (var kv in counts)
                {
                    if (kv.Value > topCount)
                    {
                        secondCount = topCount;
                        topCount = kv.Value;
                        topKingdom = kv.Key;
                    }
                    else if (kv.Value > secondCount)
                    {
                        secondCount = kv.Value;
                    }
                }

                if (!string.IsNullOrEmpty(topKingdom) && topCount > secondCount)
                {
                    if (string.Equals(obj.ContestingKingdom, topKingdom, StringComparison.OrdinalIgnoreCase))
                        obj.Progress = Math.Min(100, obj.Progress + 12);
                    else
                    {
                        obj.ContestingKingdom = topKingdom;
                        obj.Progress = 12;
                    }

                    if (obj.Progress >= 100)
                    {
                        obj.Completed = true;
                        obj.OwnerKingdom = topKingdom;
                        // Grant local real reward: directly add "blessed" trait to capturing units on site (zero DropManager risk)
                        try
                        {
                            List<object> winners;
                            if (nearbyWarriors.TryGetValue(topKingdom, out winners))
                            {
                                for (int wi = 0; wi < winners.Count; wi++)
                                {
                                    Call(winners[wi], "addTrait", "blessed", false);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        private JToken HandleGetPolicies()
        {
            var arr = new JArray();
            foreach (var kv in _kingdomPolicies)
            {
                var p = kv.Value;
                var sqArr = new JArray();
                foreach (var s in p.Squads)
                {
                    sqArr.Add(new JObject(
                        new JProperty("squad", s.Squad),
                        new JProperty("ratio", s.Ratio),
                        new JProperty("action", s.Action),
                        new JProperty("x", s.X),
                        new JProperty("y", s.Y)
                    ));
                }
                arr.Add(new JObject(
                    new JProperty("kingdom", p.Kingdom),
                    new JProperty("policy", p.Policy),
                    new JProperty("target_kingdom", p.TargetKingdom),
                    new JProperty("target_x", p.TargetX),
                    new JProperty("target_y", p.TargetY),
                    new JProperty("squad_orders", sqArr),
                    new JProperty("conscript_ratio", p.ConscriptRatio),
                    new JProperty("retreat_hp_pct", p.RetreatHpPct),
                    new JProperty("scout_count", p.ScoutCount),
                    new JProperty("auto_engage_monsters", p.AutoEngageMonsters)
                ));
            }
            return new JObject(new JProperty("ok", true), new JProperty("policies", arr));
        }

        private JToken HandleSetPolicy(JObject body)
        {
            string kingdom = body["kingdom"] != null ? body["kingdom"].Value<string>() : "";
            string policy = body["policy"] != null ? body["policy"].Value<string>().ToUpperInvariant() : "DEVELOP";
            if (string.IsNullOrEmpty(kingdom))
                return new JObject(new JProperty("ok", false), new JProperty("error", "Missing kingdom"));

            float conscriptRatio = 0.30f;
            if (body["conscript_ratio"] != null)
            {
                try { conscriptRatio = body["conscript_ratio"].Value<float>(); } catch { }
            }
            conscriptRatio = Math.Max(0f, Math.Min(0.60f, conscriptRatio));

            float retreatHpPct = 0.25f;
            if (body["retreat_hp_pct"] != null)
            {
                try { retreatHpPct = body["retreat_hp_pct"].Value<float>(); } catch { }
            }
            retreatHpPct = Math.Max(0f, Math.Min(0.50f, retreatHpPct));

            int scoutCount = 2;
            if (body["scout_count"] != null)
            {
                try { scoutCount = body["scout_count"].Value<int>(); } catch { }
            }
            scoutCount = Math.Max(0, Math.Min(5, scoutCount));

            bool autoEngageMonsters = true;
            if (body["auto_engage_monsters"] != null)
            {
                try { autoEngageMonsters = body["auto_engage_monsters"].Value<bool>(); } catch { }
            }

            var pol = new KingdomPolicy
            {
                Kingdom = kingdom,
                Policy = policy,
                TargetKingdom = body["target_kingdom"] != null ? body["target_kingdom"].Value<string>() : "",
                TargetX = body["target_x"] != null ? body["target_x"].Value<int>() : 0,
                TargetY = body["target_y"] != null ? body["target_y"].Value<int>() : 0,
                ConscriptRatio = conscriptRatio,
                RetreatHpPct = retreatHpPct,
                ScoutCount = scoutCount,
                AutoEngageMonsters = autoEngageMonsters
            };

            var squadsTok = body["squad_orders"] as JArray;
            if (squadsTok != null)
            {
                int maxSq = Math.Min(3, squadsTok.Count);
                for (int i = 0; i < maxSq; i++)
                {
                    var sqObj = squadsTok[i] as JObject;
                    if (sqObj == null) continue;
                    pol.Squads.Add(new SquadOrder
                    {
                        Squad = sqObj["squad"] != null ? sqObj["squad"].Value<string>() : ("squad_" + i),
                        Ratio = sqObj["ratio"] != null ? sqObj["ratio"].Value<float>() : (1.0f / maxSq),
                        Action = sqObj["action"] != null ? sqObj["action"].Value<string>() : "attack",
                        X = sqObj["x"] != null ? sqObj["x"].Value<int>() : pol.TargetX,
                        Y = sqObj["y"] != null ? sqObj["y"].Value<int>() : pol.TargetY
                    });
                }
            }

            _kingdomPolicies[kingdom] = pol;
            return new JObject(
                new JProperty("ok", true),
                new JProperty("kingdom", kingdom),
                new JProperty("policy", policy),
                new JProperty("squad_count", pol.Squads.Count),
                new JProperty("conscript_ratio", pol.ConscriptRatio),
                new JProperty("retreat_hp_pct", pol.RetreatHpPct),
                new JProperty("scout_count", pol.ScoutCount),
                new JProperty("auto_engage_monsters", pol.AutoEngageMonsters)
            );
        }

        private JToken HandleFogView(string kingdomName, int radius)
        {
            var world = GetWorld();
            if (world == null || !IsMapReady(world))
                return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));
            if (string.IsNullOrEmpty(kingdomName))
                return new JObject(new JProperty("ok", false), new JProperty("error", "Missing kingdom query param"));

            int r2 = radius * radius;
            var visionPoints = new List<int[]>();
            int myPop = 0;
            int myWarriors = 0;

            var unitsObj = GetMember(world, "units");
            var allAliveUnits = new List<object>();
            if (unitsObj is IEnumerable)
            {
                foreach (var u in (IEnumerable)unitsObj)
                {
                    if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                    var k = GetMember(u, "kingdom");
                    if (!IsCivilizedKingdom(k)) continue;
                    allAliveUnits.Add(u);
                    if (string.Equals(SafeStr(GetMember(k, "name")), kingdomName, StringComparison.OrdinalIgnoreCase))
                    {
                        myPop++;
                        if (SafeBool(Call(u, "isWarrior"))) myWarriors++;
                        var t = GetMember(u, "current_tile");
                        if (t != null && (visionPoints.Count < 80 || SafeBool(Call(u, "isWarrior"))))
                            visionPoints.Add(new int[] { SafeInt(GetMember(t, "x")), SafeInt(GetMember(t, "y")) });
                    }
                }
            }

            // Visible foreign cities & kingdoms
            var visibleKingdoms = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            var citiesObj = GetMember(world, "cities");
            if (citiesObj is IEnumerable)
            {
                foreach (var c in (IEnumerable)citiesObj)
                {
                    if (c == null) continue;
                    var k = GetMember(c, "kingdom");
                    if (!IsCivilizedKingdom(k)) continue;
                    string kName = SafeStr(GetMember(k, "name"));
                    if (string.IsNullOrEmpty(kName) || string.Equals(kName, kingdomName, StringComparison.OrdinalIgnoreCase)) continue;

                    var tile = Call(c, "getTile", false);
                    if (tile == null) continue;
                    int cx = SafeInt(GetMember(tile, "x"));
                    int cy = SafeInt(GetMember(tile, "y"));

                    if (IsInVision(visionPoints, cx, cy, r2))
                    {
                        if (!visibleKingdoms.ContainsKey(kName))
                        {
                            visibleKingdoms[kName] = new JObject(
                                new JProperty("name", kName),
                                new JProperty("spotted_city_x", cx),
                                new JProperty("spotted_city_y", cy),
                                new JProperty("spotted_units", 0)
                            );
                        }
                    }
                }
            }

            // Count spotted foreign units inside fog radius
            foreach (var u in allAliveUnits)
            {
                var k = GetMember(u, "kingdom");
                if (!IsCivilizedKingdom(k)) continue;
                string kName = SafeStr(GetMember(k, "name"));
                if (string.IsNullOrEmpty(kName) || string.Equals(kName, kingdomName, StringComparison.OrdinalIgnoreCase)) continue;
                var t = GetMember(u, "current_tile");
                if (t == null) continue;
                int ux = SafeInt(GetMember(t, "x"));
                int uy = SafeInt(GetMember(t, "y"));
                if (IsInVision(visionPoints, ux, uy, r2))
                {
                    if (!visibleKingdoms.ContainsKey(kName))
                    {
                        visibleKingdoms[kName] = new JObject(
                            new JProperty("name", kName),
                            new JProperty("spotted_city_x", ux),
                            new JProperty("spotted_city_y", uy),
                            new JProperty("spotted_units", 0)
                        );
                    }
                    visibleKingdoms[kName]["spotted_units"] = visibleKingdoms[kName]["spotted_units"].Value<int>() + 1;
                }
            }

            // Visible high-value objectives
            var visObjs = new JArray();
            foreach (var obj in _objectives)
            {
                if (IsInVision(visionPoints, obj.X, obj.Y, r2))
                {
                    visObjs.Add(new JObject(
                        new JProperty("id", obj.Id),
                        new JProperty("name", obj.Name),
                        new JProperty("type", obj.Type),
                        new JProperty("x", obj.X),
                        new JProperty("y", obj.Y),
                        new JProperty("owner", obj.OwnerKingdom),
                        new JProperty("contesting", obj.ContestingKingdom),
                        new JProperty("progress", obj.Progress),
                        new JProperty("completed", obj.Completed)
                    ));
                }
            }

            var visKArr = new JArray();
            foreach (var kv in visibleKingdoms) visKArr.Add(kv.Value);

            // v2.3 monster/boss threat detection: non-civilized living units inside vision radius.
            var threatsArr = new JArray();
            if (unitsObj is IEnumerable)
            {
                foreach (var u in (IEnumerable)unitsObj)
                {
                    if (threatsArr.Count >= 10) break;
                    if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                    var uk = GetMember(u, "kingdom");
                    if (IsCivilizedKingdom(uk)) continue;
                    string assetId = SafeStr(GetMember(GetMember(u, "asset"), "id"));
                    if (string.IsNullOrEmpty(assetId) || !ThreatAssetIds.Contains(assetId)) continue;
                    var ut = GetMember(u, "current_tile");
                    if (ut == null) continue;
                    int ux = SafeInt(GetMember(ut, "x"));
                    int uy = SafeInt(GetMember(ut, "y"));
                    if (!IsInVision(visionPoints, ux, uy, r2)) continue;
                    threatsArr.Add(new JObject(
                        new JProperty("type", assetId),
                        new JProperty("x", ux),
                        new JProperty("y", uy)
                    ));
                }
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("kingdom", kingdomName),
                new JProperty("radius", radius),
                new JProperty("my_pop", myPop),
                new JProperty("my_warriors", myWarriors),
                new JProperty("visible_kingdoms", visKArr),
                new JProperty("visible_objectives", visObjs),
                new JProperty("visible_threats", threatsArr)
            );
        }

        private static bool IsInVision(List<int[]> points, int x, int y, int r2)
        {
            for (int i = 0; i < points.Count; i++)
            {
                int dx = points[i][0] - x;
                int dy = points[i][1] - y;
                if (dx * dx + dy * dy <= r2) return true;
            }
            return false;
        }

        private JToken HandlePostOracle(JObject body)
        {
            string kingdom = body["kingdom"] != null ? body["kingdom"].Value<string>() : "";
            string message = body["message"] != null ? body["message"].Value<string>() : "";
            if (string.IsNullOrEmpty(kingdom) || string.IsNullOrEmpty(message))
                return new JObject(new JProperty("ok", false), new JProperty("error", "Missing kingdom or message"));

            List<string> messages;
            if (!_oracles.TryGetValue(kingdom, out messages))
            {
                messages = new List<string>();
                _oracles[kingdom] = messages;
            }
            messages.Add(message);
            return new JObject(
                new JProperty("ok", true),
                new JProperty("kingdom", kingdom),
                new JProperty("queued", messages.Count)
            );
        }

        private JToken HandleGetOracle(string kingdom)
        {
            if (string.IsNullOrEmpty(kingdom))
                return new JObject(new JProperty("ok", false), new JProperty("error", "Missing kingdom query param"));

            var arr = new JArray();
            List<string> messages;
            if (_oracles.TryGetValue(kingdom, out messages))
            {
                for (int i = 0; i < messages.Count; i++)
                    arr.Add(messages[i]);
                _oracles.Remove(kingdom);
            }
            return new JObject(
                new JProperty("ok", true),
                new JProperty("messages", arr)
            );
        }

        private JToken HandleGetObjectives()
        {
            var arr = new JArray();
            foreach (var obj in _objectives)
            {
                arr.Add(new JObject(
                    new JProperty("id", obj.Id),
                    new JProperty("name", obj.Name),
                    new JProperty("type", obj.Type),
                    new JProperty("x", obj.X),
                    new JProperty("y", obj.Y),
                    new JProperty("owner", obj.OwnerKingdom),
                    new JProperty("contesting", obj.ContestingKingdom),
                    new JProperty("progress", obj.Progress),
                    new JProperty("completed", obj.Completed)
                ));
            }
            return new JObject(new JProperty("ok", true), new JProperty("objectives", arr));
        }

        private JToken HandleObjectivesAction(JObject body)
        {
            var world = GetWorld();
            if (world == null || !IsMapReady(world))
                return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            string action = body["action"] != null ? body["action"].Value<string>().ToLowerInvariant() : "spawn";
            if (action == "clear")
            {
                _objectives.Clear();
                return new JObject(new JProperty("ok", true), new JProperty("cleared", true));
            }

            int w = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int h = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            int x = body["x"] != null ? body["x"].Value<int>() : -1;
            int y = body["y"] != null ? body["y"].Value<int>() : -1;

            // Find a fair random land tile if x/y not specified.
            if (x < 0 || y < 0)
            {
                // v2.4 fair relic spawning: keep relics away from every living city so
                // they do not repeatedly appear in one kingdom's backyard.
                var cityX = new List<int>();
                var cityY = new List<int>();
                var citiesObj = GetMember(world, "cities") as IEnumerable;
                if (citiesObj != null)
                {
                    foreach (var c in citiesObj)
                    {
                        if (c == null) continue;
                        var ct = Call(c, "getTile", false);
                        if (ct == null) continue;
                        cityX.Add(SafeInt(GetMember(ct, "x")));
                        cityY.Add(SafeInt(GetMember(ct, "y")));
                    }
                }

                int bestX = -1;
                int bestY = -1;
                long bestDistSq = -1L;
                int margin = Math.Min(20, Math.Min(w, h) / 4);
                if (margin < 0) margin = 0;
                int maxXExclusive = Math.Max(margin + 1, w - margin);
                int maxYExclusive = Math.Max(margin + 1, h - margin);

                for (int tries = 0; tries < 80; tries++)
                {
                    int rx = _rng.Next(margin, maxXExclusive);
                    int ry = _rng.Next(margin, maxYExclusive);
                    var tile = GetTile(world, rx, ry);
                    if (!IsLandTile(tile)) continue;

                    long minDistSq = long.MaxValue;
                    for (int i = 0; i < cityX.Count; i++)
                    {
                        long dx = (long)rx - cityX[i];
                        long dy = (long)ry - cityY[i];
                        long d = dx * dx + dy * dy;
                        if (d < minDistSq) minDistSq = d;
                    }

                    if (minDistSq > bestDistSq)
                    {
                        bestDistSq = minDistSq;
                        bestX = rx;
                        bestY = ry;
                    }

                    // Prefer at least 35 tiles (Euclidean) from the closest city.
                    if (cityX.Count == 0 || minDistSq >= 35L * 35L)
                    {
                        bestX = rx;
                        bestY = ry;
                        break;
                    }
                }

                if (bestX >= 0 && bestY >= 0)
                {
                    x = bestX;
                    y = bestY;
                }
                else
                {
                    x = w / 2;
                    y = h / 2;
                }
            }
            if (x < 0 || y < 0) { x = w / 2; y = h / 2; }

            var obj = new HighValueObjective
            {
                Id = _nextObjectiveId++,
                Name = body["name"] != null ? body["name"].Value<string>() : ("远古圣物 #" + (_nextObjectiveId - 1)),
                Type = body["type"] != null ? body["type"].Value<string>() : "relic_altar",
                X = x,
                Y = y
            };
            _objectives.Add(obj);

            return new JObject(
                new JProperty("ok", true),
                new JProperty("id", obj.Id),
                new JProperty("name", obj.Name),
                new JProperty("x", obj.X),
                new JProperty("y", obj.Y)
            );
        }

        private JToken HandleBindAvatar(JObject body)
        {
            var world = GetWorld();
            if (world == null || !IsMapReady(world))
                return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            string kingId = body["king_id"] != null ? body["king_id"].Value<string>() : "";
            string kingdomName = body["kingdom"] != null ? body["kingdom"].Value<string>() : "";
            if (string.IsNullOrEmpty(kingId) || string.IsNullOrEmpty(kingdomName))
                return new JObject(new JProperty("ok", false), new JProperty("error", "Missing king_id or kingdom"));

            object chosen = null;
            var kingdomsObj = GetMember(world, "kingdoms");
            if (kingdomsObj is IEnumerable)
            {
                foreach (var k in (IEnumerable)kingdomsObj)
                {
                    if (k != null && string.Equals(SafeStr(GetMember(k, "name")), kingdomName, StringComparison.OrdinalIgnoreCase))
                    {
                        var kingActor = GetMember(k, "king");
                        if (kingActor != null && SafeBool(Call(kingActor, "isAlive")))
                            chosen = kingActor;
                        break;
                    }
                }
            }

            // Fallback: pick any living unit in that kingdom
            if (chosen == null)
            {
                var unitsObj = GetMember(world, "units");
                if (unitsObj is IEnumerable)
                {
                    foreach (var u in (IEnumerable)unitsObj)
                    {
                        if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                        var k = GetMember(u, "kingdom");
                        if (k != null && string.Equals(SafeStr(GetMember(k, "name")), kingdomName, StringComparison.OrdinalIgnoreCase))
                        {
                            chosen = u;
                            break;
                        }
                    }
                }
            }

            if (chosen == null)
                return new JObject(new JProperty("ok", false), new JProperty("error", "No living unit found in kingdom " + kingdomName));

            long aid = GetActorId(chosen);
            _avatars[kingId] = aid;
            return BuildAvatarStatus(kingId, aid, chosen);
        }

        private JToken HandleGetAvatar(string kingId, string kingdomName)
        {
            var world = GetWorld();
            if (world == null || !IsMapReady(world))
                return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            long aid;
            if (!_avatars.TryGetValue(kingId, out aid))
            {
                return new JObject(
                    new JProperty("ok", true),
                    new JProperty("king_id", kingId),
                    new JProperty("bound", false),
                    new JProperty("alive", false)
                );
            }

            var unitsObj = GetMember(world, "units");
            if (unitsObj is IEnumerable)
            {
                foreach (var u in (IEnumerable)unitsObj)
                {
                    if (u != null && GetActorId(u) == aid && SafeBool(Call(u, "isAlive")))
                        return BuildAvatarStatus(kingId, aid, u);
                }
            }

            return new JObject(
                new JProperty("ok", true),
                new JProperty("king_id", kingId),
                new JProperty("bound", true),
                new JProperty("actor_id", aid),
                new JProperty("alive", false)
            );
        }

        private JToken BuildAvatarStatus(string kingId, long aid, object actor)
        {
            int ax = 0, ay = 0;
            var t = GetMember(actor, "current_tile");
            if (t != null)
            {
                ax = SafeInt(GetMember(t, "x"));
                ay = SafeInt(GetMember(t, "y"));
            }
            var data = GetMember(actor, "data");
            string name = data != null ? SafeStr(GetMember(data, "name")) : "Unknown";
            int kills = data != null ? SafeInt(GetMember(data, "kills")) : 0;
            int hp = SafeInt(Call(actor, "getHealth"));
            return new JObject(
                new JProperty("ok", true),
                new JProperty("king_id", kingId),
                new JProperty("bound", true),
                new JProperty("actor_id", aid),
                new JProperty("alive", true),
                new JProperty("name", name),
                new JProperty("hp", hp),
                new JProperty("kills", kills),
                new JProperty("x", ax),
                new JProperty("y", ay)
            );
        }

        private void UpdateFogOverlayTexture()
        {
            if (string.IsNullOrEmpty(_fogOverlayKingdom)) return;
            var world = GetWorld();
            if (world == null || !IsMapReady(world)) return;

            int mapW = SafeInt(GetPropOrField(_tMapBox, null, "width"));
            int mapH = SafeInt(GetPropOrField(_tMapBox, null, "height"));
            if (mapW <= 0 || mapH <= 0) return;

            if (_fogTex == null)
            {
                _fogTex = new Texture2D(FogTexSize, FogTexSize, TextureFormat.RGBA32, false);
                _fogTex.filterMode = FilterMode.Bilinear;
                _fogTex.wrapMode = TextureWrapMode.Clamp;
            }

            if (!_exploredMasks.TryGetValue(_fogOverlayKingdom, out _exploredMask) ||
                _exploredMask == null || _exploredMask.Length != FogTexSize * FogTexSize)
            {
                _exploredMask = new byte[FogTexSize * FogTexSize];
                _exploredMasks[_fogOverlayKingdom] = _exploredMask;
            }

            // Vision radius matches the Python king's fog query formula (15% of map width, 32..120).
            int visionRadius = Math.Max(32, Math.Min(120, (int)(mapW * 0.15f)));
            int rx = Math.Max(1, (int)Math.Ceiling((double)visionRadius * FogTexSize / mapW));
            int ry = Math.Max(1, (int)Math.Ceiling((double)visionRadius * FogTexSize / mapH));

            var current = new byte[FogTexSize * FogTexSize];
            var seenCenters = new HashSet<int>();

            var unitsObj = GetMember(world, "units");
            if (unitsObj is IEnumerable)
            {
                foreach (var u in (IEnumerable)unitsObj)
                {
                    if (u == null || !SafeBool(Call(u, "isAlive"))) continue;
                    var k = GetMember(u, "kingdom");
                    if (!string.Equals(SafeStr(GetMember(k, "name")), _fogOverlayKingdom, StringComparison.OrdinalIgnoreCase)) continue;
                    var t = GetMember(u, "current_tile");
                    if (t == null) continue;
                    MarkVisionCenter(current, seenCenters,
                        SafeInt(GetMember(t, "x")), SafeInt(GetMember(t, "y")),
                        mapW, mapH, rx, ry);
                }
            }

            var citiesObj = GetMember(world, "cities");
            if (citiesObj is IEnumerable)
            {
                foreach (var c in (IEnumerable)citiesObj)
                {
                    if (c == null) continue;
                    var k = GetMember(c, "kingdom");
                    if (!string.Equals(SafeStr(GetMember(k, "name")), _fogOverlayKingdom, StringComparison.OrdinalIgnoreCase)) continue;
                    var t = Call(c, "getTile", false);
                    if (t == null) continue;
                    MarkVisionCenter(current, seenCenters,
                        SafeInt(GetMember(t, "x")), SafeInt(GetMember(t, "y")),
                        mapW, mapH, rx, ry);
                }
            }

            var pixels = new Color32[FogTexSize * FogTexSize];
            for (int y = 0; y < FogTexSize; y++)
            {
                for (int x = 0; x < FogTexSize; x++)
                {
                    int idx = y * FogTexSize + x;
                    byte alpha;
                    if (current[idx] != 0) alpha = 0;             // currently in vision: fully clear
                    else if (_exploredMask[idx] != 0) alpha = 115; // explored but stale: 0.45
                    else alpha = 209;                              // unexplored: 0.82
                    pixels[idx] = new Color32(0, 0, 0, alpha);
                }
            }

            _fogTex.SetPixels32(pixels);
            _fogTex.Apply(false, false);
        }

        private void MarkVisionCenter(byte[] current, HashSet<int> seenCenters, int wx, int wy,
            int mapW, int mapH, int rx, int ry)
        {
            int cx = (int)((long)wx * FogTexSize / mapW);
            int cy = (int)((long)wy * FogTexSize / mapH);
            if (cx < 0) cx = 0;
            if (cx >= FogTexSize) cx = FogTexSize - 1;
            if (cy < 0) cy = 0;
            if (cy >= FogTexSize) cy = FogTexSize - 1;

            int key = cy * FogTexSize + cx;
            if (!seenCenters.Add(key)) return;

            int x0 = Math.Max(0, cx - rx);
            int x1 = Math.Min(FogTexSize - 1, cx + rx);
            int y0 = Math.Max(0, cy - ry);
            int y1 = Math.Min(FogTexSize - 1, cy + ry);
            long rx2 = (long)rx * rx;
            long ry2 = (long)ry * ry;
            long denom = rx2 * ry2;

            for (int py = y0; py <= y1; py++)
            {
                int dy = py - cy;
                long dyTerm = (long)dy * dy * rx2;
                int row = py * FogTexSize;
                for (int px = x0; px <= x1; px++)
                {
                    int dx = px - cx;
                    if ((long)dx * dx * ry2 + dyTerm > denom) continue;
                    int idx = row + px;
                    current[idx] = 1;
                    if (_exploredMask != null) _exploredMask[idx] = 1;
                }
            }
        }

        // Draws a pure texture overlay: GUI.DrawTexture never consumes mouse events, so map clicks pass through.
        private void DrawFogOverlay()
        {
            if (string.IsNullOrEmpty(_fogOverlayKingdom) || _fogTex == null) return;
            var cam = Camera.main;
            if (cam == null) return;

            int mapW = _tMapBox != null ? SafeInt(GetPropOrField(_tMapBox, null, "width")) : 0;
            int mapH = _tMapBox != null ? SafeInt(GetPropOrField(_tMapBox, null, "height")) : 0;
            if (mapW <= 0 || mapH <= 0) return;

            Vector3 p0 = cam.WorldToScreenPoint(new Vector3(0f, 0f, 0f));
            Vector3 p1 = cam.WorldToScreenPoint(new Vector3((float)mapW, (float)mapH, 0f));
            if (p0.z <= 0f || p1.z <= 0f) return;

            float x0 = p0.x;
            float y0 = (float)Screen.height - p0.y;
            float x1 = p1.x;
            float y1 = (float)Screen.height - p1.y;
            float left = Mathf.Min(x0, x1);
            float top = Mathf.Min(y0, y1);
            float w = Mathf.Abs(x1 - x0);
            float h = Mathf.Abs(y1 - y0);
            if (w < 1f || h < 1f) return;

            var rect = new Rect(left, top, w, h);
            GUI.color = Color.white;
            GUI.DrawTexture(rect, _fogTex, ScaleMode.StretchToFill, true);
        }

        private void DrawFogToolbar()
        {
            float x = 12f;
            float y = 80f;
            bool fullView = string.IsNullOrEmpty(_fogOverlayKingdom);

            if (GUI.Button(new Rect(x, y, 92f, 22f), fullView ? "● 上帝全图" : "上帝全图"))
                _fogOverlayKingdom = "";
            x += 96f;

            foreach (var kv in _kingdomPolicies)
            {
                string name = kv.Key;
                bool active = string.Equals(_fogOverlayKingdom, name, StringComparison.OrdinalIgnoreCase);
                var content = new GUIContent(active ? ("● " + name) : name);
                float bw = Math.Max(70f, GUI.skin.button.CalcSize(content).x + 14f);
                if (x + bw > Screen.width - 8f)
                {
                    x = 12f;
                    y += 25f;
                }
                if (GUI.Button(new Rect(x, y, bw, 22f), content))
                {
                    _fogOverlayKingdom = active ? "" : name;
                    _nextFogTexUpdate = 0f; // refresh immediately on next Update
                }
                x += bw + 4f;
            }
        }

        private void OnGUI()
        {
            GUI.depth = -100;

            DrawFogOverlay();
            DrawFogToolbar();

            if (_objectives.Count == 0) return;
            var cam = Camera.main;
            if (cam == null) return;

            for (int i = 0; i < _objectives.Count; i++)
            {
                var obj = _objectives[i];
                var screenPos = cam.WorldToScreenPoint(new Vector3(obj.X, obj.Y, 0f));
                if (screenPos.z < 0f) continue;

                float sx = screenPos.x;
                float sy = Screen.height - screenPos.y;
                if (sx < -100 || sx > Screen.width + 100 || sy < -50 || sy > Screen.height + 50) continue;

                string label = obj.Completed
                    ? ("[已占领] " + obj.Name + " (" + obj.OwnerKingdom + ")")
                    : ("★ " + obj.Name + " [" + obj.Progress + "%" + (string.IsNullOrEmpty(obj.ContestingKingdom) ? "" : (" " + obj.ContestingKingdom)) + "]");

                var rect = new Rect(sx - 95f, sy - 28f, 190f, 24f);
                GUI.color = obj.Completed ? new Color(0.2f, 0.8f, 0.3f, 0.9f) : new Color(1f, 0.85f, 0.2f, 0.95f);
                GUI.Box(rect, label);
                GUI.color = Color.white;
            }
        }
    }
}
