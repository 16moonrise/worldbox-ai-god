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
    [BepInPlugin("com.worldboxaigod.bridge", "WorldBox AI God Bridge", "1.1.0")]
    public class BridgePlugin : BaseUnityPlugin
    {
        private ConfigEntry<int> _cfgPort;
        private ConfigEntry<bool> _cfgRunInBackground;

        private string _listenPrefix;
        private HttpListener _listener;
        private Thread _listenerThread;
        private volatile bool _running;
        private readonly ConcurrentQueue<WorkItem> _mainThreadQueue = new ConcurrentQueue<WorkItem>();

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

            Logger.LogInfo("[WorldBoxAIBridge] Initializing v1.1.0...");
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
                new JProperty("bridge_version", "1.1.0"),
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
                        new JProperty("motto", SafeStr(Call(k, "getMotto")))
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

        private JToken HandlePower(JObject body)
        {
            var world = GetWorld();
            if (world == null) return new JObject(new JProperty("ok", false), new JProperty("error", "World not loaded"));

            string powerId = body["power"] != null ? body["power"].Value<string>() : "";
            int x = body["x"] != null ? body["x"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "width")) / 2;
            int y = body["y"] != null ? body["y"].Value<int>() : SafeInt(GetPropOrField(_tMapBox, null, "height")) / 2;
            var tile = GetTile(world, x, y);
            InvokePowerById(world, powerId, tile);
            return new JObject(
                new JProperty("ok", true),
                new JProperty("power", powerId),
                new JProperty("x", x),
                new JProperty("y", y)
            );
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
    }
}
