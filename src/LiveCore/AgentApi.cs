using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VsLive
{
    /// <summary>
    /// A small HTTP API inside the game, on 127.0.0.1 only, so agents can watch and drive the
    /// running game without screen control. The vs-live MCP server is a thin layer over it.
    /// Coordinates are absolute world coordinates; /player also gives the ones the game shows.
    /// </summary>
    public static partial class AgentApi
    {
        public static int Port { get; private set; }
        // With no secret from the launcher nothing gets in; it never means "no check".
        static readonly string expectedSecret = Checks.ApiSecret.TakeOrCreate(Checks.ApiSecret.GameVariable);
        static Timer tick;   // kept here so the timer is not collected
        static readonly JsonSerializerOptions json = new() { WriteIndented = true };
        static readonly JsonSerializerOptions compileJson = new(JsonSerializerDefaults.Web);

        public static void Start()
        {
            var setting = Environment.GetEnvironmentVariable("VSLIVE_API_PORT");
            var proc = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            bool isClient = proc.Equals("VsLive.Engine", StringComparison.OrdinalIgnoreCase)
                         || proc.Equals("Vintagestory", StringComparison.OrdinalIgnoreCase);
            Port = int.TryParse(setting, out int p) ? p : isClient ? 47800 : 0;
            if (Port <= 0) return;

            TcpListener listener;
            try { listener = new TcpListener(IPAddress.Loopback, Port); listener.Start(); }
            catch (Exception e) { LiveCore.Log($"agent API could not listen on 127.0.0.1:{Port}: {e.Message}"); return; }

            new Thread(() =>
            {
                while (true)
                {
                    try { var c = listener.AcceptTcpClient(); _ = Task.Run(() => Serve(c)); }
                    catch (Exception e) { LiveCore.Log("agent API accept failed: " + e.Message); Thread.Sleep(500); }
                }
            }) { IsBackground = true, Name = "vs-live agent API" }.Start();
            tick = new Timer(_ => { try { GameAccess.Tick(); } catch { } }, null, 500, 500);
            LiveCore.Log($"agent API listening on http://127.0.0.1:{Port}/");
        }

        // ------------------------------------------------------------ HTTP plumbing

        static async Task Serve(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                int status; string type; byte[] body;
                try
                {
                    var (method, target, origins, suppliedSecret, rawBody) = await ReadRequest(stream);
                    foreach (var origin in origins)
                    {
                        if (!IsLoopbackOrigin(origin))
                            throw new ApiError(403, "forbidden: foreign Origin header");
                    }
                    if (!Checks.ApiSecret.Matches(expectedSecret, suppliedSecret))
                        throw new ApiError(401, "unauthorized: invalid or missing X-VsLive-Secret");

                    JsonNode payload = null;
                    if (rawBody.Length > 0) payload = JsonNode.Parse(Encoding.UTF8.GetString(rawBody));
                    var path = target.Split('?')[0].TrimEnd('/');
                    var query = ParseQuery(target);
                    (status, type, body) = await Route(method, path, query, payload);
                }
                catch (ApiError e) { (status, type, body) = Json(e.Status, new { error = e.Message }); }
                catch (Exception e) { (status, type, body) = Json(500, new { error = e.Message }); }

                var head = $"HTTP/1.1 {status} {(status < 400 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(body);
                }
                catch (IOException) { }
            }
        }

        static async Task<(string Method, string Target, List<string> Origins, string SecretHeader, byte[] RawBody)> ReadRequest(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = await stream.ReadAsync(chunk);
                if (n == 0) throw new ApiError(400, "incomplete request");
                buffer.Write(chunk, 0, n);
                headerEnd = IndexOf(buffer.GetBuffer(), (int)buffer.Length, "\r\n\r\n"u8);
                if (buffer.Length > 1_000_000) throw new ApiError(413, "request too large");
            }
            var all = buffer.ToArray();
            var lines = Encoding.ASCII.GetString(all, 0, headerEnd).Split("\r\n");
            var first = lines[0].Split(' ');
            var origins = new List<string>();
            string secretHeader = null;
            int length = 0;
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var key = line[..colon].Trim();
                var val = line[(colon + 1)..].Trim();
                if (key.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                    origins.Add(val);
                else if (key.Equals("X-VsLive-Secret", StringComparison.OrdinalIgnoreCase))
                    secretHeader = val;
                else if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(val, out length) || length < 0 || length > 16_000_000)
                        throw new ApiError(400, "invalid Content-Length");
                }
            }
            var body = new MemoryStream();
            body.Write(all, headerEnd + 4, all.Length - headerEnd - 4);
            while (body.Length < length)
            {
                int n = await stream.ReadAsync(chunk);
                if (n == 0) break;
                body.Write(chunk, 0, n);
            }
            return (first[0].ToUpperInvariant(), first.Length > 1 ? first[1] : "/", origins, secretHeader, body.ToArray());
        }

        static bool IsLoopbackOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return true;
            if (string.Equals(origin.Trim(), "null", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return false;
            var host = uri.Host;
            return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
        }

        static int IndexOf(byte[] data, int length, ReadOnlySpan<byte> pattern) => data.AsSpan(0, length).IndexOf(pattern);

        static Dictionary<string, string> ParseQuery(string target)
        {
            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int i = target.IndexOf('?');
            if (i < 0) return q;
            foreach (var pair in target[(i + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                q[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
            return q;
        }

        static (int, string, byte[]) Json(int status, object value) =>
            (status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, json));

        static (int, string, byte[]) Ok(object value) => Json(200, value);

        // ------------------------------------------------------------ routes

        static async Task<(int, string, byte[])> Route(string method, string path, Dictionary<string, string> q, JsonNode body)
        {
            // a route that is not in Commands.json does not exist.
            var route = Checks.Commands.Find(Checks.Commands.Game, method, path);
            if (route == null)
                return Json(404, new { error = $"no route {method} {path}", routes = Checks.Commands.Help(Checks.Commands.Game) });
            if (Checks.Commands.Refusal(route, body, q.Keys) is string refused) throw new ApiError(400, refused);
            if (method == "POST" && path != "/quit") ModHost.CheckRunning();
            // Refused before it begins: the server's half of it would be done, and done once more by whoever asks again.
            if (route.Player) GameAccess.NotWhileLoading();
            GameAccess.AsPlayer.Value = route.Player;   // and what takes longer is asked again on the game's thread
            switch (route.Name)
            {
                case "GET /status": return Ok(Status());
                case "GET /screenshot":
                    int max = q.TryGetValue("max_width", out var m) && int.TryParse(m, out int mw) ? mw : 1280;
                    return (200, "image/png", await GameAccess.Screenshot(max));
                case "GET /player": return Ok(await GameAccess.OnClient(PlayerInfo));
                case "GET /hotbar": return Ok(await GameAccess.OnServer(sapi =>
                    (ServerPlayer(sapi).InventoryManager.GetOwnInventory(GlobalConstants.hotBarInvClassName)
                        ?? throw new ApiError(409, "the player's hotbar is not ready"))
                        .Select(slot => new { code = slot.Itemstack?.Collectible.Code.ToString(), count = slot.StackSize }).ToArray()));
                case "GET /chat":
                    int count = q.TryGetValue("count", out var c) && int.TryParse(c, out int cn) ? cn : 30;
                    return Ok(GameAccess.RecentChat(count).Select(Line));
                case "POST /command": return Ok(await Command(Str(body, "text"), Int(body, "wait_ms", 1000)));
                case "POST /look": return Ok(await Look(body));
                case "POST /teleport": return Ok(await Teleport(body));
                case "GET /block": return Ok(await GetBlock(new BlockPos(QInt(q, "x"), QInt(q, "y"), QInt(q, "z")),
                    q.GetValueOrDefault("condition_world")));
                case "POST /block": return Ok(await SetBlock(body));
                case "POST /world/move": return Ok(await MovePlaced(body));
                case "POST /block/break": return Ok(await BreakBlock(body));
                case "POST /interact": return Ok(await Interact(body));
                case "POST /craft": return Ok(await Craft(body));
                case "GET /recipes":
                    if (q.TryGetValue("family", out var family))
                    {
                        GameAccess.RequireServer();
                        var ff = q.GetValueOrDefault("file");
                        var of = q.GetValueOrDefault("owner");
                        return Ok(new
                        {
                            server = await GameAccess.OnServer(s => LiveContent.SummarizeSpecialistRecipes(s, family, ff, of)),
                            client = await GameAccess.OnClient(c => LiveContent.SummarizeSpecialistRecipes(c, family, ff, of))
                        });
                    }
                    if (!q.TryGetValue("name", out var file)) throw new ApiError(400, "give a recipe asset name");
                    GameAccess.RequireServer();
                    var recipeName = new AssetLocation(file);
                    int CountRecipes(IWorldAccessor world) => ((Vintagestory.Common.GameMain)world).GridRecipes.Count(r => recipeName.Equals(r.Name));
                    return Ok(new { server = await GameAccess.OnServer(s => CountRecipes(s.World)),
                        client = await GameAccess.OnClient(c => CountRecipes(c.World)) });
                case "POST /world/remove":
                    GameAccess.RequireServer();
                    var removeCodes = (body?["codes"] as JsonArray)?.Select(n => n?.GetValue<string>()).Where(c => c != null).ToHashSet() ?? new HashSet<string>();
                    bool removeMissing = body?["missing"]?.GetValue<bool>() ?? false, dryRun = body?["dry_run"]?.GetValue<bool>() ?? false;
                    if (removeCodes.Count == 0 && !removeMissing) throw new ApiError(400, "give codes [\"domain:code\", ...] or missing: true");
                    return Ok(await RemoveFromWorld(removeCodes, removeMissing, dryRun));
                case "GET /creative":
                    GameAccess.RequireServer();
                    string find = q.TryGetValue("search", out var sv) ? sv : "";
                    return Ok(new
                    {
                        client = await GameAccess.OnClient(capi => CreativeMatches(capi.World.Player.InventoryManager.GetOwnInventory(Vintagestory.API.Config.GlobalConstants.creativeInvClassName), find)),
                        server = await GameAccess.OnServer(sapi => CreativeMatches(ServerPlayer(sapi).InventoryManager.GetOwnInventory(Vintagestory.API.Config.GlobalConstants.creativeInvClassName), find)),
                    });
                case "GET /type":
                    string tc = q.TryGetValue("code", out var cv) ? cv : throw new ApiError(400, "code is required, e.g. livespike:glowcrystal");
                    string wanted = q.TryGetValue("kind", out var tk) ? tk : null;
                    if (wanted is not (null or "" or "entity")) throw new ApiError(400, "kind must be entity, or left out");
                    GameAccess.RequireServer();
                    return Ok(new
                    {
                        server = await GameAccess.OnServer(sapi => TypeInfo(sapi.World, tc, ServerPlayer(sapi), wanted == "entity")),
                        client = await GameAccess.OnClient(capi => TypeInfo(capi.World, tc, capi.World.Player, wanted == "entity")),
                    });
                case "GET /live": return Ok(Live());
                case "POST /compatibility":
                    GameAccess.RequireServer();
                    return Ok(await LiveMod.CheckCompatibility(Int(body, "timeoutSeconds", 150)));
                case "POST /package":
                    GameAccess.RequireServer();
                    return Ok(await LiveMod.PackageSavedAsync(Str(body, "mod")));
                case "GET /compile": return Ok(JsonSerializer.SerializeToElement(LiveMod.CompileStatus(), compileJson));
                case "POST /compile":
                    GameAccess.RequireServer();
                    return Ok(JsonSerializer.SerializeToElement(await LiveMod.CompileAsync(Str(body, "mod")), compileJson));
                case "POST /compile/mode":
                    GameAccess.RequireServer();
                    JoinRecovery.Check();
                    if (body?["applyOnSave"] is not JsonValue value || !value.TryGetValue<bool>(out var mode))
                        throw new ApiError(400, "applyOnSave must be a boolean");
                    LiveMod.ApplyOnSave = mode;
                    return Ok(new { applyOnSave = mode });
                case "GET /failures":
                    int.TryParse(q.GetValueOrDefault("since"), out int since);
                    return Ok(new { last = Failures.Last, failures = Failures.Since(since).Select(f => new { seq = f.Seq, at = f.At.ToString("HH:mm:ss"), what = f.What, error = f.Error, where = f.Where }) });
                case "POST /mod/open": return Ok(await ModHost.Open(Str(body, "mod"), Str(body, "world")));
                case "POST /world/reload": return Ok(ModHost.Reload());
                case "GET /entities":
                    GameAccess.RequireServer();
                    string ec = q.GetValueOrDefault("code");
                    if (q.ContainsKey("condition_world") || q.ContainsKey("condition_id"))
                        return Ok(await CarrierCondition(ec, q.GetValueOrDefault("condition_world"), q.GetValueOrDefault("condition_id")));
                    int entityLimit = 50;
                    if (q.TryGetValue("limit", out var limStr) && !string.IsNullOrWhiteSpace(limStr))
                    {
                        if (!int.TryParse(limStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out entityLimit) || entityLimit < 1)
                            throw new ApiError(400, "limit must be a positive integer");
                        entityLimit = Math.Clamp(entityLimit, 1, 500);
                    }
                    string entityPattern = string.IsNullOrWhiteSpace(ec) ? null : ec.Trim();
                    var carriers = new CarrierView();
                    var serverPage = await GameAccess.OnServer(sapi =>
                    {
                        var uid = GameAccess.Client?.World?.Player?.PlayerUID;
                        var player = uid != null ? sapi.World.PlayerByUid(uid) : sapi.World.AllOnlinePlayers.FirstOrDefault();
                        return Entities(sapi.World.LoadedEntities.Values, entityPattern, entityLimit, player?.Entity?.Pos?.XYZ, carriers.Server);
                    });
                    var clientPage = await GameAccess.OnClient(capi =>
                        Entities(capi.World.LoadedEntities.Values, entityPattern, entityLimit, capi.World?.Player?.Entity?.Pos?.XYZ, carriers.Client));
                    return Ok(new
                    {
                        server = serverPage.Items,
                        client = clientPage.Items,
                        serverTotal = serverPage.Total,
                        clientTotal = clientPage.Total,
                        serverTruncated = serverPage.Total > serverPage.Items.Count,
                        clientTruncated = clientPage.Total > clientPage.Items.Count,
                        limit = entityLimit,
                        sortedBy = serverPage.SortedBy,
                        clientSortedBy = clientPage.SortedBy,
                        placement = q.ContainsKey("placement") ? await GameAccess.OnServer(Placement) : null,
                    });
                case "POST /entity/place": return Ok(await GameAccess.OnServer(sapi => Place(sapi, body)));
                case "POST /entity/spawn": return Ok(await Spawned(body));
                case "POST /entity/respawn": return Ok(await RespawnEntity(body));
                case "POST /entity/remove":
                    long rid = (long)Need(body, "id");
                    return Ok(await GameAccess.OnServer(sapi =>
                    {
                        var e = sapi.World.GetEntityById(rid) ?? throw new ApiError(404, $"no entity {rid}");
                        if (e is EntityPlayer) throw new ApiError(400, "Cannot remove a player entity.");
                        e.Die(EnumDespawnReason.Removed);
                        return new { removed = rid, code = e.Code.ToString() };
                    }));
                case "GET /character": return Ok(await CharacterState());
                case "POST /character/class": return Ok(await SetCharacterClass(body));
                case "GET /sounds": return Ok(await GameAccess.OnClient(capi => ListSounds(capi, q)));
                case "POST /sound/play": return Ok(await PlaySound(body));
                case "POST /particles/spawn": return Ok(await SpawnParticles(body));
                case "GET /shaders": return Ok(await GameAccess.OnClient(_ => ListShaders(q)));
                case "GET /hotkeys": return Ok(await GameAccess.OnClient(ViewportControl.HotKeys));
                case "POST /hotkey": return Ok(await GameAccess.OnClient(capi => TriggerHotkey(capi, Str(body, "code"))));
                case "GET /inventory": return Ok(await PlayerInventoryBoth());
                case "POST /give": return Ok(await GiveItem(body));
                case "POST /item/use": return Ok(await UseItem(body));
                case "GET /viewport": return Ok(await GameAccess.OnClient(ViewportControl.State));
                case "POST /viewport": return Ok(await SetViewport(body));
                case "GET /debug/overlay": return Ok(await GameAccess.OnClient(_ => DebugOverlayRenderer.StateSnapshot()));
                case "POST /debug/overlay": return Ok(await SetDebugOverlay(body));
                case "POST /cost": return Ok(await Costs.Measure(body));
                case "POST /click": return Ok(await DispatchClick(body));
                case "POST /key": return Ok(await DispatchKey(body));
                case "GET /select": return Ok(await GetSelect());
                case "POST /select": return Ok(await SelectTarget(body));
                case "GET /schema": return Ok(await GameAccess.OnServer(sapi => EngineSchema(sapi, q)));
                case "GET /dialogs":
                    bool includeElements = q.TryGetValue("elements", out var elVal) &&
                        (elVal == "1" || string.Equals(elVal, "true", StringComparison.OrdinalIgnoreCase));
                    return Ok(await GameAccess.OnClient(capi => DialogsSnapshot(capi, includeElements)));
                case "GET /worldconfig/customize": return Ok(await GameAccess.OnScreenManager(sm => InspectCustomize(sm, q.GetValueOrDefault("mod"), q.GetValueOrDefault("code"), q.GetValueOrDefault("langKey"))));
                case "POST /worldconfig/customize": return Ok(await CustomizeAction(body));
                case "GET /world/gen": return Ok(await GameAccess.OnServer(sapi => GetWorldGenInfo(sapi, q)));
                case "POST /world/regen": return Ok(await RegenWorldChunks(body));
                case "GET /world/scan":
                    return Ok(await GameAccess.OnServer(sapi => ScanWorldCore(
                        sapi,
                        int.TryParse(q.GetValueOrDefault("cx"), out int scx) ? scx : (int?)null,
                        int.TryParse(q.GetValueOrDefault("cz"), out int scz) ? scz : (int?)null,
                        int.TryParse(q.GetValueOrDefault("radius"), out int srad) ? srad : 2,
                        ParseCodesArg(null, q.GetValueOrDefault("codes")),
                        q.GetValueOrDefault("structure_filter"))));
                case "POST /world/scan":
                    return Ok(await GameAccess.OnServer(sapi => ScanWorldCore(
                        sapi,
                        IntOpt(body, "cx"),
                        IntOpt(body, "cz"),
                        Int(body, "radius", 2),
                        ParseCodesArg(body?["codes"]),
                        Str(body, "structure_filter") ?? Str(body, "structureFilter"))));
                case "GET /world/settings": return Ok(await GameAccess.OnServer(sapi => BuildWorldSettingsSnapshot(sapi, q.GetValueOrDefault("mod"), q.GetValueOrDefault("filter"))));
                case "POST /world/settings": return Ok(await SetWorldSettings(body));
                case "GET /world/environment": return Ok(await GameAccess.OnServer(BuildEnvironmentSnapshot));
                case "POST /world/environment": return Ok(await SetWorldEnvironment(body));
                case "POST /dialogs/close": return Ok(await GameAccess.OnClient(capi =>
                {
                    // Closes windows such as the character, inventory or escape menu; HUD elements stay.
                    var closed = new List<string>();
                    foreach (var g in capi.Gui.OpenedGuis.Where(g => g.DialogType == Vintagestory.API.Client.EnumDialogType.Dialog).ToList())
                        if (g.TryClose()) closed.Add(g.DebugName);
                    return new { closed };
                }, waitMs: 30000));
                case "POST /quit":
                    if (body?["process"] != null && Int(body, "process", -1) != Environment.ProcessId)
                        throw new ApiError(409, "The game process changed. Stop was refused.");
                    ModHost.Stop();
                    return Ok(new { closing = true, note = "the game saves the world and exits" });
                default: throw new ApiError(500, $"{route.Name} is in Commands.json but has no handler");
            }
        }

        static object Status()
        {
            var capi = GameAccess.Client;
            var sapi = GameAccess.Server;
            string phase = GameAccess.IsLeaving ? "loading" : capi == null ? (sapi != null ? "server only" : GameAccess.ClientWorld != null ? "no world" : "starting") : GameAccess.InWorld ? "in world" : "loading";
            string world = null;
            try { world = sapi?.WorldManager?.SaveGame?.WorldName; } catch { }
            bool? paused = null;
            try { paused = capi?.IsGamePaused; } catch { }
            string screen = null;
            try
            {
                var cur = Vintagestory.Client.ClientProgram.screenManager is { } sm
                    ? EngineAccess.Field(sm.GetType(), "CurrentScreen")?.GetValue(sm)
                    : null;
                screen = cur?.GetType().Name;
            }
            catch { }
            return new
            {
                phase,
                mode = LiveCore.IsJoinMode ? "join" : "singleplayer",
                join = LiveCore.JoinAddress,
                hasServer = sapi != null,
                screen,
                paused,
                world,
                player = GameAccess.InWorld ? capi.World.Player.PlayerName : null,
                disconnectReason = EnginePatches.LastDisconnectReason,
                process = Environment.ProcessId,
                live = Live(),
                engine = Engine(),
                notOpen = WorldContent.Missing().Select(m => new { mod = m.Mod, blocks = m.Blocks, items = m.Items }),
            };
        }

        /// <summary>Whether this version of the game still has everything the live core reaches into.</summary>
        static object Engine() => EngineAccess.Report is not { } r ? null : new
        {
            gameVersion = r.GameVersion,
            membersChecked = r.Checked,
            missing = r.Missing.Select(m => new { feature = m.Feature, core = m.Core, member = m.Name }),
            problems = r.Sentences(),
            checkMs = Math.Round(r.Milliseconds),
            unlisted = EngineAccess.Unlisted,
        };

        static object Live() => new
        {
            mod = LiveMod.ModName,
            bound = LiveMod.Bound,
            generation = LiveMod.Generation,
            processId = Environment.ProcessId,
            debuggerAttached = System.Diagnostics.Debugger.IsAttached,
            hotReloadSupported = System.Reflection.Metadata.MetadataUpdater.IsSupported,
            last = LiveMod.LastOutcome,
            lastAt = LiveMod.LastOutcomeAt == default ? null : LiveMod.LastOutcomeAt.ToString("HH:mm:ss"),
            errors = LiveMod.LastErrors,
            applyOnSave = LiveMod.ApplyOnSave,
            recoveryBlocked = JoinRecovery.Blocked,
            // Every mod this engine has compiled; inWorld says whether its edits apply to the world now.
            mods = LiveMod.All.Select(m => new
            {
                mod = m.Name,
                src = m.SrcDir,
                inWorld = m.InWorld,
                hasCode = !m.NoCode,
                bound = m.IsBound,
                generation = m.Gen,
                build = m.BuildNumber,
                lastMode = m.LastMode,
                lastReasons = m.LastReasons,
                dllPath = m.ActiveDllPath,
                pdbPath = m.ActivePdbPath,
                pdbExists = !string.IsNullOrEmpty(m.ActivePdbPath) && File.Exists(m.ActivePdbPath),
                lifetime = m.Lifetime(),
                pending = JsonSerializer.SerializeToElement(m.Pending(), compileJson),
                compile = JsonSerializer.SerializeToElement(m.LastCompile, compileJson),
                last = m.Outcome_,
                lastAt = m.OutcomeAt == default ? null : m.OutcomeAt.ToString("HH:mm:ss"),
            }).ToList(),
        };

        static object Line(GameAccess.ChatLine l) => new { at = l.At.ToString("HH:mm:ss"), type = l.Type, text = l.Text };

        static long lastLookTickMs = -1;

        static void ResolvePlayerCrosshair(
            Vintagestory.API.Client.ICoreClientAPI capi,
            Vintagestory.API.Client.IClientPlayer player,
            out BlockSelection blockSel,
            out EntitySelection entitySel)
        {
            bool recentLook = lastLookTickMs >= 0 && Environment.TickCount64 - lastLookTickMs < 250;
            if (ViewportControl.Current == ViewportControl.Mode.Play && !recentLook)
            {
                blockSel = player.CurrentBlockSelection;
                entitySel = player.CurrentEntitySelection;
                return;
            }

            var e = player.Entity;
            float range = player.WorldData is { PickingRange: > 0 } wd && float.IsFinite(wd.PickingRange)
                ? wd.PickingRange
                : 4.5f;
            var origin = e.Pos.XYZ.AddCopy(e.LocalEyePos);
            var view = e.Pos.GetViewVector();
            var to = new Vec3d(origin.X + view.X * range, origin.Y + view.Y * range, origin.Z + view.Z * range);

            blockSel = null;
            entitySel = null;
            long selfId = e.EntityId;
            capi.World.RayTraceForSelection(
                origin,
                to,
                ref blockSel,
                ref entitySel,
                bfilter: null,
                efilter: ent => ent != null && ent.EntityId != selfId && ent.IsInteractable);

            if (blockSel != null && (blockSel.Block == null || blockSel.Block.Id == 0))
                blockSel = null;

            if (entitySel?.Entity != null)
            {
                if (blockSel?.Block == null)
                {
                    blockSel = null;
                }
                else
                {
                    var eHit = entitySel.Position != null && entitySel.HitPosition != null
                        ? entitySel.Position.AddCopy(entitySel.HitPosition)
                        : entitySel.Entity.Pos.XYZ;
                    if (origin.SquareDistanceTo(eHit) <= origin.SquareDistanceTo(blockSel.FullPosition))
                        blockSel = null;
                    else
                        entitySel = null;
                }
            }
        }

        static object PlayerInfo(Vintagestory.API.Client.ICoreClientAPI capi)
        {
            var player = capi.World.Player ?? throw new ApiError(409, "not in a world yet");
            var e = player.Entity;
            // The HUD subtracts the spawn block, not a fractional entity position.
            var spawn = capi.World.DefaultSpawnPosition.AsBlockPos;
            var block = e.Pos.AsBlockPos;
            ResolvePlayerCrosshair(capi, player, out var sel, out var entSel);
            var held = player.InventoryManager?.ActiveHotbarSlot?.Itemstack;
            var activeAnimations = e.AnimManager?.ActiveAnimationsByAnimCode?.Keys?.OrderBy(k => k, StringComparer.Ordinal).ToArray()
                ?? Array.Empty<string>();
            int? heldRenderVariant = held == null ? (int?)null
                : (held.TempAttributes.HasAttribute("renderVariant") ? held.TempAttributes.GetInt("renderVariant") : held.Attributes.GetInt("renderVariant", 0));
            return new
            {
                name = player.PlayerName,
                mode = player.WorldData?.CurrentGameMode.ToString(),
                cameraMode = player.CameraMode.ToString().ToLowerInvariant(),
                pos = new { x = Math.Round(e.Pos.X, 2), y = Math.Round(e.Pos.Y, 2), z = Math.Round(e.Pos.Z, 2) },
                shown = new { x = block.X - spawn.X, y = block.Y, z = block.Z - spawn.Z },
                yaw = Math.Round(e.Pos.Yaw * 180 / Math.PI, 1),
                pitch = Math.Round((Math.PI - e.Pos.Pitch) * 180 / Math.PI, 1),
                lookingAt = sel == null ? null : new
                {
                    x = sel.Position.X, y = sel.Position.Y, z = sel.Position.Z,
                    face = sel.Face?.Code,
                    block = capi.World.BlockAccessor.GetBlock(sel.Position)?.Code?.ToString(),
                },
                lookingAtEntity = entSel?.Entity?.Code?.ToString(),
                held = held == null ? null : $"{held.StackSize} x {held.Collectible?.Code}",
                heldRenderVariant,
                activeAnimations,
                health = e.WatchedAttributes?.GetTreeAttribute("health")?.GetFloat("currenthealth"),
            };
        }

        const int LateAnswerMs = 4000;

        static async Task<object> Command(string text, int waitMs)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ApiError(400, "text is required, e.g. \"/time set day\" or \".reload textures\"");
            var since = DateTime.Now;
            var directReplies = new List<GameAccess.ChatLine>();
            await GameAccess.OnClient(capi =>
            {
                GameAccess.EnsureClientAttachedOnMainThread(capi);
                // Dot commands execute via client ChatCommands so results notify chat and never drop before HudDialogChat opens.
                if (text.StartsWith('.'))
                {
                    capi.ChatCommands.ExecuteUnparsed(text, new Vintagestory.API.Common.TextCommandCallingArgs
                    {
                        Caller = new Vintagestory.API.Common.Caller
                        {
                            Player = capi.World?.Player,
                            FromChatGroupId = GlobalConstants.GeneralChatGroup,
                            CallerPrivileges = new[] { "*" },
                        }
                    }, res =>
                    {
                        string msg = res?.StatusMessage;
                        if (string.IsNullOrEmpty(msg) && res?.Status == Vintagestory.API.Common.EnumCommandStatus.NoSuchCommand)
                            msg = "No such command exists";
                        if (!string.IsNullOrEmpty(msg))
                        {
                            string clean;
                            try { clean = Vintagestory.API.Config.Lang.Get(msg); } catch { clean = msg; }
                            lock (directReplies)
                            {
                                directReplies.Add(new GameAccess.ChatLine(DateTime.Now, GlobalConstants.CurrentChatGroup, res.Status.ToString(), clean));
                            }
                            capi.ShowChatMessage(clean);
                        }
                    });
                }
                else capi.SendChatMessage(text, GlobalConstants.GeneralChatGroup, null);
                return true;
            });
            await Task.Delay(Math.Clamp(waitMs, 0, 10000));
            // A server that is busy for a moment answers late, and no answer would look like a command that says nothing.
            bool Silent() { lock (directReplies) return directReplies.Count == 0 && GameAccess.ChatSince(since).Count == 0; }
            if (Silent())
            {
                var until = DateTime.UtcNow.AddMilliseconds(LateAnswerMs);
                while (Silent() && DateTime.UtcNow < until) await Task.Delay(100);
                if (!Silent()) await Task.Delay(200);   // the rest of a longer answer
            }
            var logged = GameAccess.ChatSince(since);
            List<GameAccess.ChatLine> directSnapshot;
            lock (directReplies) { directSnapshot = directReplies.ToList(); }
            var replies = logged.Count > 0 ? logged : directSnapshot;
            return new { sent = text, replies = replies.Select(Line) };
        }

        static async Task<object> Look(JsonNode body)
        {
            double? yawDeg = Dbl(body, "yaw"), pitchDeg = Dbl(body, "pitch");
            double? x = Dbl(body, "x"), y = Dbl(body, "y"), z = Dbl(body, "z");
            var res = await GameAccess.OnClient(capi =>
            {
                var e = capi.World.Player?.Entity ?? throw new ApiError(409, "not in a world yet");
                float yaw, pitch;
                if (x != null && y != null && z != null)
                {
                    // Aim the eyes at the centre of the given block.
                    double dx = x.Value + 0.5 - e.Pos.X, dy = y.Value + 0.5 - (e.Pos.Y + e.LocalEyePos.Y), dz = z.Value + 0.5 - e.Pos.Z;
                    yaw = (float)Math.Atan2(dx, dz);
                    pitch = (float)Math.Atan2(dy, -Math.Sqrt(dx * dx + dz * dz));
                }
                else
                {
                    yaw = (float)((yawDeg ?? e.Pos.Yaw * 180 / Math.PI) * Math.PI / 180);
                    pitch = (float)(Math.PI - (pitchDeg ?? (Math.PI - e.Pos.Pitch) * 180 / Math.PI) * Math.PI / 180);
                }
                if (pitch < 0) pitch += (float)(2 * Math.PI);
                pitch = GameMath.Clamp(pitch, 1.5857964f, 4.697389f);
                yaw = GameMath.Mod(yaw, (float)(2 * Math.PI));
                capi.Input.MouseYaw = yaw;
                capi.Input.MousePitch = pitch;
                e.Pos.Yaw = yaw;
                e.Pos.Pitch = pitch;
                // As the game does with the mouse: seen from the player's eyes, the body turns with the view.
                if (capi.World.Player.CameraMode == EnumCameraMode.FirstPerson) e.BodyYaw = yaw;
                lastLookTickMs = Environment.TickCount64;
                return (
                    yawRad: yaw,
                    pitchRad: pitch,
                    yawDeg: Math.Round(yaw * 180 / Math.PI, 1),
                    pitchDeg: Math.Round((Math.PI - pitch) * 180 / Math.PI, 1));
            });

            if (GameAccess.Server != null)
            {
                await GameAccess.OnServer(sapi =>
                {
                    var se = ServerPlayer(sapi).Entity;
                    se.Pos.Yaw = res.yawRad;
                    se.Pos.Pitch = res.pitchRad;
                    return true;
                });
            }

            await GameAccess.Drawn();
            return new { yaw = res.yawDeg, pitch = res.pitchDeg };
        }

        static async Task<object> SetViewport(JsonNode body)
        {
            // The editor's answer to a box that was dragged here, when it could not write it.
            if (Str(body, "box_refused") is { } why) return await GameAccess.OnClient(capi => Handles.BoxRefused(capi, why));
            string cameraMode = Str(body, "cameraMode") ?? Str(body, "camera_mode");
            bool movePlayer = Bool(body, "movePlayerToCamera", false) || Bool(body, "move_player_to_camera", false);
            if (!movePlayer)
            {
                var set = await GameAccess.OnClient(capi =>
                    ViewportControl.Set(capi, Str(body, "mode"), body?["camera"], local: false, fly: body?["fly"], cameraMode: cameraMode, handles: Str(body, "handles")));
                bool turned = Str(body, "mode") != null || cameraMode != null || body?["camera"] != null || body?["fly"] != null;
                return turned ? await OnScreen(set) : set;
            }

            var cam = await GameAccess.OnClient(capi =>
            {
                var pe = capi.World?.Player?.Entity ?? throw new ApiError(409, "not in a world yet");
                return (
                    x: pe.CameraPos.X,
                    y: pe.CameraPos.Y,
                    z: pe.CameraPos.Z,
                    yaw: capi.Input.MouseYaw,
                    pitch: capi.Input.MousePitch);
            });

            await Teleport(new System.Text.Json.Nodes.JsonObject { ["x"] = cam.x, ["y"] = cam.y, ["z"] = cam.z });

            if (GameAccess.Server != null)
            {
                await GameAccess.OnServer(sapi =>
                {
                    var se = ServerPlayer(sapi).Entity;
                    se.Pos.Yaw = cam.yaw;
                    se.Pos.Pitch = cam.pitch;
                    return true;
                });
            }

            var targetMode = Str(body, "mode") ?? "free";
            return await OnScreen(await GameAccess.OnClient(capi =>
            {
                var pe = capi.World?.Player?.Entity;
                if (pe != null)
                {
                    capi.Input.MouseYaw = cam.yaw;
                    capi.Input.MousePitch = cam.pitch;
                    pe.Pos.Yaw = cam.yaw;
                    pe.Pos.Pitch = cam.pitch;
                }
                return ViewportControl.Set(capi, targetMode, null, local: false, preserveLookOnResume: true, cameraMode: cameraMode);
            }));
        }

        /// <summary>
        /// The view once the game has drawn it. A click goes to what the last picture showed, so whoever turns the camera and
        /// clicks would hit something else as long as the old picture stands, which is seconds on a crowded computer.
        /// </summary>
        /// <param name="set">What was true when it was set. The answer when the world is left meanwhile: it was done all the same.</param>
        static async Task<object> OnScreen(object set)
        {
            await GameAccess.Drawn();
            try { return await GameAccess.OnClient(ViewportControl.State); }
            catch (ApiError) { return set; }
        }

        /// <summary>
        /// Puts the given stacks in the player's crafting grid on the server, reads what the grid would make, and
        /// puts the grid back as it was. Proves a recipe works without screen control.
        /// </summary>
        static Task<object> Craft(JsonNode body) => GameAccess.OnServer<object>(sapi =>
        {
            var codes = body?["grid"]?.AsArray().Select(n => n?.GetValue<string>()).ToArray()
                        ?? throw new ApiError(400, "give grid: an array of 9 codes or nulls, row by row");
            var player = ServerPlayer(sapi);
            var grid = player.InventoryManager.GetOwnInventory(Vintagestory.API.Config.GlobalConstants.craftingInvClassName)
                       ?? throw new ApiError(409, "the player has no crafting grid");
            int n = Math.Min(9, codes.Length);
            var saved = Enumerable.Range(0, n).Select(i => grid[i].Itemstack).ToArray();
            var find = EngineAccess.Method(grid.GetType(), "FindMatchingRecipe");
            try
            {
                for (int i = 0; i < n; i++)
                {
                    if (codes[i] == null) { grid[i].Itemstack = null; continue; }
                    var loc = new AssetLocation(codes[i]);
                    CollectibleObject c = (CollectibleObject)sapi.World.GetItem(loc) ?? sapi.World.GetBlock(loc);
                    if (c == null) throw new ApiError(400, $"no item or block {codes[i]}");
                    grid[i].Itemstack = new ItemStack(c);
                }
                find.Invoke(grid, null);
                var output = grid[9]?.Itemstack;
                var recipe = EngineAccess.Field(grid.GetType(), "MatchingRecipe")?.GetValue(grid) as GridRecipe;
                return new
                {
                    output = output == null ? null : new { code = output.Collectible.Code.ToString(), quantity = output.StackSize },
                    recipe = recipe?.Name?.ToString(),
                };
            }
            finally
            {
                for (int i = 0; i < n; i++) grid[i].Itemstack = saved[i];
                find.Invoke(grid, null);
            }
        });

        /// <summary>The creative inventory's stacks whose code contains <paramref name="find"/>, by tab.</summary>
        static object CreativeMatches(IInventory inv, string find)
        {
            if (inv is not Vintagestory.Common.InventoryPlayerCreative creative) return null;
            return creative.tabs.Tabs
                .SelectMany(t => Enumerable.Range(0, t.Inventory.Count).Select(i => (t, tab: t.Code, slot: i, stack: t.Inventory[i]?.Itemstack)))
                .Where(x => x.stack != null && x.stack.Collectible.Code.ToString().Contains(find, StringComparison.OrdinalIgnoreCase))
                // searchName: what the creative search box matches against (client only).
                .Select(x => new { x.tab, x.slot, code = x.stack.Collectible.Code.ToString(), name = x.stack.GetName(), searchName = x.t.SearchCacheNames?.GetValueOrDefault(x.slot) })
                .ToList();
        }

        static IServerPlayer ServerPlayer(ICoreServerAPI sapi)
        {
            var uid = GameAccess.Client?.World?.Player?.PlayerUID;
            var player = (uid != null ? sapi.World.PlayerByUid(uid) : sapi.World.AllOnlinePlayers.FirstOrDefault()) as IServerPlayer;
            return player ?? throw new ApiError(409, "no player is online");
        }

        static async Task<object> Teleport(JsonNode body)
        {
            double x = Need(body, "x"), y = Need(body, "y"), z = Need(body, "z");
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var playerName = await GameAccess.OnServer(sapi =>
            {
                var player = ServerPlayer(sapi);
                var target = player.Entity.Pos.Copy();
                target.SetPos(x, y, z);
                player.Entity.TeleportTo(target, () => tcs.TrySetResult(true));
                return player.PlayerName;
            });

            await Task.WhenAny(tcs.Task, Task.Delay(3000));

            if (GameAccess.Client != null)
            {
                for (int i = 0; i < 40; i++)
                {
                    bool settled = await GameAccess.OnClient(capi =>
                    {
                        var ce = capi.World?.Player?.Entity;
                        return ce != null && !ce.Teleporting &&
                            Math.Abs(ce.Pos.X - x) < 0.5 && Math.Abs(ce.Pos.Z - z) < 0.5;
                    });
                    if (settled) break;
                    await Task.Delay(25);
                }
                await Task.Delay(50);
            }

            return new { teleported = playerName, to = new { x, y, z } };
        }

        static System.Reflection.FieldInfo bloomeryInvField;

        static IInventory StationSlots(BlockEntity be)
        {
            if (be is IBlockEntityContainer container) return container.Inventory;
            if (be != null &&
                be.GetType().FullName == "Vintagestory.GameContent.BlockEntityBloomery" &&
                be.GetType().Assembly.GetName().Name == "VSSurvivalMod")
                return (bloomeryInvField ??= EngineAccess.Field(be.GetType(), "bloomeryInv"))?.GetValue(be) as IInventory;
            return null;
        }

        // Copy on the owning game thread. No item attributes or nested inventories leave the game.
        static object StationInventory(BlockEntity be) => StationSlots(be) is { } slots ? SlotSummary(slots) : null;

        static object SlotSummary(IInventory slots, double? observedHour = null, IWorldAccessor world = null, bool carried = false)
        {
            return new
            {
                size = slots.Count,
                slots = Enumerable.Range(0, Math.Min(slots.Count, 64)).Select(index =>
                {
                    var stack = slots[index]?.Itemstack;
                    var code = stack?.Collectible?.Code?.ToString();
                    int count = stack?.StackSize ?? 0;
                    if (!carried && observedHour == null) return (object)new { index, code, count };
                    return new { index, code, count, condition = StoredCondition(stack, code, observedHour, world, carried) };
                }).ToArray()
            };
        }

        // Resolve inner stack collectible IDs without mutating the stack or calling ResolveBlockOrItem.
        static CollectibleObject ResolveReadOnly(ItemStack inner, IWorldAccessor world)
        {
            if (inner == null || inner.StackSize <= 0) return null;
            CollectibleObject col = inner.Collectible;
            if (col == null)
            {
                if (world == null || inner.Id <= 0) return null;
                col = inner.Class switch
                {
                    EnumItemClass.Block when inner.Id < world.Blocks.Count => world.GetBlock(inner.Id),
                    EnumItemClass.Item when inner.Id < world.Items.Count => world.GetItem(inner.Id),
                    _ => null
                };
            }
            return col == null || col.IsMissing ? null : col;
        }

        // GetTemperature may cool the live stack and advance its timestamp even on a read.
        // Report stored facts only. Neither temperature, durability, nor resolution callbacks mutate state here.
        static object StoredCondition(ItemStack stack, string code, double? observedHour, IWorldAccessor world, bool carried)
        {
            if (stack?.Attributes is not TreeAttribute attrs || attrs.GetType() != typeof(TreeAttribute)) return null;
            if (code is "game:hammer-copper" or "game:saw-copper" or "game:axe-felling-copper" or "game:firestarter" or "game:pickaxe-copper")
            {
                int nominal = stack.Collectible.Durability;
                if (nominal <= 1 || attrs["durability"] is not (null or IntAttribute)) return null;
                int remaining = attrs.GetInt("durability", nominal);
                if (remaining < 0 || remaining > nominal) return null;
                return new { nominal, remaining, explicitWear = attrs["durability"] != null };
            }
            // Never traverse meal contents or report heat for a carried item.
            if (carried && code != "game:woodbucket") return null;
            if (code == "game:ingot-copper" && observedHour is double hour)
            {
                if (attrs["temperature"] is not TreeAttribute heat || heat.GetType() != typeof(TreeAttribute)) return null;
                double storedCelsius = heat.GetDecimal("temperature", double.NaN);
                double lastUpdateHour = heat.GetDecimal("temperatureLastUpdate", double.NaN);
                // The engine can schedule a future cooling start. Preserve the sign of the difference.
                double hoursSinceUpdate = hour - lastUpdateHour;
                if (!double.IsFinite(storedCelsius) || !double.IsFinite(hoursSinceUpdate)) return null;
                return new { storedCelsius, lastUpdateHour, hoursSinceUpdate };
            }
            if (code != null && stack.Block?.GetType().Assembly.GetName().Name == "VSSurvivalMod" &&
                ((code.StartsWith("game:claypot-", StringComparison.Ordinal) && code.EndsWith("-cooked", StringComparison.Ordinal)) ||
                 (code.StartsWith("game:bowl-", StringComparison.Ordinal) && code.EndsWith("-meal", StringComparison.Ordinal))))
            {
                if (attrs["recipeCode"] is not StringAttribute rc || string.IsNullOrWhiteSpace(rc.value)) return null;
                double servings = attrs["quantityServings"] switch
                {
                    FloatAttribute fa => fa.value,
                    DoubleAttribute da => da.value,
                    IntAttribute ia => ia.value,
                    _ => double.NaN
                };
                if (!double.IsFinite(servings) || servings <= 0) return null;
                if (attrs["contents"] is not TreeAttribute ct || ct.GetType() != typeof(TreeAttribute)) return null;
                var items = new List<(int idx, string code, int count)>();
                foreach (var kv in ct)
                {
                    if (!int.TryParse(kv.Key, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int idx) ||
                        kv.Value is not ItemstackAttribute isa)
                        return null;
                    if (isa.value == null) continue;
                    var col = ResolveReadOnly(isa.value, world);
                    var itemCode = col?.Code?.ToString();
                    if (string.IsNullOrEmpty(itemCode)) return null;
                    items.Add((idx, itemCode, isa.value.StackSize));
                }
                if (items.Count == 0) return null;
                return new
                {
                    recipeCode = rc.value,
                    quantityServings = Math.Round(servings, 4),
                    contents = items.OrderBy(i => i.idx).Select(i => new { i.code, i.count }).ToArray()
                };
            }
            if (code == "game:woodbucket" && stack.Block?.GetType().Assembly.GetName().Name == "VSSurvivalMod")
            {
                object Bucket(string liquidCode = null, int liquidCount = 0, double litres = 0) =>
                    carried ? new { litres } : new { liquidCode, liquidCount, litres };
                if (attrs["contents"] == null)
                {
                    if (attrs["ucontents"] != null) return null;
                    return Bucket();
                }
                if (attrs["contents"] is not TreeAttribute lct || lct.GetType() != typeof(TreeAttribute)) return null;
                if (lct.Count == 0) return Bucket();
                if (lct.Count != 1 || lct["0"] is not ItemstackAttribute lisa) return null;
                if (lisa.value == null) return Bucket();
                var col = ResolveReadOnly(lisa.value, world);
                var liquidCode = col?.Code?.ToString();
                if (string.IsNullOrEmpty(liquidCode)) return null;
                var wt = col.Attributes?["waterTightContainerProps"];
                if (wt?.Exists != true) return null;
                float perLitre = wt["itemsPerLitre"].AsFloat(1f);
                if (!float.IsFinite(perLitre) || perLitre <= 0f) return null;
                return Bucket(liquidCode, lisa.value.StackSize, Math.Round(lisa.value.StackSize / (double)perLitre, 4));
            }
            return null;
        }

        static async Task<object> GetBlock(BlockPos pos, string conditionWorld)
        {
            var server = await GameAccess.OnServer(sapi =>
            {
                if (conditionWorld != null && (conditionWorld != Checks.TestWorld.Token ||
                    !System.Text.RegularExpressions.Regex.IsMatch(conditionWorld, @"\Avs-live-test-[0-9a-f]{10}\z") ||
                    sapi.WorldManager.SaveGame?.WorldName != conditionWorld))
                    throw new ApiError(403, "Item condition requires the active isolated test world.");
                var map = sapi.World.BlockAccessor;
                var block = map.GetBlock(pos);
                var be = map.GetBlockEntity(pos);
                object inventory;
                if (conditionWorld == null) inventory = StationInventory(be);
                else
                {
                    if (block?.Code?.ToString() is not ("game:chest-east" or "game:chest-west" or "game:chest-north" or "game:chest-south")
                        || be is not IBlockEntityContainer box || be.GetType().FullName != "Vintagestory.GameContent.BlockEntityGenericTypedContainer"
                        || be.GetType().Assembly.GetName().Name != "VSSurvivalMod" || box.Inventory == null)
                        throw new ApiError(409, "Select a native test chest.");
                    inventory = SlotSummary(box.Inventory, sapi.World.Calendar.TotalHours, sapi.World);
                }
                return new
                {
                    block = block?.Code?.ToString(), id = block?.Id,
                    light = map.GetLightLevel(pos, EnumLightLevelType.OnlyBlockLight),
                    blockEntity = be?.GetType().Name,
                    blockEntityAsm = LiveMod.BuildOf(be?.GetType().Assembly),
                    blockEntityData = conditionWorld == null ? BlockEntityData(be) : null,
                    attributes = conditionWorld == null ? DescribeBlockEntityAttributes(be) : null,
                    inventory,
                    asm = LiveMod.BuildOf(block?.GetType().Assembly),
                };
            });
            return await GameAccess.OnClient(capi =>
            {
                var block = capi.World.BlockAccessor.GetBlock(pos);
                var be = capi.World.BlockAccessor.GetBlockEntity(pos);
                return new
                {
                    x = pos.X, y = pos.Y, z = pos.Z, block = block?.Code?.ToString(), id = block?.Id, blockEntity = be?.GetType().Name,
                    asm = LiveMod.BuildOf(block?.GetType().Assembly), blockEntityAsm = LiveMod.BuildOf(be?.GetType().Assembly),
                    blockLight = capi.World.BlockAccessor.GetLightLevel(pos, EnumLightLevelType.OnlyBlockLight),
                    inventory = StationInventory(be),
                    server,
                };
            });
        }

        /// <summary>
        /// Takes every stack, dropped item and placed copy of some types out of the loaded world: the given codes, or
        /// (missing) every type the world has but no open mod provides, which the game shows as black icons and "?"
        /// blocks. Tests use it to leave the world as they found it before taking their files out.
        /// </summary>
        static async Task<object> RemoveFromWorld(HashSet<string> codes, bool missing, bool dryRun)
        {
            bool Match(CollectibleObject c) => c?.Code != null &&
                (codes.Contains(c.Code.ToString()) || missing && c.IsMissing && c.Code.Path != "unknown");
            // Which blocks, and the loaded chunks, on the server thread; reading the chunks off it (PlacedScan).
            var (ids, chunks) = await GameAccess.OnServer(sapi => (sapi.World.Blocks.Where(b => Match(b)).Select(b => b.Id).ToHashSet(), PlacedScan.Loaded(sapi)));
            var placedAt = await Task.Run(() => PlacedScan.Find(chunks, ids, out _));
            return await GameAccess.OnServer(sapi => RemoveFromWorld(sapi, Match, chunks, placedAt, dryRun), 60_000);
        }

        static object RemoveFromWorld(ICoreServerAPI sapi, System.Func<CollectibleObject, bool> Match, List<(long Key, IWorldChunk Chunk)> chunks,
                                      Dictionary<long, List<int>> placedAt, bool dryRun)
        {
            var found = new SortedSet<string>();
            int stacks = 0, dropped = 0, placed = 0;
            void Slots(IInventory inv)
            {
                if (inv == null) return;
                foreach (var slot in inv)
                {
                    if (!Match(slot?.Itemstack?.Collectible)) continue;
                    found.Add(slot.Itemstack.Collectible.Code.ToString());
                    stacks++;
                    if (!dryRun) { slot.Itemstack = null; slot.MarkDirty(); }
                }
            }
            foreach (IServerPlayer player in sapi.World.AllOnlinePlayers)
                foreach (var inv in LiveContent.PlayerInventories(player)) Slots(inv);
            foreach (var e in sapi.World.LoadedEntities.Values.ToList())
            {
                if (e is not Vintagestory.API.Common.EntityItem ei || !Match(ei.Itemstack?.Collectible)) continue;
                found.Add(ei.Itemstack.Collectible.Code.ToString());
                dropped++;
                if (!dryRun) ei.Die(EnumDespawnReason.Removed);
            }
            var server = (Vintagestory.Server.ServerMain)GameAccess.ServerWorld;
            foreach (var (_, chunk) in chunks)
                foreach (var be in chunk.BlockEntities?.Values.ToList() ?? new List<BlockEntity>())
                    if (StationSlots(be) is { } slots) Slots(slots);
            var byKey = chunks.ToDictionary(c => c.Key, c => c.Chunk);
            foreach (var (key, indices) in placedAt)
            {
                var cp = server.WorldMap.ChunkPosFromChunkIndex3D(key);
                if (cp.Dimension != 0 || !byKey.TryGetValue(key, out var chunk) || chunk.Data == null) continue;
                foreach (int i in indices)
                {
                    var block = sapi.World.Blocks[chunk.Data.GetBlockId(i, BlockLayersAccess.Solid)];
                    if (!Match(block)) continue;
                    found.Add(block.Code.ToString());
                    placed++;
                    if (!dryRun) sapi.World.BlockAccessor.SetBlock(0, PlacedScan.PosOf(cp, i));
                }
            }
            if (!dryRun && stacks + dropped + placed > 0)
                LiveCore.Log($"removed from the world: {stacks} stacks, {dropped} dropped items, {placed} placed blocks of {string.Join(", ", found)}");
            return new { dryRun, stacks, dropped, placed, codes = found };
        }

        /// <summary>
        /// A block, item, or entity type as one side sees it. For blocks and items, also inspects the stacks of it
        /// the player holds (whether those stacks point at the type now registered) and what they report.
        /// A boat, an armor stand and others share their code with the item that places them: only a creature is asked for then.
        /// </summary>
        static object TypeInfo(IWorldAccessor world, string code, IPlayer player, bool creature = false)
        {
            var loc = new AssetLocation(code);
            var b = world.GetBlock(loc);
            // A deleted block leaves a placeholder for the copies in the world. A new item of the same name comes before it.
            if (b?.IsMissing == true && world.GetItem(loc) is { Code: not null, IsMissing: false }) b = null;
            CollectibleObject c = creature ? null : b != null && b.Code != null ? b : world.GetItem(loc);
            if (c?.Code == null)
            {
                var et = world.GetEntityType(loc);
                if (et?.Code == null) return null;
                var registry = (Vintagestory.Common.ClassRegistry)EngineAccess.Field(typeof(Vintagestory.Common.ClassRegistryAPI), "registry")
                    .GetValue(world.ClassRegistry);
                System.Type clsType = null;
                if (!string.IsNullOrEmpty(et.Class))
                    registry?.entityClassNameToTypeMapping.TryGetValue(et.Class, out clsType);
                float? maxHealth = null;
                var aiTasks = new List<object>();
                if (et.Server?.BehaviorsAsJsonObj != null)
                {
                    foreach (var beh in et.Server.BehaviorsAsJsonObj)
                    {
                        var behCode = beh?["code"]?.AsString();
                        if (behCode == "health" && beh["maxhealth"]?.Exists == true)
                            maxHealth = beh["maxhealth"].AsFloat(0f);
                        else if (behCode == "taskai" && beh["aitasks"]?.Exists == true)
                        {
                            foreach (var t in beh["aitasks"].AsArray() ?? Array.Empty<Vintagestory.API.Datastructures.JsonObject>())
                            {
                                if (t == null) continue;
                                aiTasks.Add(new
                                {
                                    code = t["code"]?.AsString(),
                                    priority = t["priority"]?.Exists == true ? (double?)Math.Round(t["priority"].AsDouble(0), 3) : null,
                                    movespeed = t["movespeed"]?.Exists == true ? (double?)Math.Round(t["movespeed"].AsDouble(0), 4) : null,
                                    animation = t["animation"]?.Exists == true ? t["animation"].AsString(null) : null,
                                });
                            }
                        }
                    }
                }
                var sc = et.Server?.SpawnConditions;
                return new
                {
                    kind = "entity",
                    code = et.Code.ToString(),
                    entityClass = et.Class,
                    cls = clsType?.Name ?? et.Class,
                    asm = clsType == null ? null : LiveMod.BuildOf(clsType.Assembly),
                    hitbox = new { x = et.CollisionBoxSize.X, y = et.CollisionBoxSize.Y },
                    selectionBox = new { x = et.SelectionBoxSize.X, y = et.SelectionBoxSize.Y },
                    eyeHeight = et.EyeHeight,
                    weight = et.Weight,
                    maxHealth,
                    drops = et.Drops?.Select(d => d?.Code?.ToString()).ToArray(),
                    shape = et.Client?.Shape?.Base?.ToString(),
                    textures = et.Client?.Textures?.ToDictionary(kv => kv.Key, kv => kv.Value?.Base?.ToString()),
                    sounds = et.Sounds?.ToDictionary(kv => kv.Key, kv => kv.Value.Location?.ToString()),
                    behaviors = new
                    {
                        server = et.Server?.BehaviorsAsJsonObj?.Select(b => b?["code"]?.AsString()).Where(s => !string.IsNullOrEmpty(s)).ToArray(),
                        client = et.Client?.BehaviorsAsJsonObj?.Select(b => b?["code"]?.AsString()).Where(s => !string.IsNullOrEmpty(s)).ToArray(),
                    },
                    aiTasks,
                    hasWorldgenSpawn = sc?.Worldgen != null,
                    hasRuntimeSpawn = sc?.Runtime != null,
                    spawnConditions = sc == null ? null : new
                    {
                        worldgenTriesPerChunk = sc.Worldgen?.TriesPerChunk?.avg,
                        runtimeGroup = sc.Runtime?.Group,
                        runtimeChance = sc.Runtime?.Chance,
                        runtimeMaxQuantity = sc.Runtime?.MaxQuantity,
                        runtimeMinLight = sc.Runtime?.MinLightLevel,
                        runtimeMaxLight = sc.Runtime?.MaxLightLevel,
                        climate = sc.Climate == null ? null : new
                        {
                            minTemp = Math.Round(sc.Climate.MinTemp, 3),
                            maxTemp = Math.Round(sc.Climate.MaxTemp, 3),
                            minRain = Math.Round(sc.Climate.MinRain, 3),
                            maxRain = Math.Round(sc.Climate.MaxRain, 3),
                            minForest = Math.Round(sc.Climate.MinForest, 3),
                            maxForest = Math.Round(sc.Climate.MaxForest, 3),
                            minY = Math.Round(sc.Climate.MinY, 3),
                            maxY = Math.Round(sc.Climate.MaxY, 3),
                        },
                        worldgen = sc.Worldgen == null ? null : new
                        {
                            triesPerChunkAvg = sc.Worldgen.TriesPerChunk == null ? (double?)null : Math.Round(sc.Worldgen.TriesPerChunk.avg, 4),
                            triesPerChunkVar = sc.Worldgen.TriesPerChunk == null ? (double?)null : Math.Round(sc.Worldgen.TriesPerChunk.var, 4),
                            tryOnlySurface = sc.Worldgen.TryOnlySurface,
                            group = sc.Worldgen.Group,
                            companions = sc.Worldgen.Companions?.Select(x => x?.ToString()).Where(s => s != null).ToArray(),
                        },
                        runtime = sc.Runtime == null ? null : new
                        {
                            group = sc.Runtime.Group,
                            chance = Math.Round(sc.Runtime.Chance, 4),
                            maxQuantity = sc.Runtime.MaxQuantity,
                            minLight = sc.Runtime.MinLightLevel,
                            maxLight = sc.Runtime.MaxLightLevel,
                            companions = sc.Runtime.Companions?.Select(x => x?.ToString()).Where(s => s != null).ToArray(),
                        },
                    },
                };
            }
            var stack = b != null && b.Code != null ? new ItemStack(b) : new ItemStack((Item)c);
            var held = LiveContent.PlayerInventories(player).SelectMany(inv => inv).Select(slot => slot?.Itemstack)
                             .Where(st => st?.Collectible?.Code?.Equals(c.Code) == true).ToList();
            var item = c as Item;
            return new
            {
                kind = b?.Code != null ? "block" : "item", id = c.Id, missing = c.IsMissing, cls = c.GetType().Name,
                baseCls = c.GetType().BaseType?.Name, asm = LiveMod.BuildOf(c.GetType().Assembly),
                name = stack.GetName(), maxStackSize = c.MaxStackSize,
                lightHsv = b?.Code != null ? new int[] { b.LightHsv[0], b.LightHsv[1], b.LightHsv[2] } : null,
                lightAbsorption = b?.LightAbsorption, resistance = b?.Resistance, entityClass = b?.EntityClass,
                placeSound = b?.Sounds?.Place.Location?.ToString(),
                drops = b?.Drops?.Select(d => (d?.Code ?? d?.ResolvedItemstack?.Collectible?.Code)?.ToString()),
                textures = (b?.Textures ?? item?.Textures)?.ToDictionary(kv => kv.Key, kv => kv.Value?.Base?.ToString()),
                shape = (b?.Shape ?? item?.Shape)?.Base?.ToString(),
                durability = c.Durability > 1 ? (int?)c.Durability : null,
                attackPower = c.AttackPower,
                toolTier = c.ToolTier > 0 ? (int?)c.ToolTier : null,
                heldStacks = held?.Count,
                heldStacksOnThisType = held?.Count(st => ReferenceEquals(st.Collectible, c)),
                heldStackMaxSize = held?.FirstOrDefault()?.Collectible?.MaxStackSize,
            };
        }

        sealed record InventorySnapshot(string player, int activeHotbarSlot, object hotbar, object backpack, object character);

        static async Task<object> PlayerInventoryBoth()
        {
            var srv = await GameAccess.OnServer(sapi => BuildInventorySnapshot(ServerPlayer(sapi)));
            var cli = await GameAccess.OnClient(capi => capi.World?.Player != null ? BuildInventorySnapshot(capi.World.Player) : null);
            return new { srv.player, srv.activeHotbarSlot, srv.hotbar, srv.backpack, srv.character, client = cli };
        }

        static InventorySnapshot BuildInventorySnapshot(IPlayer player)
        {
            var invMgr = player.InventoryManager;
            return new InventorySnapshot(
                player.PlayerName,
                invMgr.ActiveHotbarSlotNumber,
                DescribeSlots(invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName), player),
                DescribeSlots(invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName), player),
                DescribeSlots(invMgr.GetOwnInventory(GlobalConstants.characterInvClassName), player));
        }

        static object DescribeSlots(IInventory inv, IPlayer player)
        {
            if (inv == null) return null;
            int limit = Math.Min(inv.Count, 128);
            var list = new object[limit];
            for (int i = 0; i < limit; i++) list[i] = DescribeOneSlot(inv[i], i, player);
            return new { size = inv.Count, slots = list };
        }

        static object DescribeOneSlot(ItemSlot s, int index, IPlayer player)
        {
            string dressType = s is ItemSlotCharacter cs ? cs.Type.ToString() : null;
            var stack = s?.Itemstack;
            if (stack == null || stack.StackSize <= 0) return new { index, dressType, code = (string)null, count = 0 };
            var col = stack.Collectible;
            string code = col?.Code?.ToString();
            int maxDur = col != null ? col.GetMaxDurability(stack) : 0;
            int? durability = maxDur > 1 ? col.GetRemainingDurability(stack) : null;
            int? maxDurability = maxDur > 1 ? maxDur : null;
            int? toolMode = col != null && (col.Tool != null || stack.Attributes?.HasAttribute("toolMode") == true)
                ? col.GetToolMode(s, player, null)
                : null;
            return new
            {
                index,
                dressType,
                code,
                kind = stack.Class == EnumItemClass.Block ? "block" : "item",
                cls = col?.GetType().Name,
                name = col?.IsMissing == true ? code : stack.GetName(),
                count = stack.StackSize,
                maxStackSize = col?.MaxStackSize ?? 0,
                durability,
                maxDurability,
                toolTier = col != null && col.ToolTier > 0 ? (int?)col.ToolTier : null,
                toolMode,
                attributes = ReadScalarAttributes(stack.Attributes),
            };
        }

        static Dictionary<string, object> ReadScalarAttributes(ITreeAttribute tree)
        {
            if (tree is not TreeAttribute ta || ta.Keys.Length == 0) return null;
            var dict = new Dictionary<string, object>();
            foreach (var k in ta.Keys)
            {
                object val = ta[k] switch
                {
                    StringAttribute s => s.value,
                    IntAttribute i => i.value,
                    LongAttribute l => l.value,
                    FloatAttribute f => f.value,
                    DoubleAttribute d => d.value,
                    BoolAttribute b => b.value,
                    _ => null
                };
                if (val != null || ta[k] is StringAttribute) dict[k] = val;
            }
            return dict.Count > 0 ? dict : null;
        }

        static float? ReadEntityHealth(Entity e) =>
            e?.WatchedAttributes?.GetTreeAttribute("health") is ITreeAttribute hp && hp.HasAttribute("currenthealth")
                ? hp.GetFloat("currenthealth")
                : null;

        static async Task<object> GiveItem(JsonNode body)
        {
            string code = Str(body, "code");
            if (string.IsNullOrWhiteSpace(code)) throw new ApiError(400, "code is required");
            int count = IntOpt(body, "count") ?? 1;
            if (count <= 0) throw new ApiError(400, "count must be >= 1");
            int? requestedSlot = IntOpt(body, "slot");
            bool select = Bool(body, "select", true);

            var placed = await GameAccess.OnServer(sapi =>
            {
                var player = ServerPlayer(sapi);
                var loc = new AssetLocation(code);
                var block = sapi.World.GetBlock(loc);
                CollectibleObject col = block?.Code != null ? block : sapi.World.GetItem(loc);
                if (col?.Code == null || col.IsMissing) throw new ApiError(404, $"unknown block or item: {code}");
                if (count > col.MaxStackSize) throw new ApiError(400, $"count {count} exceeds maxStackSize {col.MaxStackSize} for {col.Code}");

                var stack = block?.Code != null ? new ItemStack(block, count) : new ItemStack((Item)col, count);
                stack.ResolveBlockOrItem(sapi.World);

                var hotbar = player.InventoryManager.GetOwnInventory(GlobalConstants.hotBarInvClassName)
                    ?? throw new ApiError(409, "the player's hotbar is not ready");

                string destination;
                int? hotbarIndex = null;
                if (requestedSlot is int target)
                {
                    if (target < 0 || target >= hotbar.Count) throw new ApiError(400, $"slot {target} out of range (0..{hotbar.Count - 1})");
                    var slotObj = hotbar[target];
                    if (!slotObj.CanHold(new DummySlot(stack))) throw new ApiError(400, $"slot {target} cannot hold {col.Code}");
                    slotObj.Itemstack = stack;
                    slotObj.MarkDirty();
                    destination = "hotbar";
                    hotbarIndex = target;
                }
                else
                {
                    int limit = Math.Min(10, hotbar.Count);
                    var probe = new DummySlot(stack);
                    for (int i = 0; i < limit; i++)
                    {
                        if (hotbar[i].Empty && hotbar[i].CanHold(probe))
                        {
                            hotbar[i].Itemstack = stack;
                            hotbar[i].MarkDirty();
                            hotbarIndex = i;
                            break;
                        }
                    }
                    if (hotbarIndex != null) destination = "hotbar";
                    else if (player.InventoryManager.TryGiveItemstack(stack, false)) destination = "inventory";
                    else throw new ApiError(409, $"inventory could not accept {col.Code}");
                }

                int? selected = null;
                if (select && hotbarIndex is int sel && sel >= 0 && sel < 10)
                {
                    player.InventoryManager.ActiveHotbarSlotNumber = sel;
                    selected = sel;
                }
                return (playerName: player.PlayerName, code: col.Code.ToString(), count, destination, slot: hotbarIndex, selected, active: player.InventoryManager.ActiveHotbarSlotNumber);
            });

            int clientActive = placed.active;
            if (placed.slot is int idx)
            {
                bool synced = false;
                for (int i = 0; i < 40; i++)
                {
                    var state = await GameAccess.OnClient(capi =>
                    {
                        var mgr = capi.World?.Player?.InventoryManager
                            ?? throw new ApiError(409, "client player inventory is not ready");
                        if (placed.selected is int sel && mgr.ActiveHotbarSlotNumber != sel)
                            mgr.ActiveHotbarSlotNumber = sel;
                        var chb = mgr.GetOwnInventory(GlobalConstants.hotBarInvClassName);
                        var codeNow = idx >= 0 && chb != null && idx < chb.Count
                            ? chb[idx]?.Itemstack?.Collectible?.Code?.ToString()
                            : null;
                        bool activeOk = placed.selected is not int s || mgr.ActiveHotbarSlotNumber == s;
                        return (ok: activeOk && codeNow == placed.code, active: mgr.ActiveHotbarSlotNumber);
                    });
                    clientActive = state.active;
                    if (state.ok) { synced = true; break; }
                    await Task.Delay(25);
                }
                if (!synced) throw new ApiError(504, $"timed out waiting for client hotbar sync for {placed.code}");
            }

            return new
            {
                player = placed.playerName,
                code = placed.code,
                count = placed.count,
                placed = placed.destination,
                slot = placed.slot,
                selected = placed.selected,
                activeHotbarSlot = clientActive,
            };
        }

        static async Task<object> UseItem(JsonNode body)
        {
            string action = (Str(body, "action") ?? "interact").Trim().ToLowerInvariant();
            if (action is not ("interact" or "attack" or "toolmode" or "interact_start" or "interact_step" or "interact_cancel" or "interact_stop"))
                throw new ApiError(400, "action must be interact, interact_start, interact_step, interact_cancel, interact_stop, attack, or toolmode");

            int? requestedSlot = IntOpt(body, "slot");
            if (requestedSlot is int s && (s < 0 || s >= 10))
                throw new ApiError(400, $"slot {s} out of range (0..9)");

            int? mode = IntOpt(body, "mode");
            if (action == "toolmode" && mode == null)
                throw new ApiError(400, "mode is required for action=toolmode");

            int? holdMs = IntOpt(body, "holdMs") ?? IntOpt(body, "hold_ms");
            if (holdMs is int hm && hm < 0)
                throw new ApiError(400, "holdMs must be >= 0");
            bool? cancelFlag = body?["cancel"] is JsonValue cv && cv.TryGetValue(out bool cb) ? cb : null;
            double? reqSecondsUsed = Dbl(body, "secondsUsed") ?? Dbl(body, "seconds_used");
            if (reqSecondsUsed is double su && (!double.IsFinite(su) || su < 0))
                throw new ApiError(400, "secondsUsed must be a finite number >= 0");

            string reasonStr = (Str(body, "reason") ?? "changedslot").Trim().ToLowerInvariant();
            var cancelReason = reasonStr switch
            {
                "released" or "releasedmouse" => EnumItemUseCancelReason.ReleasedMouse,
                "dropped" => EnumItemUseCancelReason.Dropped,
                "changedslot" or "changeslot" => EnumItemUseCancelReason.ChangeSlot,
                "moved" or "movedaway" => EnumItemUseCancelReason.MovedAway,
                "death" => EnumItemUseCancelReason.Death,
                "destroyed" => EnumItemUseCancelReason.Destroyed,
                "openedgui" => EnumItemUseCancelReason.OpenedGui,
                _ => throw new ApiError(400, $"reason must be released, dropped, changedslot, moved, death, destroyed, or openedgui, got '{reasonStr}'"),
            };

            long? entityId = LngOpt(body, "entityId");
            double? bx = Dbl(body, "x"), by = Dbl(body, "y"), bz = Dbl(body, "z");
            if ((bx != null || by != null || bz != null) && (bx == null || by == null || bz == null))
                throw new ApiError(400, "x, y, and z must all be provided");

            if (requestedSlot is int targetSlot)
            {
                await GameAccess.OnServer(sapi => ServerPlayer(sapi).InventoryManager.ActiveHotbarSlotNumber = targetSlot);
                await GameAccess.OnClient(capi =>
                {
                    var mgr = capi.World?.Player?.InventoryManager
                        ?? throw new ApiError(409, "client player inventory is not ready");
                    return mgr.ActiveHotbarSlotNumber = targetSlot;
                });
            }

            BlockSelection MakeBlockSel(double x, double y, double z)
            {
                int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
                return new BlockSelection
                {
                    Position = new BlockPos(ix, iy, iz),
                    Face = BlockFacing.UP,
                    HitPosition = new Vec3d(0.5, 0.5, 0.5)
                };
            }

            static EntitySelection MakeEntitySel(IWorldAccessor world, long? id)
            {
                if (id is not long eid) return null;
                var e = world.GetEntityById(eid) ?? throw new ApiError(404, $"entity {eid} not found");
                return new EntitySelection { Entity = e, Position = new Vec3d(0, 0.5, 0) };
            }

            static string[] ReadAnims(EntityAgent ea) =>
                ea?.AnimManager?.ActiveAnimationsByAnimCode?.Keys?.OrderBy(k => k, StringComparer.Ordinal).ToArray()
                ?? Array.Empty<string>();

            static int ReadRenderVariant(ItemStack stack) =>
                stack == null ? 0
                : (stack.TempAttributes.HasAttribute("renderVariant")
                    ? stack.TempAttributes.GetInt("renderVariant")
                    : stack.Attributes.GetInt("renderVariant", 0));

            async Task<(int slot, string code)> SyncActiveSlotAsync()
            {
                var expected = await GameAccess.OnServer(sapi =>
                {
                    var p = ServerPlayer(sapi);
                    var active = p.InventoryManager.ActiveHotbarSlot;
                    var col = active?.Itemstack?.Collectible ?? throw new ApiError(400, "active slot is empty");
                    return (slot: p.InventoryManager.ActiveHotbarSlotNumber, code: col.Code.ToString());
                });

                bool clientSynced = false;
                for (int i = 0; i < 40; i++)
                {
                    clientSynced = await GameAccess.OnClient(capi =>
                    {
                        var mgr = capi.World?.Player?.InventoryManager
                            ?? throw new ApiError(409, "client player inventory is not ready");
                        var st = mgr.ActiveHotbarSlot?.Itemstack;
                        return mgr.ActiveHotbarSlotNumber == expected.slot
                            && st?.Collectible?.Code?.ToString() == expected.code;
                    });
                    if (clientSynced) break;
                    await Task.Delay(25);
                }
                if (!clientSynced) throw new ApiError(504, $"timed out waiting for client slot sync for {expected.code}");
                return expected;
            }

            if (action == "toolmode")
            {
                var expected = await SyncActiveSlotAsync();

                var clientMode = await GameAccess.OnClient(capi =>
                {
                    var player = capi.World.Player;
                    var active = player.InventoryManager.ActiveHotbarSlot;
                    var col = active?.Itemstack?.Collectible ?? throw new ApiError(400, "active slot is empty on client");
                    var cBlockSel = bx != null ? MakeBlockSel(bx.Value, by.Value, bz.Value) : null;
                    var modes = col.GetToolModes(active, player, cBlockSel);
                    if (modes == null || modes.Length == 0) throw new ApiError(400, $"{col.Code} has no tool modes");
                    if (mode.Value < 0 || mode.Value >= modes.Length) throw new ApiError(400, $"tool mode {mode.Value} out of range (0..{modes.Length - 1})");

                    col.SetToolMode(active, player, cBlockSel, mode.Value);
                    var pkt = new Packet_ToolMode { Mode = mode.Value };
                    if (cBlockSel != null)
                    {
                        pkt.X = cBlockSel.Position.X;
                        pkt.Y = cBlockSel.Position.InternalY;
                        pkt.Z = cBlockSel.Position.Z;
                        pkt.SelectionBoxIndex = cBlockSel.SelectionBoxIndex;
                        pkt.Face = cBlockSel.Face.Index;
                        pkt.HitX = Vintagestory.Common.CollectibleNet.SerializeDouble(cBlockSel.HitPosition.X);
                        pkt.HitY = Vintagestory.Common.CollectibleNet.SerializeDouble(cBlockSel.HitPosition.Y);
                        pkt.HitZ = Vintagestory.Common.CollectibleNet.SerializeDouble(cBlockSel.HitPosition.Z);
                    }
                    capi.Network.SendPacketClient(new Packet_Client { Id = 27, ToolMode = pkt });
                    active.MarkDirty();
                    return new
                    {
                        mode = mode.Value,
                        modeCode = modes[mode.Value]?.Code?.ToString(),
                        modeName = modes[mode.Value]?.Name,
                        modeCount = modes.Length,
                    };
                });

                int serverMode = -1;
                bool serverSynced = false;
                for (int i = 0; i < 40; i++)
                {
                    serverMode = await GameAccess.OnServer(sapi =>
                    {
                        var p = ServerPlayer(sapi);
                        var active = p.InventoryManager.ActiveHotbarSlot;
                        var col = active?.Itemstack?.Collectible;
                        var sBlockSel = bx != null ? MakeBlockSel(bx.Value, by.Value, bz.Value) : null;
                        return col?.GetToolMode(active, p, sBlockSel) ?? -1;
                    });
                    if (serverMode == mode.Value) { serverSynced = true; break; }
                    await Task.Delay(25);
                }
                if (!serverSynced) throw new ApiError(504, $"timed out waiting for server tool mode {mode.Value} on {expected.code}");

                return new
                {
                    action = "toolmode",
                    slot = expected.slot,
                    code = expected.code,
                    toolMode = serverMode,
                    modeCode = clientMode.modeCode,
                    modeName = clientMode.modeName,
                    modeCount = clientMode.modeCount,
                };
            }

            if (action == "attack")
            {
                return await GameAccess.OnServer<object>(sapi =>
                {
                    var player = ServerPlayer(sapi);
                    Entity target;
                    if (entityId is long id)
                    {
                        target = sapi.World.GetEntityById(id) ?? throw new ApiError(404, $"entity {id} not found");
                        if (target is EntityPlayer) throw new ApiError(400, "cannot attack player entity");
                        if (!target.Alive) throw new ApiError(400, $"entity {id} is not alive");
                    }
                    else
                    {
                        var anchor = bx != null ? new Vec3d(bx.Value, by.Value, bz.Value) : player.Entity.Pos.XYZ;
                        target = sapi.World.LoadedEntities.Values
                            .Where(e => e.Alive && e is EntityAgent && e is not EntityPlayer)
                            .Select(e => (entity: e, distSq: e.Pos.SquareDistanceTo(anchor)))
                            .Where(p => p.distSq <= 64.0)
                            .OrderBy(p => p.distSq)
                            .Select(p => p.entity)
                            .FirstOrDefault() ?? throw new ApiError(404, "no alive entity within 8 blocks");
                    }

                    var box = target.SelectionBox;
                    var hitPos = box != null ? new Vec3d(box.XSize * 0.5, box.YSize * 0.5, box.ZSize * 0.5) : new Vec3d(0, 0.5, 0);
                    var active = player.InventoryManager.ActiveHotbarSlot;
                    var stack = active?.Itemstack;
                    var col = stack?.Collectible;
                    int maxDur = col != null && stack != null ? col.GetMaxDurability(stack) : 0;
                    int? durBefore = maxDur > 1 ? col.GetRemainingDurability(stack) : null;
                    float? hpBefore = ReadEntityHealth(target);

                    target.OnInteract(player.Entity, active, hitPos, EnumInteractMode.Attack);
                    active?.MarkDirty();

                    var afterStack = active?.Itemstack;
                    var afterCol = afterStack?.Collectible;
                    int afterMax = afterCol != null && afterStack != null ? afterCol.GetMaxDurability(afterStack) : 0;
                    int? durAfter = afterMax > 1 ? afterCol.GetRemainingDurability(afterStack) : null;

                    return new
                    {
                        action = "attack",
                        slot = player.InventoryManager.ActiveHotbarSlotNumber,
                        code = col?.Code?.ToString(),
                        entityId = target.EntityId,
                        entityCode = target.Code?.ToString(),
                        alive = target.Alive,
                        x = Math.Round(target.Pos.X, 2),
                        y = Math.Round(target.Pos.Y, 2),
                        z = Math.Round(target.Pos.Z, 2),
                        healthBefore = hpBefore,
                        healthAfter = ReadEntityHealth(target),
                        durabilityBefore = durBefore,
                        durabilityAfter = durAfter,
                    };
                });
            }

            Task<T> RunServerHeld<T>(Func<IServerPlayer, ItemSlot, CollectibleObject, BlockSelection, EntitySelection, T> fn) =>
                GameAccess.OnServer(sapi =>
                {
                    var p = ServerPlayer(sapi);
                    var active = p.InventoryManager.ActiveHotbarSlot;
                    var col = active?.Itemstack?.Collectible ?? throw new ApiError(400, "active slot is empty");
                    var res = fn(p, active, col, bx != null ? MakeBlockSel(bx.Value, by.Value, bz.Value) : null, MakeEntitySel(sapi.World, entityId));
                    active.MarkDirty();
                    return res;
                });

            Task<T> RunClientHeld<T>(Func<Vintagestory.API.Client.IClientPlayer, ItemSlot, CollectibleObject, BlockSelection, EntitySelection, T> fn) =>
                GameAccess.OnClient(capi =>
                {
                    var p = capi.World.Player;
                    var active = p.InventoryManager.ActiveHotbarSlot;
                    var col = active?.Itemstack?.Collectible ?? throw new ApiError(400, "active slot is empty on client");
                    var res = fn(p, active, col, bx != null ? MakeBlockSel(bx.Value, by.Value, bz.Value) : null, MakeEntitySel(capi.World, entityId));
                    active.MarkDirty();
                    return res;
                });

            if (action is "interact_start" or "interact_step" or "interact_cancel" or "interact_stop" || holdMs != null || cancelFlag != null)
            {
                var expected = await SyncActiveSlotAsync();

                async Task<(string serverHandling, string clientHandling, int serverRv, int clientRv, string[] anims, object inv)> DoStartAsync()
                {
                    var srv = await RunServerHeld((p, active, col, bSel, eSel) =>
                    {
                        var h = EnumHandHandling.NotHandled;
                        col.OnHeldInteractStart(active, p.Entity, bSel, eSel, true, ref h);
                        return (handling: h.ToString(), rv: ReadRenderVariant(active.Itemstack), inv: BuildInventorySnapshot(p));
                    });
                    var cli = await RunClientHeld((p, active, col, bSel, eSel) =>
                    {
                        var h = EnumHandHandling.NotHandled;
                        col.OnHeldInteractStart(active, p.Entity, bSel, eSel, true, ref h);
                        return (handling: h.ToString(), rv: ReadRenderVariant(active.Itemstack), anims: ReadAnims(p.Entity));
                    });
                    return (srv.handling, cli.handling, srv.rv, cli.rv, cli.anims, srv.inv);
                }

                async Task<(bool serverCont, bool clientCont, int serverRv, int clientRv, string[] anims)> DoStepAsync(double sec)
                {
                    var srv = await RunServerHeld((p, active, col, bSel, eSel) =>
                        (cont: col.OnHeldInteractStep((float)sec, active, p.Entity, bSel, eSel), rv: ReadRenderVariant(active.Itemstack)));
                    var cli = await RunClientHeld((p, active, col, bSel, eSel) =>
                        (cont: col.OnHeldInteractStep((float)sec, active, p.Entity, bSel, eSel), rv: ReadRenderVariant(active.Itemstack), anims: ReadAnims(p.Entity)));
                    return (srv.cont, cli.cont, srv.rv, cli.rv, cli.anims);
                }

                async Task<object> DoCancelAsync(double sec)
                {
                    var srv = await RunServerHeld((p, active, col, bSel, eSel) =>
                        (cancelled: col.OnHeldInteractCancel((float)sec, active, p.Entity, bSel, eSel, cancelReason),
                         rv: ReadRenderVariant(active.Itemstack),
                         inv: BuildInventorySnapshot(p)));
                    var cli = await RunClientHeld((p, active, col, bSel, eSel) =>
                        (cancelled: col.OnHeldInteractCancel((float)sec, active, p.Entity, bSel, eSel, cancelReason),
                         rv: ReadRenderVariant(active.Itemstack),
                         anims: ReadAnims(p.Entity)));
                    return new
                    {
                        action = "interact_cancel",
                        slot = expected.slot,
                        code = expected.code,
                        secondsUsed = sec,
                        cancelled = true,
                        reason = cancelReason.ToString(),
                        serverCancelled = srv.cancelled,
                        clientCancelled = cli.cancelled,
                        serverRenderVariant = srv.rv,
                        renderVariant = cli.rv,
                        activeAnimations = cli.anims,
                        inventory = srv.inv,
                    };
                }

                async Task<object> DoStopAsync(string reportedAction, double sec)
                {
                    var cli = await RunClientHeld((p, active, col, bSel, eSel) =>
                    {
                        col.OnHeldInteractStop((float)sec, active, p.Entity, bSel, eSel);
                        return (rv: ReadRenderVariant(active.Itemstack), anims: ReadAnims(p.Entity));
                    });
                    var srv = await RunServerHeld((p, active, col, bSel, eSel) =>
                    {
                        col.OnHeldInteractStop((float)sec, active, p.Entity, bSel, eSel);
                        return (rv: ReadRenderVariant(active.Itemstack), inv: BuildInventorySnapshot(p));
                    });
                    return new
                    {
                        action = reportedAction,
                        slot = expected.slot,
                        code = expected.code,
                        secondsUsed = sec,
                        serverRenderVariant = srv.rv,
                        renderVariant = cli.rv,
                        activeAnimations = cli.anims,
                        inventory = srv.inv,
                    };
                }

                if (action == "interact_start")
                {
                    var r = await DoStartAsync();
                    return new
                    {
                        action = "interact_start",
                        slot = expected.slot,
                        code = expected.code,
                        serverHandling = r.serverHandling,
                        clientHandling = r.clientHandling,
                        serverRenderVariant = r.serverRv,
                        renderVariant = r.clientRv,
                        activeAnimations = r.anims,
                        inventory = r.inv,
                    };
                }
                if (action == "interact_step")
                {
                    double secondsUsed = reqSecondsUsed ?? 0.25;
                    var r = await DoStepAsync(secondsUsed);
                    return new
                    {
                        action = "interact_step",
                        slot = expected.slot,
                        code = expected.code,
                        secondsUsed,
                        serverContinue = r.serverCont,
                        clientContinue = r.clientCont,
                        serverRenderVariant = r.serverRv,
                        renderVariant = r.clientRv,
                        activeAnimations = r.anims,
                    };
                }
                if (action == "interact_cancel")
                    return await DoCancelAsync(reqSecondsUsed ?? 0.25);
                if (action == "interact_stop")
                    return await DoStopAsync("interact_stop", reqSecondsUsed ?? 0.65);

                double totalSeconds = (holdMs ?? (cancelFlag == true ? 250 : 650)) / 1000.0;
                double finalSeconds = reqSecondsUsed ?? totalSeconds;
                await DoStartAsync();
                int steps = Math.Max(1, Math.Min(20, (int)Math.Ceiling(Math.Max(totalSeconds, 0.05) / 0.1)));
                for (int stepIdx = 1; stepIdx <= steps; stepIdx++)
                {
                    await DoStepAsync(totalSeconds * stepIdx / steps);
                    if (holdMs is int ms && ms > 0)
                        await Task.Delay(Math.Clamp(ms / steps, 5, 100));
                }
                return cancelFlag == true
                    ? await DoCancelAsync(finalSeconds)
                    : await DoStopAsync("interact", finalSeconds);
            }

            return await GameAccess.OnServer<object>(sapi =>
            {
                var player = ServerPlayer(sapi);
                var active = player.InventoryManager.ActiveHotbarSlot;
                var stack = active?.Itemstack ?? throw new ApiError(400, "active slot is empty");
                var col = stack.Collectible ?? throw new ApiError(400, "active slot has no collectible");
                string codeBefore = col.Code?.ToString();
                var blockSel = bx != null ? MakeBlockSel(bx.Value, by.Value, bz.Value) : null;
                EntitySelection entitySel = null;
                if (entityId is long eid)
                {
                    var e = sapi.World.GetEntityById(eid) ?? throw new ApiError(404, $"entity {eid} not found");
                    entitySel = new EntitySelection { Entity = e, Position = new Vec3d(0, 0.5, 0) };
                }

                var handling = EnumHandHandling.NotHandled;
                col.OnHeldInteractStart(active, player.Entity, blockSel, entitySel, true, ref handling);
                active.MarkDirty();

                return new
                {
                    action = "interact",
                    slot = player.InventoryManager.ActiveHotbarSlotNumber,
                    codeBefore,
                    handling = handling.ToString(),
                    inventory = BuildInventorySnapshot(player),
                };
            });
        }

        /// <summary>A block entity's saved data, as its own save writes it (ToTreeAttributes), as text.</summary>
        static Dictionary<string, string> BlockEntityData(BlockEntity be)
        {
            if (be == null) return null;
            var tree = new TreeAttribute();
            be.ToTreeAttributes(tree);
            // Empty beds store a StringAttribute whose value is null.
            // ScalarAttribute.ToString dereferences that value. Preserve the native null.
            return tree.Keys.Where(k => k is not ("posx" or "posy" or "posz" or "blockCode"))
                .ToDictionary(k => k, k => tree[k] is StringAttribute text ? text.value : tree[k]?.ToString());
        }

        /// <summary>Extracts up to 24 typed top-level scalar attributes from a BlockEntity for structured inspection.</summary>
        static Dictionary<string, object> DescribeBlockEntityAttributes(BlockEntity be)
        {
            if (be == null) return null;
            var tree = new TreeAttribute();
            be.ToTreeAttributes(tree);
            var attrs = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var key in tree.Keys)
            {
                if (key is "posx" or "posy" or "posz" or "blockCode") continue;
                object scalar = tree[key] switch
                {
                    IntAttribute v => v.value,
                    LongAttribute v => v.value,
                    FloatAttribute v => Math.Round(v.value, 4),
                    DoubleAttribute v => Math.Round(v.value, 4),
                    BoolAttribute v => v.value,
                    StringAttribute v => v.value,
                    _ => null,
                };
                if (scalar == null && tree[key] is not StringAttribute) continue;
                attrs[key] = scalar;
                if (attrs.Count >= 24) break;
            }
            return attrs.Count > 0 ? attrs : null;
        }

        static Task<object> GetSelect() => Task.FromResult<object>(new { ok = true, selection = ViewportControl.SnapshotSelection() });

        static async Task<object> BuildTypeInfoAsync(string code) => string.IsNullOrWhiteSpace(code) ? null : new
        {
            server = GameAccess.Server != null ? await GameAccess.OnServer(sapi => TypeInfo(sapi.World, code, ServerPlayer(sapi))) : null,
            client = await GameAccess.OnClient(capi => TypeInfo(capi.World, code, capi.World.Player)),
        };

        static async Task<object> BuildBlockSelectionAsync(int seq, string mode, int bx, int by, int bz, System.Text.Json.Nodes.JsonObject hitBlock = null, double? range = null, JsonNode screen = null)
        {
            System.Text.Json.Nodes.JsonObject srv = null;
            System.Text.Json.Nodes.JsonObject blockInfo = null;
            if (GameAccess.Server != null)
            {
                blockInfo = JsonSerializer.SerializeToNode(await GetBlock(new BlockPos(bx, by, bz), null), json)?.AsObject();
                srv = blockInfo?["server"]?.AsObject();
            }
            else
            {
                blockInfo = JsonSerializer.SerializeToNode(await GameAccess.OnClient(capi =>
                {
                    var bp = new BlockPos(bx, by, bz);
                    var block = capi.World.BlockAccessor.GetBlock(bp);
                    var be = capi.World.BlockAccessor.GetBlockEntity(bp);
                    return new
                    {
                        block = block?.Code?.ToString(),
                        id = block?.Id,
                        cls = block?.GetType().Name,
                        asm = LiveMod.BuildOf(block?.GetType().Assembly),
                        blockEntity = be?.GetType().Name,
                        blockEntityAsm = LiveMod.BuildOf(be?.GetType().Assembly),
                        blockLight = capi.World.BlockAccessor.GetLightLevel(bp, EnumLightLevelType.OnlyBlockLight),
                    };
                }), json)?.AsObject();
            }
            var code = srv?["block"]?.GetValue<string>() ?? blockInfo?["block"]?.GetValue<string>() ?? hitBlock?["code"]?.GetValue<string>();
            var typeInfo = await BuildTypeInfoAsync(code);
            return new
            {
                ok = true,
                seq,
                kind = "block",
                mode,
                range,
                screen,
                block = new
                {
                    x = bx,
                    y = by,
                    z = bz,
                    code,
                    id = srv?["id"]?.GetValue<int>() ?? blockInfo?["id"]?.GetValue<int>() ?? hitBlock?["id"]?.GetValue<int>(),
                    face = hitBlock?["face"]?.GetValue<string>(),
                    cls = hitBlock?["cls"]?.GetValue<string>() ?? blockInfo?["cls"]?.GetValue<string>(),
                    asm = srv?["asm"]?.GetValue<string>() ?? blockInfo?["asm"]?.GetValue<string>() ?? hitBlock?["asm"]?.GetValue<string>(),
                    blockEntity = srv?["blockEntity"]?.GetValue<string>() ?? blockInfo?["blockEntity"]?.GetValue<string>() ?? hitBlock?["blockEntity"]?.GetValue<string>(),
                    blockEntityAsm = srv?["blockEntityAsm"]?.GetValue<string>() ?? blockInfo?["blockEntityAsm"]?.GetValue<string>() ?? hitBlock?["blockEntityAsm"]?.GetValue<string>(),
                    light = srv?["light"]?.GetValue<int>() ?? blockInfo?["blockLight"]?.GetValue<int>() ?? hitBlock?["light"]?.GetValue<int>(),
                    attributes = srv?["attributes"],
                    blockEntityData = srv?["blockEntityData"],
                    hit = hitBlock?["hit"],
                },
                entity = (object)null,
                typeInfo,
            };
        }

        static async Task<object> BuildEntitySelectionAsync(int seq, string mode, long id, System.Text.Json.Nodes.JsonObject hitEntity = null, double? range = null, JsonNode screen = null)
        {
            var carriers = new CarrierView();
            bool srvIsPlayer = false, cliIsPlayer = false;
            object PlayerSummary(Entity e) => new
            {
                id = e.EntityId,
                code = e.Code?.ToString(),
                cls = e.GetType().Name,
                asm = LiveMod.BuildOf(e.GetType().Assembly),
                x = Math.Round(e.Pos.X, 2),
                y = Math.Round(e.Pos.Y, 2),
                z = Math.Round(e.Pos.Z, 2),
                alive = e.Alive,
                isPlayer = true,
            };
            object srvObj = GameAccess.Server != null
                ? await GameAccess.OnServer(sapi =>
                {
                    var e = sapi.World.GetEntityById(id);
                    if (e == null) return null;
                    if (e is EntityPlayer) { srvIsPlayer = true; return PlayerSummary(e); }
                    return Entities(new[] { e }, null, 1, null, carriers.Server).Items.FirstOrDefault();
                })
                : null;
            var cliObj = await GameAccess.OnClient(capi =>
            {
                var e = capi.World.GetEntityById(id);
                if (e == null) return null;
                if (e is EntityPlayer) { cliIsPlayer = true; return PlayerSummary(e); }
                return Entities(new[] { e }, null, 1, null, carriers.Client).Items.FirstOrDefault();
            });
            if (srvObj == null && cliObj == null && hitEntity == null)
                throw new ApiError(404, $"no loaded entity {id}");
            var summary = JsonSerializer.SerializeToNode(srvObj ?? cliObj, json)?.AsObject();
            var code = hitEntity?["code"]?.GetValue<string>() ?? summary?["code"]?.GetValue<string>();
            var typeInfo = await BuildTypeInfoAsync(code);
            return new
            {
                ok = true,
                seq,
                kind = "entity",
                mode,
                range,
                screen,
                entity = new
                {
                    id,
                    code,
                    cls = hitEntity?["cls"]?.GetValue<string>() ?? summary?["cls"]?.GetValue<string>(),
                    asm = hitEntity?["asm"]?.GetValue<string>() ?? summary?["asm"]?.GetValue<string>(),
                    alive = hitEntity?["alive"]?.GetValue<bool>() ?? summary?["alive"]?.GetValue<bool>(),
                    isPlayer = srvIsPlayer || cliIsPlayer || (hitEntity?["isPlayer"]?.GetValue<bool>() == true),
                    x = hitEntity?["x"]?.GetValue<double>() ?? summary?["x"]?.GetValue<double>(),
                    y = hitEntity?["y"]?.GetValue<double>() ?? summary?["y"]?.GetValue<double>(),
                    z = hitEntity?["z"]?.GetValue<double>() ?? summary?["z"]?.GetValue<double>(),
                    hit = hitEntity?["hit"],
                    server = srvObj,
                    client = cliObj,
                },
                block = (object)null,
                typeInfo,
            };
        }

        static async Task<object> SelectTarget(JsonNode body)
        {
            var reqKind = Str(body, "kind")?.Trim().ToLowerInvariant();
            if (reqKind == "entity")
            {
                long id = LngOpt(body, "id") ?? (IntOpt(body, "id") is int i ? i : throw new ApiError(400, "id is required for entity selection"));
                var payload = await BuildEntitySelectionAsync(
                    Interlocked.Increment(ref ViewportControl.SelectionSeq),
                    ViewportControl.Current.ToString().ToLowerInvariant(),
                    id);
                ViewportControl.RecordSelection(payload);
                await GameAccess.OnClient(_ => { Handles.Pick(id); return 0; });
                return payload;
            }

            if (reqKind == "block")
            {
                int bx = IntOpt(body, "bx") ?? IntOpt(body, "x") ?? throw new ApiError(400, "x/bx is required for block selection");
                int by = IntOpt(body, "by") ?? IntOpt(body, "y") ?? throw new ApiError(400, "y/by is required for block selection");
                int bz = IntOpt(body, "bz") ?? IntOpt(body, "z") ?? throw new ApiError(400, "z/bz is required for block selection");
                var payload = await BuildBlockSelectionAsync(
                    Interlocked.Increment(ref ViewportControl.SelectionSeq),
                    ViewportControl.Current.ToString().ToLowerInvariant(),
                    bx, by, bz);
                ViewportControl.RecordSelection(payload);
                await GameAccess.OnClient(_ => { Handles.Pick(new BlockPos(bx, by, bz)); return 0; });
                return payload;
            }

            if (!string.IsNullOrWhiteSpace(reqKind))
                throw new ApiError(400, $"kind must be 'block' or 'entity', got '{reqKind}'");

            int? px = IntOpt(body, "x");
            int? py = IntOpt(body, "y");
            double? nx = Dbl(body, "nx");
            double? ny = Dbl(body, "ny");
            double range = Dbl(body, "range") ?? 64.0;
            bool includeSelf = Bool(body, "includeSelf", false);

            var picked = await GameAccess.OnClient(capi => ViewportControl.PickScreen(capi, px, py, nx, ny, range, includeSelf));
            var rootNode = JsonSerializer.SerializeToNode(picked, json)?.AsObject();
            string hitKind = rootNode?["kind"]?.GetValue<string>() ?? "none";

            object finalPayload;
            if (hitKind == "block" && rootNode["block"] is System.Text.Json.Nodes.JsonObject bObj)
            {
                finalPayload = await BuildBlockSelectionAsync(
                    rootNode["seq"].GetValue<int>(),
                    rootNode["mode"]?.GetValue<string>(),
                    bObj["x"].GetValue<int>(),
                    bObj["y"].GetValue<int>(),
                    bObj["z"].GetValue<int>(),
                    bObj,
                    rootNode["range"]?.GetValue<double>(),
                    rootNode["screen"]);
            }
            else if (hitKind == "entity" && rootNode["entity"] is System.Text.Json.Nodes.JsonObject eObj)
            {
                finalPayload = await BuildEntitySelectionAsync(
                    rootNode["seq"].GetValue<int>(),
                    rootNode["mode"]?.GetValue<string>(),
                    eObj["id"].GetValue<long>(),
                    eObj,
                    rootNode["range"]?.GetValue<double>(),
                    rootNode["screen"]);
            }
            else
            {
                finalPayload = picked;
            }

            ViewportControl.RecordSelection(finalPayload);
            return finalPayload;
        }

        // One request, server callback first. Only immutable identity
        // values cross threads. Read each inventory on its own game thread.
        // A partial selector must never fall back to listing the whole world. Return
        // just the selected identity and inventory, without any watched attributes.
        static async Task<object> CarrierCondition(string code, string world, string requestedId)
        {
            if (string.IsNullOrWhiteSpace(code) || !long.TryParse(requestedId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long id) || id <= 0)
                throw new ApiError(400, "Carrier condition requires code, positive condition_id and condition_world.");
            if (code.Contains('*'))
                throw new ApiError(400, "Carrier condition requires an exact entity code (wildcards are not allowed).");
            var view = new CarrierView { Inspect = true };
            object[] One(Entity e, System.Func<Entity, object> read)
            {
                if (e == null || e is EntityPlayer || e.EntityId != id || e.Code?.ToString() != code)
                    return Array.Empty<object>();
                if (e is EntityItem)
                    return e.Alive ? new object[] { new { id, code, droppedStack = read(e) } } : Array.Empty<object>();
                return new object[] { new { id, code, villagerInventory = read(e) } };
            }
            var server = await GameAccess.OnServer(sapi =>
            {
                if (world == null || world != Checks.TestWorld.Token ||
                    !System.Text.RegularExpressions.Regex.IsMatch(world, @"\Avs-live-test-[0-9a-f]{10}\z") ||
                    sapi.WorldManager.SaveGame?.WorldName != world || string.IsNullOrWhiteSpace(sapi.World.SavegameIdentifier))
                    throw new ApiError(403, "Carrier condition requires the active isolated test world.");
                sapi.World.LoadedEntities.TryGetValue(id, out var entity);
                return One(entity, view.Server);
            });
            var client = server.Length == 0 ? Array.Empty<object>() : await GameAccess.OnClient(capi =>
            {
                capi.World.LoadedEntities.TryGetValue(id, out var entity);
                return One(entity, view.Client);
            });
            return new { server, client };
        }

        sealed class CarrierView
        {
            internal bool Inspect { get; init; }
            readonly string token = Checks.TestWorld.Token;
            readonly HashSet<(long Id, string Code, string Save)> observed = new();

            internal object Server(Entity e)
            {
                if (e is EntityPlayer || string.IsNullOrEmpty(token) || token != Checks.TestWorld.Token ||
                    !System.Text.RegularExpressions.Regex.IsMatch(token, @"\Avs-live-test-[0-9a-f]{10}\z") ||
                    e.Api is not ICoreServerAPI server || !ReferenceEquals(e.World, server.World) ||
                    server.WorldManager.SaveGame?.WorldName != token) return null;

                var snapshot = Inspect && e is EntityItem item ? Drop(item) : Read(e, Inspect);
                if (snapshot != null && e.Code != null && !string.IsNullOrWhiteSpace(e.World.SavegameIdentifier))
                    observed.Add((e.EntityId, e.Code.ToString(), e.World.SavegameIdentifier));
                return snapshot;
            }

            internal object Client(Entity e)
            {
                if (observed.Count == 0 || token != Checks.TestWorld.Token || e is EntityPlayer || e.Code == null ||
                    e.Api is not Vintagestory.API.Client.ICoreClientAPI client || !client.IsSinglePlayer ||
                    !ReferenceEquals(e.World, client.World) ||
                    !observed.Contains((e.EntityId, e.Code.ToString(), e.World.SavegameIdentifier))) return null;
                return Inspect && e is EntityItem item ? Drop(item) : Read(e);
            }

            // Only the targeted inspection uses this projection. Avoid
            // resolution callbacks, custom subclasses and stack attributes.
            static object Drop(EntityItem item)
            {
                if (item.GetType() != typeof(EntityItem) || !item.Alive) return null;
                var stack = item.Slot?.Itemstack;
                var code = stack?.Collectible?.Code?.ToString();
                if (string.IsNullOrEmpty(code) || stack.StackSize <= 0) return null;
                return new { code, count = stack.StackSize };
            }

            // Do not bind the survival assembly at hook startup. A missing or
            // ambiguous native carrier is unavailable, never an empty pack.
            static object Read(Entity e, bool inspect = false)
            {
                if (e.SidedProperties?.Behaviors == null) return null;
                IInventory found = null;
                foreach (var behavior in e.SidedProperties.Behaviors)
                {
                    var type = behavior.GetType();
                    if (type.FullName != "Vintagestory.GameContent.EntityBehaviorVillagerInv" ||
                        type.Assembly.GetName().Name != "VSSurvivalMod") continue;
                    if (found != null || !ReferenceEquals(behavior.entity, e) ||
                        EngineAccess.Property(type, "Inventory")?.GetValue(behavior) is not IInventory slots) return null;
                    found = slots;
                }
                return found == null ? null : SlotSummary(found, world: e.World, carried: inspect);
            }
        }

        static bool IsTaskAiBehavior(Type t)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                if (cur.FullName == "Vintagestory.GameContent.EntityBehaviorTaskAI" &&
                    cur.Assembly.GetName().Name == "VSEssentials")
                    return true;
            }
            return false;
        }

        static object ReadEntityAiTasks(Entity e)
        {
            if (e?.SidedProperties?.Behaviors == null) return null;
            foreach (var b in e.SidedProperties.Behaviors)
            {
                var bt = b?.GetType();
                if (bt == null || !IsTaskAiBehavior(bt)) continue;
                var mgr = EngineAccess.Field(bt, "TaskManager")?.GetValue(b);
                if (mgr == null) return null;
                var mt = mgr.GetType();

                static object ProjectTask(object task)
                {
                    if (task == null) return null;
                    var tt = task.GetType();
                    string rawId = EngineAccess.Property(tt, "Id")?.GetValue(task) as string;
                    string profiler = EngineAccess.Property(tt, "ProfilerName")?.GetValue(task) as string;
                    string id = !string.IsNullOrWhiteSpace(rawId)
                        ? rawId
                        : (profiler?.StartsWith("task-startexecute-", StringComparison.OrdinalIgnoreCase) == true
                            ? profiler["task-startexecute-".Length..]
                            : (profiler ?? tt.Name));
                    int slot = EngineAccess.Property(tt, "Slot")?.GetValue(task) is int s ? s : 0;
                    double prio = EngineAccess.Property(tt, "Priority")?.GetValue(task) is float f
                        ? Math.Round(f, 3)
                        : (EngineAccess.Property(tt, "Priority")?.GetValue(task) is double d ? Math.Round(d, 3) : 0);
                    return new
                    {
                        id,
                        slot,
                        priority = prio,
                        type = tt.Name,
                    };
                }

                var configured = new List<object>();
                if (EngineAccess.Property(mt, "AllTasks")?.GetValue(mgr) is System.Collections.IEnumerable allTasks)
                    foreach (var t in allTasks)
                        if (ProjectTask(t) is { } ai) configured.Add(ai);

                var active = new List<object>();
                if (EngineAccess.Property(mt, "ActiveTasksBySlot")?.GetValue(mgr) is System.Collections.IEnumerable activeTasks)
                    foreach (var t in activeTasks)
                        if (ProjectTask(t) is { } ai) active.Add(ai);

                return new { configured, active };
            }
            return null;
        }

        // match exact codes or '*' globs (defaulting to game: domain when no ':' or leading '*').
        internal static bool MatchesEntityCode(string code, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return true;
            if (string.IsNullOrEmpty(code)) return false;
            if (pattern.IndexOf('*') < 0)
            {
                return string.Equals(code, pattern, StringComparison.OrdinalIgnoreCase)
                    || (!pattern.Contains(':') && string.Equals(code, "game:" + pattern, StringComparison.OrdinalIgnoreCase));
            }
            string effective = (!pattern.Contains(':') && !pattern.StartsWith('*')) ? "game:" + pattern : pattern;
            return WildcardGlobMatch(effective, code);
        }

        static bool WildcardGlobMatch(string pattern, string text)
        {
            int pi = 0, ti = 0, starIdx = -1, matchIdx = 0;
            while (ti < text.Length)
            {
                if (pi < pattern.Length && char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti]))
                {
                    pi++;
                    ti++;
                }
                else if (pi < pattern.Length && pattern[pi] == '*')
                {
                    starIdx = pi++;
                    matchIdx = ti;
                }
                else if (starIdx >= 0)
                {
                    pi = starIdx + 1;
                    ti = ++matchIdx;
                }
                else return false;
            }
            while (pi < pattern.Length && pattern[pi] == '*') pi++;
            return pi == pattern.Length;
        }

        /// <summary>Loaded entities on one side, filtered by exact code or '*' glob and ordered closest-first when player position is known.</summary>
        static (List<object> Items, int Total, string SortedBy) Entities(
            IEnumerable<Entity> all,
            string pattern,
            int limit,
            Vec3d origin,
            System.Func<Entity, object> inventory)
        {
            var matched = all.Where(e => e != null && e is not EntityPlayer && MatchesEntityCode(e.Code?.ToString(), pattern)).ToList();
            int total = matched.Count;

            static double DistSq(Entity e, Vec3d o)
            {
                double dx = e.Pos.X - o.X, dy = e.Pos.Y - o.Y, dz = e.Pos.Z - o.Z;
                return dx * dx + dy * dy + dz * dz;
            }

            IOrderedEnumerable<Entity> ordered = origin != null
                ? matched.OrderBy(e => DistSq(e, origin)).ThenBy(e => e.EntityId)
                : matched.OrderBy(e => e.EntityId);
            string sortedBy = origin != null ? "distance" : "id";

            var items = ordered
                .Take(limit)
                .Select(e => (object)new
                {
                    id = e.EntityId,
                    code = e.Code?.ToString(),
                    cls = e.GetType().Name,
                    asm = LiveMod.BuildOf(e.GetType().Assembly),
                    behaviors = e.SidedProperties?.Behaviors?.Select(b => $"{b.PropertyName()} ({LiveMod.BuildOf(b.GetType().Assembly)})").ToList(),
                    aiTasks = ReadEntityAiTasks(e),
                    x = Math.Round(e.Pos.X, 2),
                    y = Math.Round(e.Pos.Y, 2),
                    z = Math.Round(e.Pos.Z, 2),
                    distance = origin != null ? Math.Round(Math.Sqrt(DistSq(e, origin)), 2) : (double?)null,
                    alive = e.Alive,
                    animations = e.AnimManager?.ActiveAnimationsByAnimCode?.Keys?.OrderBy(k => k, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>(),
                    health = e.WatchedAttributes?.GetTreeAttribute("health") is { } ht
                        ? new { current = ht.GetFloat("currenthealth"), max = ht.GetFloat("maxhealth"), baseMax = ht.GetFloat("basemaxhealth") }
                        : null,
                    watched = e.WatchedAttributes?.Keys?.Where(k => k.Contains(':')).ToDictionary(k => k, k => e.WatchedAttributes[k]?.ToString()),
                    villagerInventory = inventory(e),
                })
                .ToList();

            return (items, total, sortedBy);
        }

        // The Outliner offers mod-defined creatures contributed by the current world's mods.
        // Recompute the preview on the server thread before changing anything.
        static IEnumerable<EntityProperties> Placeable(ICoreServerAPI api)
        {
            var domains = WorldMods.Members.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return api.World.EntityTypes.Where(t => t?.Code != null && t.Code.Domain != "game" &&
                domains.Contains(t.Code.Domain) && t.CollisionBoxSize.X is > 0 and <= 4 &&
                t.CollisionBoxSize.Y is > 0 and <= 5 && t.Server != null);
        }

        static object Placement(ICoreServerAPI api)
        {
            if (!GameAccess.InWorld || JoinRecovery.Blocked != null ||
                api.WorldManager.SaveGame.WorldName?.StartsWith("vs-live-", StringComparison.Ordinal) != true)
                return null;
            var player = ServerPlayer(api);
            if (player.Entity.Pos.Dimension != 0) return null;
            var p = PlacementTarget(player);
            return new { x = p.X, y = p.Y, z = p.Z, codes = Placeable(api).Select(t => t.Code.ToString()).Distinct().Order().ToArray() };
        }

        static BlockPos PlacementTarget(IServerPlayer player) => player.Entity.Pos.HorizontalAheadCopy(3).AsBlockPos;

        static object Place(ICoreServerAPI api, JsonNode body)
        {
            JoinRecovery.Check();
            var world = api.WorldManager.SaveGame.WorldName;
            if (!GameAccess.InWorld || world?.StartsWith("vs-live-", StringComparison.Ordinal) != true ||
                Str(body, "world") != world || Int(body, "process", -1) != Environment.ProcessId)
                throw new ApiError(409, "Refresh the Outliner in the current editor world.");
            var code = Str(body, "code");
            var type = Placeable(api).SingleOrDefault(t => t.Code.ToString() == code)
                ?? throw new ApiError(400, "Choose an available mod creature.");
            var player = ServerPlayer(api);
            var p = PlacementTarget(player);
            if (player.Entity.Pos.Dimension != 0 || p.X != Need(body, "x") || p.Y != Need(body, "y") || p.Z != Need(body, "z"))
                throw new ApiError(409, "Player moved. Check the new position and try again.");
            var map = api.World.BlockAccessor;
            bool Clear(BlockPos at) => map.GetChunkAtBlockPos(at) != null && map.GetBlock(at).Id == 0;
            var ground = p.DownCopy();
            int reqHeight = Math.Max(2, (int)Math.Ceiling(type.CollisionBoxSize.Y));
            bool airClear = true;
            for (int dy = 0; dy < reqHeight; dy++)
            {
                if (!Clear(new BlockPos(p.X, p.Y + dy, p.Z, p.dimension)))
                {
                    airClear = false;
                    break;
                }
            }
            if (!airClear || map.GetChunkAtBlockPos(ground) == null ||
                !map.GetBlock(ground).SideSolid[BlockFacing.UP.Index] ||
                api.World.Claims.TestAccess(player, p, EnumBlockAccessFlags.BuildOrBreak) != EnumWorldAccessResponse.Granted)
                throw new ApiError(409, $"Face level ground with {reqHeight} air blocks above it.");
            var box = type.SpawnCollisionBox;
            var x = p.X + .5;
            var z = p.Z + .5;
            if (api.World.LoadedEntities.Values.Any(e => e.Pos.Dimension == 0 && e.CollisionBox != null &&
                box.Intersects(e.CollisionBox, e.Pos.X - x, e.Pos.Y - p.Y, e.Pos.Z - z)))
                throw new ApiError(409, "That space is occupied. Face an empty spot.");
            return SpawnEntity(api, type, x, p.Y, z, out _);
        }

        sealed record RespawnRecord(long? oldId, long id, string code, string cls, string asm, double x, double y, double z);

        static async Task<object> RespawnEntity(JsonNode body)
        {
            JoinRecovery.Check();
            long? reqId = LngOpt(body, "id");
            string reqCode = Str(body, "code");
            bool spawnIfNone = Bool(body, "spawnIfNone", false);
            if (!reqId.HasValue && string.IsNullOrWhiteSpace(reqCode))
                throw new ApiError(400, "Provide entity 'id' or 'code' to respawn.");

            var respawned = await GameAccess.OnServer(sapi =>
            {
                var targets = new List<Entity>();
                if (reqId.HasValue)
                {
                    var single = sapi.World.GetEntityById(reqId.Value)
                        ?? throw new ApiError(404, $"no entity {reqId.Value}");
                    if (single is EntityPlayer)
                        throw new ApiError(400, "Cannot respawn a player entity.");
                    targets.Add(single);
                }
                else
                {
                    var loc = new AssetLocation(reqCode);
                    var targetType = sapi.World.GetEntityType(loc)
                        ?? throw new ApiError(404, $"no entity type {reqCode} in this world");
                    if ((loc.Domain == "game" && loc.Path.Equals("player", StringComparison.OrdinalIgnoreCase)) ||
                        string.Equals(targetType.Class, "EntityPlayer", StringComparison.OrdinalIgnoreCase))
                        throw new ApiError(400, "Cannot respawn a player entity.");
                    targets.AddRange(sapi.World.LoadedEntities.Values
                        .Where(e => e is not EntityPlayer && e.Code != null &&
                            string.Equals(e.Code.ToString(), reqCode, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => e.EntityId));
                }

                var records = new List<RespawnRecord>();
                foreach (var target in targets)
                {
                    long oldId = target.EntityId;
                    string code = target.Code?.ToString() ?? throw new ApiError(400, $"Entity #{oldId} has no code.");
                    double x = target.Pos.X, y = target.Pos.Y, z = target.Pos.Z;
                    int dim = target.Pos.Dimension;
                    float yaw = target.Pos.Yaw, pitch = target.Pos.Pitch;
                    var type = sapi.World.GetEntityType(target.Code)
                        ?? throw new ApiError(404, $"no entity type {code} in this world");

                    target.Die(EnumDespawnReason.Removed);

                    var fresh = sapi.ClassRegistry.CreateEntity(type);
                    if (fresh is EntityPlayer) throw new ApiError(400, "Cannot respawn a player entity.");
                    fresh.Pos.Dimension = dim;
                    fresh.Pos.SetPos(x, y, z);
                    fresh.Pos.Yaw = yaw;
                    fresh.Pos.Pitch = pitch;
                    sapi.World.SpawnEntity(fresh);
                    if (fresh.EntityId <= 0 || sapi.World.GetEntityById(fresh.EntityId) != fresh)
                        throw new ApiError(409, $"the server refused to spawn {code}");

                    records.Add(new RespawnRecord(oldId, fresh.EntityId, type.Code.ToString(),
                        fresh.GetType().Name, LiveMod.BuildOf(fresh.GetType().Assembly),
                        Math.Round(x, 2), Math.Round(y, 2), Math.Round(z, 2)));
                }

                if (records.Count == 0 && !string.IsNullOrWhiteSpace(reqCode) && spawnIfNone)
                {
                    var type = sapi.World.GetEntityType(new AssetLocation(reqCode))
                        ?? throw new ApiError(404, $"no entity type {reqCode} in this world");
                    var player = ServerPlayer(sapi);
                    var p = PlacementTarget(player);
                    double sx = p.X + 0.5, sy = p.Y, sz = p.Z + 0.5;
                    var map = sapi.World.BlockAccessor;
                    if (p.X < 0 || p.Z < 0 || p.Y < 0 || p.X >= map.MapSizeX || p.Z >= map.MapSizeZ || p.Y >= map.MapSizeY ||
                        map.GetChunkAtBlockPos(p) == null)
                        throw new ApiError(409, "spawn location is not loaded");
                    var fresh = sapi.ClassRegistry.CreateEntity(type);
                    if (fresh is EntityPlayer) throw new ApiError(400, "Cannot respawn a player entity.");
                    fresh.Pos.Dimension = player.Entity.Pos.Dimension;
                    fresh.Pos.SetPos(sx, sy, sz);
                    sapi.World.SpawnEntity(fresh);
                    if (fresh.EntityId <= 0 || sapi.World.GetEntityById(fresh.EntityId) != fresh)
                        throw new ApiError(409, $"the server refused to spawn {type.Code}");
                    records.Add(new RespawnRecord(null, fresh.EntityId, type.Code.ToString(),
                        fresh.GetType().Name, LiveMod.BuildOf(fresh.GetType().Assembly),
                        Math.Round(sx, 2), Math.Round(sy, 2), Math.Round(sz, 2)));
                }

                return records;
            });

            if (respawned.Count > 0)
            {
                var newIds = respawned.Select(r => r.id).ToHashSet();
                var oldIds = respawned.Where(r => r.oldId.HasValue).Select(r => r.oldId.Value).ToHashSet();
                for (int i = 0; i < 20; i++)
                {
                    bool ready = await GameAccess.OnClient(capi =>
                    {
                        var loaded = capi.World?.LoadedEntities;
                        if (loaded == null) return false;
                        return newIds.All(loaded.ContainsKey) && oldIds.All(oid => !loaded.ContainsKey(oid));
                    });
                    if (ready) break;
                    await Task.Delay(25);
                }
            }

            return new
            {
                ok = true,
                count = respawned.Count,
                respawned,
            };
        }

        static object ReadCharacterSide(ICoreAPI api, EntityPlayer eplayer)
        {
            var cs = api?.ModLoader?.GetModSystem("Vintagestory.GameContent.CharacterSystem");
            if (cs == null)
                return new { available = false };

            var t = cs.GetType();
            var classList = EngineAccess.Field(t, "characterClasses")?.GetValue(cs) as System.Collections.IList;
            var traitList = EngineAccess.Field(t, "traits")?.GetValue(cs) as System.Collections.IList;

            var classes = new List<object>();
            var activeClassTraits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string activeClass = eplayer?.WatchedAttributes?.GetString("characterClass", null);

            if (classList != null)
            {
                System.Reflection.FieldInfo fEnabled = null, fCode = null, fTraits = null, fGear = null;
                foreach (var cls in classList)
                {
                    if (cls == null) continue;
                    var ct = cls.GetType();
                    fEnabled ??= EngineAccess.Field(ct, "Enabled");
                    fCode ??= EngineAccess.Field(ct, "Code");
                    fTraits ??= EngineAccess.Field(ct, "Traits");
                    fGear ??= EngineAccess.Field(ct, "Gear");

                    string code = fCode?.GetValue(cls) as string;
                    bool enabled = fEnabled?.GetValue(cls) is bool eb && eb;
                    string[] traits = fTraits?.GetValue(cls) as string[] ?? Array.Empty<string>();
                    var gear = new List<object>();
                    if (fGear?.GetValue(cls) is System.Collections.IEnumerable gearSeq)
                    {
                        foreach (var g in gearSeq)
                        {
                            if (g is JsonItemStack jis)
                                gear.Add(new { type = jis.Type.ToString().ToLowerInvariant(), code = jis.Code?.ToString() });
                        }
                    }

                    if (!string.IsNullOrEmpty(activeClass) && string.Equals(code, activeClass, StringComparison.OrdinalIgnoreCase))
                        foreach (var tc in traits) if (!string.IsNullOrWhiteSpace(tc)) activeClassTraits.Add(tc);

                    classes.Add(new { code, enabled, traits, gear });
                }
            }

            var traitsOut = new List<object>();
            var activeStatKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "walkspeed", "maxhealthExtraPoints", "hungerrate", "miningSpeedMul",
                "meleeWeaponsDamage", "rangedWeaponsDamage", "healingeffectivness",
                "animalLootDropRate", "forageDropRate", "wildCropDropRate", "armorDurabilityLoss"
            };

            if (traitList != null)
            {
                System.Reflection.FieldInfo tfCode = null, tfType = null, tfAttrs = null;
                foreach (var tr in traitList)
                {
                    if (tr == null) continue;
                    var tt = tr.GetType();
                    tfCode ??= EngineAccess.Field(tt, "Code");
                    tfType ??= EngineAccess.Field(tt, "Type");
                    tfAttrs ??= EngineAccess.Field(tt, "Attributes");

                    string code = tfCode?.GetValue(tr) as string;
                    string trType = tfType?.GetValue(tr)?.ToString()?.ToLowerInvariant();
                    var attrs = new Dictionary<string, double>(StringComparer.Ordinal);
                    if (tfAttrs?.GetValue(tr) is System.Collections.IDictionary dict)
                    {
                        foreach (System.Collections.DictionaryEntry kv in dict)
                        {
                            if (kv.Key?.ToString() is not string k || kv.Value == null) continue;
                            double val = Convert.ToDouble(kv.Value, System.Globalization.CultureInfo.InvariantCulture);
                            attrs[k] = val;
                            if (!string.IsNullOrEmpty(code) && activeClassTraits.Contains(code))
                                activeStatKeys.Add(k);
                        }
                    }
                    traitsOut.Add(new { code, type = trType, attributes = attrs });
                }
            }

            var stats = new Dictionary<string, double>(StringComparer.Ordinal);
            if (eplayer?.Stats != null)
            {
                foreach (var kv in eplayer.Stats)
                    if (!string.IsNullOrEmpty(kv.Key)) activeStatKeys.Add(kv.Key);
                foreach (var k in activeStatKeys.OrderBy(s => s, StringComparer.Ordinal))
                    stats[k] = Math.Round(eplayer.Stats.GetBlended(k), 4);
            }

            return new
            {
                available = true,
                activeClass,
                stats,
                classCount = classes.Count,
                traitCount = traitsOut.Count,
                classes,
                traits = traitsOut,
            };
        }

        static async Task<(object Server, object Client)> ReadCharacterBothAsync() => (
            await GameAccess.OnServer(sapi => ReadCharacterSide(sapi, ServerPlayer(sapi).Entity)),
            await GameAccess.OnClient(capi => ReadCharacterSide(capi, capi.World?.Player?.Entity)));

        static async Task<object> CharacterState()
        {
            var (server, client) = await ReadCharacterBothAsync();
            return new { ok = true, server, client };
        }

        static async Task<object> SetCharacterClass(JsonNode body)
        {
            JoinRecovery.Check();
            string classCode = Str(body, "class") ?? Str(body, "code")
                ?? throw new ApiError(400, "Character class 'class' is required.");
            classCode = classCode.Trim();
            if (string.IsNullOrEmpty(classCode))
                throw new ApiError(400, "Character class 'class' cannot be empty.");
            bool initializeGear = Bool(body, "initializeGear", false);

            await GameAccess.OnServer(sapi =>
            {
                var cs = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.CharacterSystem")
                    ?? throw new ApiError(409, "CharacterSystem is not loaded.");
                var t = cs.GetType();
                var byCode = EngineAccess.Field(t, "characterClassesByCode")?.GetValue(cs) as System.Collections.IDictionary;
                if (byCode == null || !byCode.Contains(classCode))
                    throw new ApiError(404, $"Unknown or disabled character class '{classCode}'.");
                var clsObj = byCode[classCode];
                if (EngineAccess.Field(clsObj.GetType(), "Enabled")?.GetValue(clsObj) is bool enabled && !enabled)
                    throw new ApiError(400, $"Character class '{classCode}' is disabled.");

                var setMethod = EngineAccess.Method(t, "setCharacterClass")
                    ?? throw new MissingMethodException("CharacterSystem.setCharacterClass not found");
                var player = ServerPlayer(sapi);
                setMethod.Invoke(cs, new object[] { player.Entity, classCode, initializeGear });
                player.Entity.WatchedAttributes?.MarkPathDirty("characterClass");
                return true;
            });

            for (int i = 0; i < 30; i++)
            {
                bool synced = await GameAccess.OnClient(capi =>
                {
                    var cp = capi.World?.Player?.Entity;
                    if (cp?.WatchedAttributes == null) return false;
                    string cur = cp.WatchedAttributes.GetString("characterClass", null);
                    if (!string.Equals(cur, classCode, StringComparison.Ordinal)) return false;
                    var cs = capi.ModLoader.GetModSystem("Vintagestory.GameContent.CharacterSystem");
                    if (cs != null)
                    {
                        EngineAccess.Method(cs.GetType(), "applyTraitAttributes")?.Invoke(cs, new object[] { cp });
                        LiveContent.RefreshCharacterDialogs(capi);
                    }
                    return true;
                });
                if (synced) break;
                await Task.Delay(25);
            }

            var (server, client) = await ReadCharacterBothAsync();
            return new { ok = true, selectedClass = classCode, initializeGear, server, client };
        }

        /// <summary>
        /// Answers when the creature stands at its place in the player's view, too. The engine slides a new one in from the world's zero
        /// point during its first tenth of a second there, and a click in that moment goes through where it will be.
        /// </summary>
        static async Task<object> Spawned(JsonNode body)
        {
            long id = 0;
            var made = await GameAccess.OnServer(sapi => SpawnEntity(sapi, body, out id));
            // At three looks a tenth of a second apart. One that is too far away for the player's view never comes.
            for (int there = 0, looks = 0; there < 3 && looks < 20 && GameAccess.Client != null; looks++)
            {
                await Task.Delay(100);
                bool near = await GameAccess.OnClient(capi => GameAccess.Server?.World.GetEntityById(id) is not { } real
                    || capi.World.LoadedEntities.TryGetValue(id, out var seen) && seen.Pos.DistanceTo(real.Pos) < 4);
                there = near ? there + 1 : 0;
            }
            return made;
        }

        static object SpawnEntity(ICoreServerAPI sapi, JsonNode body, out long id)
        {
            var code = Str(body, "code") ?? throw new ApiError(400, "code is required, e.g. livespike:livecritter");
            var type = sapi.World.GetEntityType(new AssetLocation(code)) ?? throw new ApiError(404, $"no entity type {code} in this world");
            return SpawnEntity(sapi, type, Need(body, "x"), Need(body, "y"), Need(body, "z"), out id);
        }

        static object SpawnEntity(ICoreServerAPI sapi, EntityProperties type, double x, double y, double z, out long id)
        {
            var code = type.Code.ToString();
            var map = sapi.World.BlockAccessor;
            if (!(x >= 0 && x < map.MapSizeX && y >= 0 && y < map.MapSizeY && z >= 0 && z < map.MapSizeZ))
                throw new ApiError(400, "spawn coordinates outside the world");
            if (map.GetChunkAtBlockPos(new BlockPos((int)x, (int)y, (int)z, 0)) == null)
                throw new ApiError(409, "spawn location is not loaded");
            var e = sapi.ClassRegistry.CreateEntity(type);
            if (e is EntityPlayer) throw new ApiError(400, "players cannot be spawned through this tool");
            e.Pos.SetPos(x, y, z);
            sapi.World.SpawnEntity(e);
            if (e.EntityId <= 0 || sapi.World.GetEntityById(e.EntityId) != e)
                throw new ApiError(409, $"the server refused to spawn {code}");
            return new { id = id = e.EntityId, code, cls = e.GetType().Name, asm = LiveMod.BuildOf(e.GetType().Assembly) };
        }

        static async Task<object> SetBlock(JsonNode body)
        {
            var pos = new BlockPos((int)Need(body, "x"), (int)Need(body, "y"), (int)Need(body, "z"));
            var code = Str(body, "code") ?? throw new ApiError(400, "code is required, e.g. \"livespike:liveblock\" or \"air\"");
            return await GameAccess.OnServer(sapi =>
            {
                var block = sapi.World.GetBlock(new AssetLocation(code)) ?? throw new ApiError(404, $"no block with code {code}");
                var ba = sapi.World.BlockAccessor;
                ba.SetBlock(block.Id, pos);
                if (block.EntityClass != null && ba.GetBlockEntity(pos) == null) ba.SpawnBlockEntity(block.EntityClass, pos);
                return new { placed = block.Code.ToString(), x = pos.X, y = pos.Y, z = pos.Z };
            });
        }

        static async Task<object> MovePlaced(JsonNode body)
        {
            if (Bool(body, "undo", false)) return (await await GameAccess.OnServer(PlacedMoves.Undo)).Told;
            double? x = Dbl(body, "to_x"), y = Dbl(body, "to_y"), z = Dbl(body, "to_z");
            if (LngOpt(body, "id") is { } id)
            {
                float? yaw = Dbl(body, "yaw") is { } turn ? (float)(turn * GameMath.DEG2RAD) : null;
                if (x == null && y == null && z == null)
                {
                    if (yaw == null) throw new ApiError(400, "Say where to: to_x, to_y and to_z, or yaw to turn it where it stands.");
                    return await GameAccess.OnServer(sapi => PlacedMoves.Creature(sapi, id, null, yaw));
                }
                var to = new Vec3d(Need(body, "to_x"), Need(body, "to_y"), Need(body, "to_z"));
                return await GameAccess.OnServer(sapi => PlacedMoves.Creature(sapi, id, to, yaw));
            }
            var from = new BlockPos((int)Need(body, "x"), (int)Need(body, "y"), (int)Need(body, "z"));
            var target = new BlockPos((int)Need(body, "to_x"), (int)Need(body, "to_y"), (int)Need(body, "to_z"));
            return await await GameAccess.OnServer(sapi => PlacedMoves.Block(sapi, from, target));
        }

        /// <summary>Picks the block at its new place, for the arrows and for the editor, as a click on it would.</summary>
        internal static async Task SelectPlaced(BlockPos at)
        {
            var payload = await BuildBlockSelectionAsync(Interlocked.Increment(ref ViewportControl.SelectionSeq), ViewportControl.Current.ToString().ToLowerInvariant(), at.X, at.Y, at.Z);
            ViewportControl.RecordSelection(payload);
            await GameAccess.OnClient(_ => { Handles.Pick(at); return 0; });
            LiveCore.Log("SELECTED " + JsonSerializer.Serialize(payload, json));
        }

        // Right-clicks a block as the player, on the server side.
        static async Task<object> Interact(JsonNode body)
        {
            var pos = new BlockPos((int)Need(body, "x"), (int)Need(body, "y"), (int)Need(body, "z"));
            var since = DateTime.Now;
            var result = await GameAccess.OnServer(sapi =>
            {
                var player = ServerPlayer(sapi);
                var block = sapi.World.BlockAccessor.GetBlock(pos);
                var sel = new BlockSelection { Position = pos, Face = BlockFacing.UP, HitPosition = new Vec3d(0.5, 1, 0.5) };
                bool handled = block.OnBlockInteractStart(sapi.World, player, sel);
                return new { block = block.Code?.ToString(), handled };
            });
            await Task.Delay(Int(body, "wait_ms", 600));
            if (GameAccess.Client is { IsGamePaused: false } && GameAccess.ChatSince(since).Count == 0)
            {
                try
                {
                    await GameAccess.OnClient(_ => true);
                    await Task.Delay(150);
                }
                catch (ApiError) { }
            }
            return new { result.block, result.handled, replies = GameAccess.ChatSince(since).Select(Line) };
        }

        sealed record ToolStateInfo(int slot, string code, int count, int? durability, int? maxDurability);
        sealed record SpawnedDropRecord(long id, string code, int count, double x, double y, double z);

        static Block ResolveBreakTargetBlock(IBlockAccessor ba, BlockPos pos)
        {
            var fluid = ba.GetBlock(pos, 2);
            return fluid != null && fluid.SideSolid.Any ? fluid : ba.GetBlock(pos, 1);
        }

        static bool HasInterceptingBreakBehavior(ICoreServerAPI sapi, Block block, BlockPos pos)
        {
            if (block.snowLevel > 0f) return true;
            if (block.BlockBehaviors == null) return false;
            bool hasReinforcable = false;
            foreach (var bh in block.BlockBehaviors)
                if (bh?.GetType().Name == "BlockBehaviorReinforcable") hasReinforcable = true;
            if (!hasReinforcable) return false;
            var chunk = sapi.World.BlockAccessor.GetChunkAtBlockPos(pos);
            if (chunk?.GetModdata("reinforcements") == null) return false;
            var reinforceSys = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemBlockReinforcement");
            if (reinforceSys == null) return false;
            var getReinforcement = EngineAccess.Method(reinforceSys.GetType(), "GetReinforcment", new[] { typeof(BlockPos) });
            var r = getReinforcement?.Invoke(reinforceSys, new object[] { pos });
            if (r == null) return false;
            var strength = EngineAccess.Field(r.GetType(), "Strength")?.GetValue(r);
            return strength is int s && s > 0;
        }

        // The server's own rule for how far a player reaches, also for the client's view of it.
        static readonly System.Reflection.MethodInfo Reaches = EngineAccess.Method(typeof(Vintagestory.Server.ServerPlayer), "isInInteractionRangeOf",
            new[] { typeof(IPlayer), typeof(IBlockAccessor), typeof(BlockPos), typeof(float) });

        static bool IsInBlockReach(IPlayer player, IBlockAccessor ba, BlockPos pos) =>
            player?.Entity != null && (bool)Reaches.Invoke(null, new object[] { player, ba, pos, 0f });

        static bool IsOutsidePickupCylinder(EntityPlayer e, BlockPos pos)
        {
            double cx = e.Pos.X;
            double cy = e.Pos.InternalY + e.SelectionBox.Y1 + e.SelectionBox.Y2 / 2.0;
            double cz = e.Pos.Z;
            double dx = cx - (pos.X + 0.5), dy = cy - (pos.Y + 0.5), dz = cz - (pos.Z + 0.5);
            double distSq = dx * dx + dy * dy + dz * dz;
            double horizSq = dx * dx + dz * dz;
            return distSq > 2.0 * 2.0 && (horizSq > 1.75 * 1.75 || Math.Abs(dy) > 1.75);
        }

        static ToolStateInfo ReadToolState(ItemSlot slot, int index)
        {
            var stack = slot?.Itemstack;
            if (stack == null || stack.StackSize <= 0) return new ToolStateInfo(index, null, 0, null, null);
            var col = stack.Collectible;
            int maxDur = col != null ? col.GetMaxDurability(stack) : 0;
            int? dur = maxDur > 1 ? col.GetRemainingDurability(stack) : null;
            return new ToolStateInfo(index, col?.Code?.ToString(), stack.StackSize, dur, maxDur > 1 ? maxDur : null);
        }

        static Dictionary<string, string> SnapshotNeighbors(IBlockAccessor ba, BlockPos pos) =>
            BlockFacing.ALLFACES.ToDictionary(
                f => f.Code,
                f => ResolveBreakTargetBlock(ba, pos.AddCopy(f))?.Code?.ToString());

        static List<ItemStack> ExpectedBreakDrops(Block block, IWorldAccessor world, BlockPos pos, IServerPlayer player)
        {
            var drops = new List<ItemStack>();
            if (block.Drops != null && block.Drops.Length > 0)
            {
                var activeTool = player.InventoryManager.ActiveTool;
                foreach (var d in block.Drops)
                {
                    if (d == null) continue;
                    if (d.Tool.HasValue && d.Tool != activeTool) continue;
                    float statMul = d.DropModbyStat != null ? player.Entity.Stats.GetBlended(d.DropModbyStat) : 1f;
                    int maxQty = (int)Math.Ceiling(Math.Max(0f, d.Quantity.avg + Math.Abs(d.Quantity.var)) * statMul);
                    if (maxQty <= 0) continue;
                    var stack = d.ResolvedItemstack?.Clone();
                    if (stack == null && d.Code != null)
                    {
                        if (d.Type == EnumItemClass.Block)
                        {
                            var b = world.GetBlock(d.Code);
                            if (b != null) stack = new ItemStack(b, maxQty);
                        }
                        else
                        {
                            var it = world.GetItem(d.Code);
                            if (it != null) stack = new ItemStack(it, maxQty);
                        }
                    }
                    if (stack == null) continue;
                    stack.StackSize = maxQty;
                    if (stack.Collectible is IResolvableCollectible resolvable)
                    {
                        var dummy = new DummySlot(stack);
                        resolvable.Resolve(dummy, world);
                        stack = dummy.Itemstack;
                    }
                    if (stack?.Collectible != null && stack.StackSize > 0)
                    {
                        drops.Add(stack);
                        if (d.LastDrop && d.Quantity.avg - Math.Abs(d.Quantity.var) >= 1f) break;
                    }
                }
            }
            else
            {
                var rolled = block.GetDrops(world, pos, player, 1f);
                if (rolled != null)
                    foreach (var s in rolled)
                        if (s?.Collectible != null && s.StackSize > 0) drops.Add(s.Clone());
            }
            return drops;
        }

        static bool HasInventoryHeadroom(IServerPlayer player, List<ItemStack> drops)
        {
            if (drops == null || drops.Count == 0) return false;
            var slots = new List<ItemSlot>();
            var hotbar = player.InventoryManager.GetOwnInventory(GlobalConstants.hotBarInvClassName);
            if (hotbar != null)
            {
                int limit = Math.Min(10, hotbar.Count);
                for (int i = 0; i < limit; i++) slots.Add(hotbar[i]);
            }
            var backpack = player.InventoryManager.GetOwnInventory(GlobalConstants.backpackInvClassName);
            if (backpack != null)
            {
                foreach (var s in backpack)
                    if (s != null && s is not ItemSlotBackpack) slots.Add(s);
            }

            var addedToExisting = new Dictionary<ItemSlot, int>();
            var claimedEmpty = new Dictionary<ItemSlot, (ItemStack Stack, int Count)>();

            foreach (var rawDrop in drops)
            {
                if (rawDrop?.Collectible == null || rawDrop.StackSize <= 0) continue;
                int remaining = rawDrop.StackSize;
                var probeStack = rawDrop.Clone();
                probeStack.StackSize = 1;
                var probe = new DummySlot(probeStack);

                // Merge into existing non-empty compatible slots first.
                foreach (var slot in slots)
                {
                    if (remaining <= 0) break;
                    if (slot?.Empty != false || slot.Inventory?.PutLocked == true) continue;
                    if (!slot.CanTakeFrom(probe) || !slot.Inventory.CanContain(slot, probe)) continue;
                    int mergable = slot.Itemstack.Collectible.GetMergableQuantity(slot.Itemstack, rawDrop, EnumMergePriority.AutoMerge);
                    int already = addedToExisting.GetValueOrDefault(slot);
                    int cap = Math.Min(mergable, slot.GetRemainingSlotSpace(rawDrop)) - already;
                    if (cap <= 0) continue;
                    int take = Math.Min(remaining, cap);
                    addedToExisting[slot] = already + take;
                    remaining -= take;
                }

                // Merge into already-claimed virtual empty slots.
                foreach (var slot in slots)
                {
                    if (remaining <= 0) break;
                    if (!claimedEmpty.TryGetValue(slot, out var virt)) continue;
                    int mergable = virt.Stack.Collectible.GetMergableQuantity(virt.Stack, rawDrop, EnumMergePriority.AutoMerge);
                    int slotLimit = Math.Min(virt.Stack.Collectible.MaxStackSize, Math.Max(0, slot.MaxSlotStackSize));
                    int cap = Math.Min(mergable, slotLimit - virt.Count);
                    if (cap <= 0) continue;
                    int take = Math.Min(remaining, cap);
                    claimedEmpty[slot] = (virt.Stack, virt.Count + take);
                    remaining -= take;
                }

                // Place remainder in empty slots.
                foreach (var slot in slots)
                {
                    if (remaining <= 0) break;
                    if (slot?.Empty != true || claimedEmpty.ContainsKey(slot)) continue;
                    if (slot.Inventory?.PutLocked == true || !slot.CanHold(probe) || !slot.CanTakeFrom(probe) || !slot.Inventory.CanContain(slot, probe)) continue;
                    int cap = Math.Min(rawDrop.Collectible.MaxStackSize, slot.GetRemainingSlotSpace(rawDrop));
                    if (cap <= 0) continue;
                    int take = Math.Min(remaining, cap);
                    var seed = rawDrop.Clone();
                    seed.StackSize = 1;
                    claimedEmpty[slot] = (seed, take);
                    remaining -= take;
                }

                if (remaining > 0) return false;
            }
            return true;
        }

        static Dictionary<string, int> SumSlotItemCounts(IPlayerInventoryManager invMgr)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var invName in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
            {
                var inv = invMgr.GetOwnInventory(invName);
                if (inv == null) continue;
                int limit = invName == GlobalConstants.hotBarInvClassName ? Math.Min(10, inv.Count) : inv.Count;
                for (int i = 0; i < limit; i++)
                {
                    var s = inv[i];
                    if (invName == GlobalConstants.backpackInvClassName && s is ItemSlotBackpack) continue;
                    var stack = s?.Itemstack;
                    string code = stack?.Collectible?.Code?.ToString();
                    if (code != null && stack.StackSize > 0)
                        counts[code] = counts.GetValueOrDefault(code) + stack.StackSize;
                }
            }
            return counts;
        }

        static bool DictionariesEqual<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> a, IReadOnlyDictionary<TKey, TValue> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
                if (!b.TryGetValue(kv.Key, out var bv) || !EqualityComparer<TValue>.Default.Equals(kv.Value, bv))
                    return false;
            return true;
        }

        static async Task<object> BreakBlock(JsonNode body)
        {
            if (body is not System.Text.Json.Nodes.JsonObject obj) throw new ApiError(400, "JSON object body is required");
            string world = Str(body, "world");
            if (string.IsNullOrWhiteSpace(world)) throw new ApiError(400, "world is required");
            int x = NeedInt(body, "x"), y = NeedInt(body, "y"), z = NeedInt(body, "z");
            string expectedCode = Str(body, "expected_code");
            if (string.IsNullOrWhiteSpace(expectedCode)) throw new ApiError(400, "expected_code is required");
            if (expectedCode is "air" or "game:air") throw new ApiError(400, "expected_code must not be air");
            string faceName = Str(body, "face") ?? "up";
            var facing = BlockFacing.FromCode(faceName)
                ?? throw new ApiError(400, $"unknown face {faceName}; expected north, east, south, west, up, or down");
            int? requestedSlot = IntOpt(body, "slot");
            if (requestedSlot is int reqSlot && (reqSlot < 0 || reqSlot >= 10))
                throw new ApiError(400, $"slot {reqSlot} out of range (0..9)");
            bool hasExpectedTool = obj.ContainsKey("expected_tool");
            string expectedTool = hasExpectedTool ? Str(body, "expected_tool") : null;
            if (hasExpectedTool && expectedTool == null)
                throw new ApiError(400, "expected_tool must be a string (use \"\" or \"empty\" for empty hand)");
            bool expectEmptyHand = hasExpectedTool && (expectedTool.Length == 0 || expectedTool == "empty");
            bool allowImmediatePickup = Bool(body, "allow_immediate_pickup", false);

            GameAccess.RequireServer();
            JoinRecovery.Check();
            var pos = new BlockPos(x, y, z, 0);

            // Phase 1: check client pause & readiness FIRST so paused singleplayer returns 409 immediately.
            var clientReady = await GameAccess.OnClient(capi =>
            {
                if (!GameAccess.InWorld || capi?.World is not Vintagestory.Client.NoObf.ClientMain cm || !capi.IsSinglePlayer || !cm.IsSingleplayer)
                    throw new ApiError(409, "client is not in an active singleplayer world");
                if (cm.OpenedToLan || cm.OpenedToInternet)
                    throw new ApiError(409, "block break requires an isolated singleplayer world (not opened to LAN or internet)");
                if (cm.IsPaused || cm.DialogsOpened > 0)
                    throw new ApiError(409, "cannot break block while game is paused or a dialog is open");
                if (!cm.BlocksReceivedAndLoaded || cm.exitToMainMenu || cm.exitToDisconnectScreen)
                    throw new ApiError(409, "client world is still loading or exiting");
                if (EngineAccess.Field(typeof(Vintagestory.Client.NoObf.ClientMain), "ServerInfo")?.GetValue(cm) == null
                    || string.IsNullOrWhiteSpace(cm.SavegameIdentifier))
                    throw new ApiError(409, "client save identifier is not ready");
                var cp = capi.World.Player;
                var ce = cp?.Entity;
                if (cp == null || ce == null || !ce.Alive)
                    throw new ApiError(409, "client player is not alive");
                if (cp.WorldData.CurrentGameMode != EnumGameMode.Survival)
                    throw new ApiError(409, $"block break requires Survival mode (currently {cp.WorldData.CurrentGameMode})");
                if (ce.Pos.Dimension != 0)
                    throw new ApiError(409, $"block break requires dimension 0 (currently {ce.Pos.Dimension})");
                if (ce.Controls.HandUse != EnumHandInteract.None)
                    throw new ApiError(409, "client player hand is busy");
                if (!cm.WorldMap.IsValidPos(pos))
                    throw new ApiError(409, $"target position ({x}, {y}, {z}) is outside world bounds");
                return new
                {
                    saveId = cm.SavegameIdentifier,
                    playerUid = cp.PlayerUID,
                    invBefore = BuildInventorySnapshot(cp),
                };
            });

            var dropCenter = new Vec3d(x + 0.5, y + 0.5, z + 0.5);
            var spawnLock = new object();
            var capturedSpawns = new List<SpawnedDropRecord>();
            EntityDelegate onEntitySpawn = entity =>
            {
                if (entity is not EntityItem ei || ei.Pos.Dimension != 0 || ei.Pos.SquareDistanceTo(dropCenter) > 2.5 * 2.5)
                    return;
                var st = ei.Itemstack;
                lock (spawnLock)
                {
                    capturedSpawns.Add(new SpawnedDropRecord(
                        ei.EntityId,
                        st?.Collectible?.Code?.ToString(),
                        st?.StackSize ?? 0,
                        Math.Round(ei.Pos.X, 3),
                        Math.Round(ei.Pos.Y, 3),
                        Math.Round(ei.Pos.Z, 3)));
                }
            };

            ICoreServerAPI subscribedSapi = null;
            try
            {
                // Phase 2: server authoritative pre-flight + scoped spawn subscription.
                var pre = await GameAccess.OnServer(sapi =>
                {
                    JoinRecovery.Check();
                    if (string.IsNullOrEmpty(Checks.TestWorld.Token) || world != Checks.TestWorld.Token ||
                        !System.Text.RegularExpressions.Regex.IsMatch(world, @"\Avs-live-test-[0-9a-f]{10}\z") ||
                        sapi.WorldManager.SaveGame?.WorldName != world ||
                        string.IsNullOrWhiteSpace(sapi.World.SavegameIdentifier) ||
                        sapi.World.SavegameIdentifier != clientReady.saveId)
                        throw new ApiError(403, "block break requires the active isolated test world");

                    if (sapi.World is not Vintagestory.Server.ServerMain sm)
                        throw new ApiError(409, "server world is not ready");
                    if (sapi.World.AllOnlinePlayers.Length != 1)
                        throw new ApiError(409, $"block break requires exactly 1 online player (found {sapi.World.AllOnlinePlayers.Length})");

                    var sp = ServerPlayer(sapi);
                    var se = sp.Entity;
                    if (sp.PlayerUID != clientReady.playerUid || se == null || !se.Alive)
                        throw new ApiError(409, "server player does not match active alive client player");
                    if (sp.WorldData.CurrentGameMode != EnumGameMode.Survival)
                        throw new ApiError(409, $"server player must be in Survival mode (currently {sp.WorldData.CurrentGameMode})");
                    if (se.Pos.Dimension != 0)
                        throw new ApiError(409, $"server player must be in dimension 0 (currently {se.Pos.Dimension})");
                    if (se.Controls.HandUse != EnumHandInteract.None)
                        throw new ApiError(409, "server player hand is busy");

                    var ba = sapi.World.BlockAccessor;
                    if (!sm.WorldMap.IsValidPos(pos) || ba.GetChunkAtBlockPos(pos) == null)
                        throw new ApiError(409, $"target position ({x}, {y}, {z}) is unloaded or outside world bounds");

                    var block = ResolveBreakTargetBlock(ba, pos);
                    string actualCode = block?.Code?.ToString();
                    if (block == null || block.IsMissing || block.BlockId == 0 || actualCode != expectedCode)
                        throw new ApiError(409, $"expected block {expectedCode} at ({x}, {y}, {z}), found {actualCode ?? "null"}");

                    if (HasInterceptingBreakBehavior(sapi, block, pos))
                        throw new ApiError(409, $"block {actualCode} has an intercepting break behavior (reinforcement/snow)");

                    if (!IsInBlockReach(sp, ba, pos))
                        throw new ApiError(409, $"target block ({x}, {y}, {z}) is outside player picking range ({sp.WorldData.PickingRange})");

                    bool collectRequiresClearance = !allowImmediatePickup && !(sp.ItemCollectMode == 1 && !se.Controls.Sneak);
                    if (collectRequiresClearance && !IsOutsidePickupCylinder(se, pos))
                        throw new ApiError(409, $"player is within auto-pickup range of ({x}, {y}, {z}); move > 2.0 blocks away or set allow_immediate_pickup=true");

                    var serverSel = new BlockSelection
                    {
                        Position = pos.Copy(),
                        Face = facing,
                        HitPosition = new Vec3d(0.5, 0.5, 0.5),
                        SelectionBoxIndex = 0,
                        DidOffset = false,
                        Block = block,
                    };
                    if (sm.WorldMap.TestBlockAccess(sp, serverSel, EnumBlockAccessFlags.BuildOrBreak, out string claimant) != EnumWorldAccessResponse.Granted)
                        throw new ApiError(403, $"no build/break access at ({x}, {y}, {z}) ({claimant ?? "denied"})");

                    int activeIdx = sp.InventoryManager.ActiveHotbarSlotNumber;
                    if (activeIdx < 0 || activeIdx >= 10)
                        throw new ApiError(409, $"active hotbar slot {activeIdx} must be in 0..9");
                    if (requestedSlot is int req && activeIdx != req)
                        throw new ApiError(409, $"active hotbar slot is {activeIdx}, expected {req}");

                    var activeSlot = sp.InventoryManager.ActiveHotbarSlot;
                    var toolBefore = ReadToolState(activeSlot, activeIdx);
                    if (hasExpectedTool)
                    {
                        if (expectEmptyHand && toolBefore.code != null)
                            throw new ApiError(409, $"active slot holds {toolBefore.code}, expected empty hand");
                        if (!expectEmptyHand && toolBefore.code != expectedTool)
                            throw new ApiError(409, $"active slot holds {toolBefore.code ?? "empty"}, expected {expectedTool}");
                    }

                    int reqTier = block.GetRequiredMiningTier(sapi.World, pos);
                    var heldStack = activeSlot?.Itemstack;
                    int toolTier = heldStack?.Collectible?.GetToolTier(activeSlot) ?? 0;
                    if (toolTier < reqTier)
                        throw new ApiError(409, $"tool tier {toolTier} is below required mining tier {reqTier} for {expectedCode}");
                    if (reqTier > 0)
                    {
                        var speeds = heldStack?.Collectible?.GetMiningSpeeds(activeSlot);
                        var mat = block.GetBlockMaterial(ba, pos);
                        if (heldStack == null || speeds == null || !speeds.TryGetValue(mat, out float spd) || spd <= 0f)
                            throw new ApiError(409, $"held tool lacks mining speed for {mat} (required mining tier {reqTier})");
                    }

                    var worstDrops = ExpectedBreakDrops(block, sapi.World, pos, sp);
                    if (worstDrops.Count == 0)
                        throw new ApiError(409, $"block {expectedCode} has no expected drops");
                    if (!HasInventoryHeadroom(sp, worstDrops))
                        throw new ApiError(409, $"insufficient hotbar/backpack headroom for drops of {expectedCode}");

                    var existingDropIds = sapi.World.LoadedEntities.Values
                        .OfType<EntityItem>()
                        .Select(e => e.EntityId)
                        .ToHashSet();

                    subscribedSapi = sapi;
                    sapi.Event.OnEntitySpawn += onEntitySpawn;

                    return new
                    {
                        activeIdx,
                        toolBefore,
                        reqTier,
                        toolTier,
                        collectRequiresClearance,
                        neighborsBefore = SnapshotNeighbors(ba, pos),
                        invBefore = BuildInventorySnapshot(sp),
                        expectedDropsSummary = worstDrops.Select(d => new { code = d.Collectible.Code.ToString(), maxCount = d.StackSize }).ToList(),
                        existingDropIds,
                    };
                });

                // Phase 3: Client parity pre-flight & single-shot native break.
                await GameAccess.OnClient(capi =>
                {
                    if (!GameAccess.InWorld || capi?.World is not Vintagestory.Client.NoObf.ClientMain cm || !capi.IsSinglePlayer || !cm.IsSingleplayer)
                        throw new ApiError(409, "client is not in an active singleplayer world");
                    if (cm.IsPaused || cm.DialogsOpened > 0 || !cm.BlocksReceivedAndLoaded || cm.exitToMainMenu || cm.exitToDisconnectScreen)
                        throw new ApiError(409, "client became paused or unavailable before break");
                    var cp = capi.World.Player;
                    var ce = cp?.Entity;
                    if (cp == null || ce == null || !ce.Alive || cp.PlayerUID != clientReady.playerUid ||
                        cm.SavegameIdentifier != clientReady.saveId || cp.WorldData.CurrentGameMode != EnumGameMode.Survival || ce.Pos.Dimension != 0)
                        throw new ApiError(409, "client player state changed before break");

                    var cba = capi.World.BlockAccessor;
                    if (!cm.WorldMap.IsValidPos(pos) || cba.GetChunkAtBlockPos(pos) == null)
                        throw new ApiError(409, $"client chunk at ({x}, {y}, {z}) became unloaded");
                    var cblock = ResolveBreakTargetBlock(cba, pos);
                    string cCode = cblock?.Code?.ToString();
                    if (cblock == null || cblock.IsMissing || cblock.BlockId == 0 || cCode != expectedCode)
                        throw new ApiError(409, $"client block mismatch at ({x}, {y}, {z}): expected {expectedCode}, found {cCode ?? "null"}");

                    int cSlotIdx = cp.InventoryManager.ActiveHotbarSlotNumber;
                    if (cSlotIdx != pre.activeIdx)
                        throw new ApiError(409, $"client/server active hotbar slot mismatch (client={cSlotIdx}, server={pre.activeIdx})");
                    var cTool = ReadToolState(cp.InventoryManager.ActiveHotbarSlot, cSlotIdx);
                    if (cTool.code != pre.toolBefore.code || cTool.count != pre.toolBefore.count || cTool.durability != pre.toolBefore.durability)
                        throw new ApiError(409, $"client/server held tool mismatch before break");

                    int cReqTier = cblock.GetRequiredMiningTier(capi.World, pos);
                    int cToolTier = cp.InventoryManager.ActiveHotbarSlot?.Itemstack?.Collectible?.GetToolTier(cp.InventoryManager.ActiveHotbarSlot) ?? 0;
                    if (cReqTier != pre.reqTier || cToolTier != pre.toolTier)
                        throw new ApiError(409, $"client/server mining tier mismatch (client={cToolTier}/{cReqTier}, server={pre.toolTier}/{pre.reqTier})");

                    if (!IsInBlockReach(cp, cba, pos))
                        throw new ApiError(409, $"client player moved outside picking range of ({x}, {y}, {z})");
                    if (pre.collectRequiresClearance && !IsOutsidePickupCylinder(ce, pos))
                        throw new ApiError(409, $"client player moved inside auto-pickup range of ({x}, {y}, {z})");

                    var clientSel = new BlockSelection
                    {
                        Position = pos.Copy(),
                        Face = facing,
                        HitPosition = new Vec3d(0.5, 0.5, 0.5),
                        SelectionBoxIndex = 0,
                        DidOffset = false,
                        Block = cblock,
                    };
                    if (cm.WorldMap.TestBlockAccess(cp, clientSel, EnumBlockAccessFlags.BuildOrBreak, out string claimant) != EnumWorldAccessResponse.Granted)
                        throw new ApiError(403, $"client denied build/break access at ({x}, {y}, {z}) ({claimant ?? "denied"})");

                    var prevSel = cm.BlockSelection;
                    cm.BlockSelection = clientSel;
                    try
                    {
                        cm.OnPlayerTryDestroyBlock(clientSel);
                    }
                    finally
                    {
                        cm.BlockSelection = prevSel;
                    }
                    return 0;
                });

                // Phase 4: Wait for server break completion & readback.
                string serverBlockAfter = null;
                for (int i = 0; i < 50; i++)
                {
                    serverBlockAfter = await GameAccess.OnServer(sapi => ResolveBreakTargetBlock(sapi.World.BlockAccessor, pos)?.Code?.ToString());
                    if (serverBlockAfter != expectedCode) break;
                    await Task.Delay(50);
                }
                if (serverBlockAfter == expectedCode)
                    throw new ApiError(504, $"timed out waiting for server to break {expectedCode} at ({x}, {y}, {z})");

                // Unsubscribe spawn listener on server thread and collect final server state.
                var postServer = await GameAccess.OnServer(sapi =>
                {
                    if (subscribedSapi != null)
                    {
                        subscribedSapi.Event.OnEntitySpawn -= onEntitySpawn;
                        subscribedSapi = null;
                    }
                    var sp = ServerPlayer(sapi);
                    var ba = sapi.World.BlockAccessor;
                    var afterTool = ReadToolState(sp.InventoryManager.GetOwnInventory(GlobalConstants.hotBarInvClassName)?[pre.activeIdx], pre.activeIdx);
                    var afterInv = BuildInventorySnapshot(sp);
                    var serverCounts = SumSlotItemCounts(sp.InventoryManager);

                    var byId = new Dictionary<long, object>();
                    lock (spawnLock)
                    {
                        foreach (var cap in capturedSpawns)
                        {
                            sapi.World.LoadedEntities.TryGetValue(cap.id, out var live);
                            byId[cap.id] = new
                            {
                                cap.id,
                                code = cap.code,
                                count = cap.count,
                                alive = live?.Alive ?? false,
                                x = live != null ? Math.Round(live.Pos.X, 3) : cap.x,
                                y = live != null ? Math.Round(live.Pos.Y, 3) : cap.y,
                                z = live != null ? Math.Round(live.Pos.Z, 3) : cap.z,
                            };
                        }
                    }
                    foreach (var e in sapi.World.LoadedEntities.Values)
                    {
                        if (e is not EntityItem ei || pre.existingDropIds.Contains(ei.EntityId) || byId.ContainsKey(ei.EntityId))
                            continue;
                        if (ei.Pos.Dimension != 0 || ei.Pos.SquareDistanceTo(dropCenter) > 5.0 * 5.0) continue;
                        byId[ei.EntityId] = new
                        {
                            id = ei.EntityId,
                            code = ei.Itemstack?.Collectible?.Code?.ToString(),
                            count = ei.Itemstack?.StackSize ?? 0,
                            alive = ei.Alive,
                            x = Math.Round(ei.Pos.X, 3),
                            y = Math.Round(ei.Pos.Y, 3),
                            z = Math.Round(ei.Pos.Z, 3),
                        };
                    }

                    return new
                    {
                        serverBlockAfter = ResolveBreakTargetBlock(ba, pos)?.Code?.ToString(),
                        neighborsAfter = SnapshotNeighbors(ba, pos),
                        toolAfter = afterTool,
                        invAfter = afterInv,
                        serverCounts,
                        spawnedDrops = byId.Values.ToList(),
                    };
                });

                // Wait for client block, tool, and inventory sync (up to 500ms).
                string clientBlockAfter = null;
                InventorySnapshot clientInvAfter = null;
                for (int i = 0; i < 10; i++)
                {
                    var cs = await GameAccess.OnClient(capi =>
                    {
                        var cp = capi.World.Player;
                        string blk = ResolveBreakTargetBlock(capi.World.BlockAccessor, pos)?.Code?.ToString();
                        var cTool = ReadToolState(cp.InventoryManager.GetOwnInventory(GlobalConstants.hotBarInvClassName)?[pre.activeIdx], pre.activeIdx);
                        bool invSynced = !allowImmediatePickup || DictionariesEqual(pre.invBefore != null ? SumSlotItemCounts(cp.InventoryManager) : new Dictionary<string, int>(), postServer.serverCounts);
                        bool ready = blk == postServer.serverBlockAfter
                            && cTool.code == postServer.toolAfter.code
                            && cTool.count == postServer.toolAfter.count
                            && cTool.durability == postServer.toolAfter.durability
                            && invSynced;
                        return new { ready, blk, inv = BuildInventorySnapshot(cp) };
                    });
                    clientBlockAfter = cs.blk;
                    clientInvAfter = cs.inv;
                    if (cs.ready) break;
                    await Task.Delay(50);
                }

                return new
                {
                    world,
                    x,
                    y,
                    z,
                    face = facing.Code,
                    broken = true,
                    serverBlockAfter = postServer.serverBlockAfter,
                    clientBlockAfter,
                    expectedDrops = pre.expectedDropsSummary,
                    spawnedDrops = postServer.spawnedDrops,
                    toolBefore = pre.toolBefore,
                    toolAfter = postServer.toolAfter,
                    neighborsBefore = pre.neighborsBefore,
                    neighborsAfter = postServer.neighborsAfter,
                    inventoryBefore = new { server = pre.invBefore, client = clientReady.invBefore },
                    inventoryAfter = new { server = postServer.invAfter, client = clientInvAfter },
                };
            }
            finally
            {
                if (subscribedSapi != null)
                {
                    try
                    {
                        await GameAccess.OnServer(_ =>
                        {
                            subscribedSapi.Event.OnEntitySpawn -= onEntitySpawn;
                            return 0;
                        }, 5_000);
                    }
                    catch { }
                }
            }
        }

        // Triggers a registered client keyboard hotkey through ClientMain key-down/up dispatch without OS pointer/keyboard input.
        static object TriggerHotkey(Vintagestory.API.Client.ICoreClientAPI capi, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) throw new ApiError(400, "code is required");
            if (capi.World is not Vintagestory.Client.NoObf.ClientMain cm) throw new ApiError(409, "client world is not ready");
            var hk = capi.Input.GetHotKeyByCode(code) ?? throw new ApiError(404, $"no hotkey {code}");
            var map = hk.CurrentMapping ?? throw new ApiError(409, $"hotkey {code} has no key mapping");
            if (map.IsMouseButton(map.KeyCode) || map.KeyCode <= 0 || map.KeyCode >= cm.KeyboardState.Length)
                throw new ApiError(400, $"hotkey {code} is not a keyboard hotkey (keyCode={map.KeyCode})");

            Vintagestory.API.Client.KeyEvent Make() => new()
            {
                KeyCode = map.KeyCode,
                KeyCode2 = map.SecondKeyCode,
                AltPressed = map.Alt,
                CtrlPressed = map.Ctrl,
                ShiftPressed = map.Shift,
            };

            const int altIdx = (int)Vintagestory.API.Client.GlKeys.AltLeft;
            const int ctrlIdx = (int)Vintagestory.API.Client.GlKeys.ControlLeft;
            const int shiftIdx = (int)Vintagestory.API.Client.GlKeys.ShiftLeft;
            bool hadAlt = cm.KeyboardState[altIdx], hadCtrl = cm.KeyboardState[ctrlIdx], hadShift = cm.KeyboardState[shiftIdx];
            var down = Make();
            var up = Make();
            try
            {
                cm.KeyboardState[altIdx] = map.Alt;
                cm.KeyboardState[ctrlIdx] = map.Ctrl;
                cm.KeyboardState[shiftIdx] = map.Shift;
                cm.OnKeyDown(down);
                cm.OnKeyUp(up);
            }
            finally
            {
                cm.KeyboardState[altIdx] = hadAlt;
                cm.KeyboardState[ctrlIdx] = hadCtrl;
                cm.KeyboardState[shiftIdx] = hadShift;
            }
            return new { code = hk.Code, keys = map.ToString(), hasHandler = hk.Handler != null, handled = down.Handled || up.Handled, downHandled = down.Handled, upHandled = up.Handled };
        }

        // ------------------------------------------------------------ worldconfig / Create World customize UI

        static object InspectCustomize(object smObj, string modFilter, string codeFilter, string langKey = null)
        {
            var sm = smObj as Vintagestory.Client.ScreenManager ?? throw new ApiError(409, "ScreenManager unavailable.");
            var curScreen = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "CurrentScreen")?.GetValue(sm);
            var verified = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "verifiedMods")?.GetValue(sm) as List<Vintagestory.Common.ModContainer>
                ?? new List<Vintagestory.Common.ModContainer>();

            var modsById = new Dictionary<string, Vintagestory.Common.ModContainer>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in verified)
                if (!string.IsNullOrEmpty(m?.Info?.ModID)) modsById[m.Info.ModID] = m;
            if (GameAccess.Client?.ModLoader is Vintagestory.Common.ModLoader cl)
                foreach (var m in cl.Mods.OfType<Vintagestory.Common.ModContainer>())
                    if (!string.IsNullOrEmpty(m?.Info?.ModID)) modsById[m.Info.ModID] = m;

            var attrsOut = new List<object>();
            foreach (var mc in modsById.Values.OrderBy(m => m.Info.ModID, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(modFilter) && !string.Equals(mc.Info.ModID, modFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (mc.WorldConfig?.WorldConfigAttributes == null) continue;
                foreach (var attr in mc.WorldConfig.WorldConfigAttributes)
                {
                    if (attr == null) continue;
                    if (!string.IsNullOrWhiteSpace(codeFilter) && !string.Equals(attr.Code, codeFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string[] optLabels = (attr.Values != null && attr.Names != null && attr.Names.Length == attr.Values.Length)
                        ? attr.Names.Select(n => Lang.Get("worldconfig-" + attr.Code + "-" + n)).ToArray()
                        : null;
                    attrsOut.Add(new
                    {
                        modId = mc.Info.ModID,
                        code = attr.Code,
                        category = attr.Category,
                        categoryLabel = string.IsNullOrEmpty(attr.Category) ? null : Lang.Get("worldconfig-category-" + attr.Category),
                        label = Lang.Get("worldattribute-" + attr.Code),
                        description = Lang.GetIfExists("worldattribute-" + attr.Code + "-desc"),
                        dataType = attr.DataType.ToString(),
                        @default = attr.Default,
                        onCustomizeScreen = attr.OnCustomizeScreen,
                        onlyDuringWorldCreate = attr.OnlyDuringWorldCreate,
                        values = attr.Values,
                        names = attr.Names,
                        optionLabels = optLabels,
                    });
                }
            }

            object ui = null;
            if (curScreen is Vintagestory.Client.GuiScreenWorldCustomize cust)
            {
                var tabsArr = EngineAccess.Field(cust.GetType(), "tabs")?.GetValue(cust) as Vintagestory.API.Client.GuiTab[];
                var cats = EngineAccess.Field(cust.GetType(), "categories")?.GetValue(cust) as List<string>;
                var sorted = EngineAccess.Field(cust.GetType(), "sortedAttributes")?.GetValue(cust) as List<WorldConfigurationAttribute>;
                var inputs = EngineAccess.Field(cust.GetType(), "allInputElements")?.GetValue(cust) as List<Vintagestory.API.Client.GuiElement>;
                var container = EngineAccess.Field(cust.GetType(), "container")?.GetValue(cust) as Vintagestory.API.Client.GuiElementContainer;
                var htabs = cust.ElementComposer == null ? null : Vintagestory.API.Client.GuiComposerHelpers.GetHorizontalTabs(cust.ElementComposer, "tabs");
                int activeIdx = htabs?.activeElement ?? -1;

                var controlValues = new Dictionary<string, object>(StringComparer.Ordinal);
                if (sorted != null && inputs != null)
                {
                    int idx = 0;
                    foreach (var attr in sorted)
                    {
                        if (!attr.OnCustomizeScreen) continue;
                        if (idx >= inputs.Count) break;
                        controlValues[attr.Code] = ReadCustomizeControlValue(attr, inputs[idx]);
                        idx++;
                    }
                }

                var visibleLabels = new List<string>();
                var visibleDropdowns = new List<object>();
                if (container?.Elements != null)
                {
                    foreach (var elem in container.Elements)
                    {
                        if (elem is Vintagestory.API.Client.GuiElementStaticText st)
                            visibleLabels.Add(st.Text);
                        else if (elem is Vintagestory.API.Client.GuiElementDropDown dd)
                            visibleDropdowns.Add(new
                            {
                                selectedValue = dd.SelectedValue,
                                selectedName = (dd.listMenu?.SelectedIndex is int si && dd.listMenu.Names != null && si >= 0 && si < dd.listMenu.Names.Length)
                                    ? dd.listMenu.Names[si] : null,
                                values = dd.listMenu?.Values,
                                names = dd.listMenu?.Names,
                            });
                    }
                }

                ui = new
                {
                    activeTabIndex = activeIdx,
                    activeCategory = (cats != null && activeIdx >= 0 && activeIdx < cats.Count) ? cats[activeIdx] : null,
                    tabs = tabsArr?.Select((t, i) => new
                    {
                        index = t.DataInt,
                        category = (cats != null && i < cats.Count) ? cats[i] : null,
                        name = t.Name,
                    }).ToArray(),
                    visibleLabels,
                    visibleDropdowns,
                    controlValues,
                };
            }

            return new
            {
                screen = curScreen?.GetType().Name,
                modsCount = modsById.Count,
                attributes = attrsOut,
                langKey,
                langValue = string.IsNullOrWhiteSpace(langKey) ? null : Lang.GetIfExists(langKey),
                customize = ui,
            };
        }

        static object ReadCustomizeControlValue(WorldConfigurationAttribute attr, Vintagestory.API.Client.GuiElement elem) =>
            attr.DataType switch
            {
                EnumDataType.Bool => (elem as Vintagestory.API.Client.GuiElementSwitch)?.On,
                EnumDataType.IntInput => (elem as Vintagestory.API.Client.GuiElementNumberInput)?.GetText(),
                EnumDataType.DoubleInput => (elem as Vintagestory.API.Client.GuiElementNumberInput)?.GetText(),
                EnumDataType.IntRange => (elem as Vintagestory.API.Client.GuiElementSlider)?.GetValue(),
                EnumDataType.DoubleRange => (elem as Vintagestory.API.Client.GuiElementSlider)?.GetValue() is int v ? (object)((double)((decimal)v / attr.Multiplier)) : null,
                EnumDataType.DropDown => (elem as Vintagestory.API.Client.GuiElementDropDown)?.SelectedValue,
                EnumDataType.String => (elem as Vintagestory.API.Client.GuiElementTextInput)?.GetText(),
                EnumDataType.StringRange => (elem as Vintagestory.API.Client.GuiElementSlider)?.GetValue() is int si && attr.Values != null && si >= 0 && si < attr.Values.Length ? attr.Values[si] : null,
                _ => null,
            };

        static async Task<object> CustomizeAction(JsonNode body)
        {
            if (GameAccess.InWorld)
                throw new ApiError(409, "Cannot use Create World customize controls while already in a world.");
            GameAccess.NotWhileLoading();
            return await GameAccess.OnScreenManager(smObj =>
            {
                var sm = smObj as Vintagestory.Client.ScreenManager ?? throw new ApiError(409, "ScreenManager unavailable.");
                var verified = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "verifiedMods")?.GetValue(sm) as List<Vintagestory.Common.ModContainer>;
                if (sm.api == null || verified == null || verified.Count == 0)
                    throw new ApiError(409, "Main menu and mods are not loaded yet.");
                var curScreen = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "CurrentScreen")?.GetValue(sm) as global::GuiScreen;
                string action = (Str(body, "action") ?? throw new ApiError(400, "action is required (open|set|create)")).ToLowerInvariant();

                switch (action)
                {
                    case "open":
                    {
                        var newWorld = curScreen as Vintagestory.Client.GuiScreenSingleplayerNewWorld
                            ?? new Vintagestory.Client.GuiScreenSingleplayerNewWorld(sm, curScreen);
                        if (Str(body, "playStyle") is { Length: > 0 } psCode)
                        {
                            var cells = EngineAccess.Field(newWorld.GetType(), "cells")?.GetValue(newWorld) as List<Vintagestory.Client.PlaystyleListEntry>;
                            int psIdx = cells?.FindIndex(c => c.PlayStyle != null &&
                                (string.Equals(c.PlayStyle.Code, psCode, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(c.PlayStyle.LangCode, psCode, StringComparison.OrdinalIgnoreCase))) ?? -1;
                            if (psIdx < 0) throw new ApiError(404, $"Unknown playStyle '{psCode}'.");
                            EngineAccess.Method(newWorld.GetType(), "OnClickCellLeft", new[] { typeof(int) })?.Invoke(newWorld, new object[] { psIdx });
                        }
                        if (!newWorld.OnCustomize())
                            throw new ApiError(409, "Could not open GuiScreenWorldCustomize (no playstyle available).");
                        var cust = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "CurrentScreen")?.GetValue(sm) as Vintagestory.Client.GuiScreenWorldCustomize
                            ?? throw new ApiError(500, "GuiScreenWorldCustomize did not become current screen.");
                        if (Str(body, "tab") is { Length: > 0 } tabCat)
                        {
                            var cats = EngineAccess.Field(cust.GetType(), "categories")?.GetValue(cust) as List<string> ?? new List<string>();
                            int tabIdx = cats.FindIndex(c => string.Equals(c, tabCat, StringComparison.OrdinalIgnoreCase));
                            if (tabIdx < 0) throw new ApiError(404, $"Customize category tab '{tabCat}' not found. Available: {string.Join(", ", cats)}");
                            var htabs = (cust.ElementComposer == null ? null : Vintagestory.API.Client.GuiComposerHelpers.GetHorizontalTabs(cust.ElementComposer, "tabs"))
                                ?? throw new ApiError(500, "Customize tabs widget missing.");
                            htabs.SetValue(tabIdx, callhandler: true);
                        }
                        return InspectCustomize(sm, null, null);
                    }
                    case "set":
                    {
                        if (curScreen is not Vintagestory.Client.GuiScreenWorldCustomize cust)
                            throw new ApiError(409, "GuiScreenWorldCustomize is not open; call action='open' first.");
                        string code = Str(body, "code") ?? throw new ApiError(400, "code is required");
                        JsonNode rawVal = body?["value"] ?? throw new ApiError(400, "value is required");
                        string val = rawVal is JsonValue jv && jv.TryGetValue(out string s) ? s : rawVal.ToString();

                        var sorted = EngineAccess.Field(cust.GetType(), "sortedAttributes")?.GetValue(cust) as List<WorldConfigurationAttribute>;
                        var inputs = EngineAccess.Field(cust.GetType(), "allInputElements")?.GetValue(cust) as List<Vintagestory.API.Client.GuiElement>;
                        if (sorted == null || inputs == null) throw new ApiError(500, "Customize screen state unavailable.");

                        int idx = 0;
                        WorldConfigurationAttribute targetAttr = null;
                        Vintagestory.API.Client.GuiElement targetElem = null;
                        foreach (var attr in sorted)
                        {
                            if (!attr.OnCustomizeScreen) continue;
                            if (idx >= inputs.Count) break;
                            if (string.Equals(attr.Code, code, StringComparison.OrdinalIgnoreCase))
                            {
                                targetAttr = attr;
                                targetElem = inputs[idx];
                                break;
                            }
                            idx++;
                        }
                        if (targetAttr == null || targetElem == null)
                            throw new ApiError(404, $"World config attribute '{code}' is not on GuiScreenWorldCustomize.");

                        SetCustomizeControlValue(targetAttr, targetElem, val);
                        return InspectCustomize(sm, null, code);
                    }
                    case "create":
                    {
                        if (IsInsideOrdinaryVsData(GamePaths.Saves, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))
                            throw new ApiError(403, $"Refusing to create a world inside ordinary VintagestoryData ({GamePaths.Saves}). Use an isolated --dataPath.");

                        string worldName = Str(body, "worldName") ?? throw new ApiError(400, "worldName is required");
                        if (string.IsNullOrWhiteSpace(worldName)) throw new ApiError(400, "worldName cannot be empty");

                        if (curScreen is Vintagestory.Client.GuiScreenWorldCustomize cust)
                        {
                            EngineAccess.Method(cust.GetType(), "OnApply")?.Invoke(cust, null);
                            curScreen = EngineAccess.Field(typeof(Vintagestory.Client.ScreenManager), "CurrentScreen")?.GetValue(sm) as global::GuiScreen;
                        }
                        if (curScreen is not Vintagestory.Client.GuiScreenSingleplayerNewWorld nw)
                            throw new ApiError(409, "Expected GuiScreenWorldCustomize or GuiScreenSingleplayerNewWorld.");
                        Directory.CreateDirectory(GamePaths.Saves);
                        if (nw.ElementComposer != null)
                            Vintagestory.API.Client.GuiComposerHelpers.GetTextInput(nw.ElementComposer, "worldname")?.SetValue(worldName);
                        var wcu = EngineAccess.Field(nw.GetType(), "wcu")?.GetValue(nw) as Vintagestory.Common.WorldConfig;
                        string cfgJson = wcu?.ToJson();
                        var createMethod = EngineAccess.Method(nw.GetType(), "CreateWorld")
                            ?? throw new MissingMethodException("GuiScreenSingleplayerNewWorld.CreateWorld not found");
                        createMethod.Invoke(nw, null);
                        return new { creating = true, world = worldName, savesDir = GamePaths.Saves, worldConfig = cfgJson };
                    }
                    default:
                        throw new ApiError(400, $"Unknown customize action '{action}'. Use open, set, or create.");
                }
            });
        }

        internal static bool IsInsideOrdinaryVsData(string savesPath, string appDataDir)
        {
            var savesFull = Path.GetFullPath(savesPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var defaultVsData = Path.GetFullPath(Path.Combine(appDataDir, "VintagestoryData"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return savesFull.StartsWith(defaultVsData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(savesFull, defaultVsData, StringComparison.OrdinalIgnoreCase);
        }

        static void SetCustomizeControlValue(WorldConfigurationAttribute attr, Vintagestory.API.Client.GuiElement elem, string val)
        {
            switch (attr.DataType)
            {
                case EnumDataType.Bool:
                    if (!bool.TryParse(val, out var bv)) throw new ApiError(400, $"Invalid bool '{val}' for {attr.Code}.");
                    (elem as Vintagestory.API.Client.GuiElementSwitch)?.SetValue(bv);
                    break;
                case EnumDataType.IntInput:
                    if (!int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var iv))
                        throw new ApiError(400, $"Invalid integer '{val}' for {attr.Code}.");
                    (elem as Vintagestory.API.Client.GuiElementNumberInput)?.SetValue(iv);
                    break;
                case EnumDataType.DoubleInput:
                    if (!double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) || !double.IsFinite(dv))
                        throw new ApiError(400, $"Invalid number '{val}' for {attr.Code}.");
                    (elem as Vintagestory.API.Client.GuiElementNumberInput)?.SetValue(dv);
                    break;
                case EnumDataType.IntRange:
                    if (!int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var irv))
                        throw new ApiError(400, $"Invalid integer '{val}' for {attr.Code}.");
                    (elem as Vintagestory.API.Client.GuiElementSlider)?.SetValue(irv);
                    break;
                case EnumDataType.DoubleRange:
                    if (!double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var drv) || !double.IsFinite(drv))
                        throw new ApiError(400, $"Invalid number '{val}' for {attr.Code}.");
                    (elem as Vintagestory.API.Client.GuiElementSlider)?.SetValue((int)((decimal)drv * attr.Multiplier));
                    break;
                case EnumDataType.DropDown:
                    if (attr.Values == null || !attr.Values.Contains(val, StringComparer.Ordinal))
                        throw new ApiError(400, $"Invalid dropdown value '{val}' for {attr.Code}. Allowed: {string.Join(", ", attr.Values ?? Array.Empty<string>())}");
                    (elem as Vintagestory.API.Client.GuiElementDropDown)?.SetSelectedValue(val);
                    break;
                case EnumDataType.String:
                    (elem as Vintagestory.API.Client.GuiElementTextInput)?.SetValue(val);
                    break;
                case EnumDataType.StringRange:
                    int idx = attr.Values == null ? -1 : Array.IndexOf(attr.Values, val);
                    if (idx < 0)
                        throw new ApiError(400, $"Invalid range value '{val}' for {attr.Code}. Allowed: {string.Join(", ", attr.Values ?? Array.Empty<string>())}");
                    (elem as Vintagestory.API.Client.GuiElementSlider)?.SetValue(idx);
                    break;
                default:
                    throw new ApiError(400, $"Unsupported datatype {attr.DataType} for {attr.Code}.");
            }
        }

        // ------------------------------------------------------------ engine schema & vanilla index

        static object EngineSchema(ICoreServerAPI sapi, Dictionary<string, string> q)
        {
            var registry = (Vintagestory.Common.ClassRegistry)EngineAccess.Field(typeof(Vintagestory.Common.ClassRegistryAPI), "registry")
                .GetValue(sapi.ClassRegistry);

            static string[] SortedKeys<T>(Dictionary<string, T> dict) =>
                dict == null ? Array.Empty<string>() : dict.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

            var aiTaskTypes = EngineAccess.TypeByName("Vintagestory.GameContent.AiTaskRegistry") is { } aiType
                ? EngineAccess.Field(aiType, "TaskTypes")?.GetValue(null) as System.Collections.IDictionary
                : null;
            var aiTasks = aiTaskTypes == null
                ? Array.Empty<string>()
                : aiTaskTypes.Keys.OfType<string>().OrderBy(k => k, StringComparer.Ordinal).ToArray();

            string kind = (q.GetValueOrDefault("kind") ?? "").Trim().ToLowerInvariant();
            string filter = (q.GetValueOrDefault("filter") ?? "").Trim();
            string domain = (q.GetValueOrDefault("domain") ?? "").Trim();
            string domainQuery = string.IsNullOrEmpty(domain) ? null : domain;
            int limit = q.TryGetValue("limit", out var ls) && int.TryParse(ls, out int lv) ? Math.Clamp(lv, 1, 200) : 50;

            static string TrimExt(string s, params string[] exts)
            {
                foreach (var ext in exts)
                    if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                        return s[..^ext.Length];
                return s;
            }

            IEnumerable<string> RawMatches() => kind switch
            {
                "blocks" => sapi.World.Blocks.Where(b => b?.Code != null).Select(b => b.Code.ToString()),
                "items" => sapi.World.Items.Where(i => i?.Code != null).Select(i => i.Code.ToString()),
                "entities" => sapi.World.EntityTypes.Where(e => e?.Code != null).Select(e => e.Code.ToString()),
                "textures" => sapi.Assets.GetLocations("textures/", domainQuery)
                    .Select(l => $"{l.Domain}:{TrimExt(l.Path["textures/".Length..], ".png")}"),
                "shapes" => sapi.Assets.GetLocations("shapes/", domainQuery)
                    .Select(l => $"{l.Domain}:{TrimExt(l.Path["shapes/".Length..], ".json", ".obj", ".gltf", ".glb")}"),
                "sounds" => sapi.Assets.GetLocations("sounds/", domainQuery)
                    .Select(l => $"{l.Domain}:{TrimExt(l.Path["sounds/".Length..], ".ogg")}"),
                "" => Array.Empty<string>(),
                _ => throw new ApiError(400, $"Unsupported schema kind '{kind}'. Choose blocks, items, entities, textures, shapes, or sounds.")
            };

            var matches = string.IsNullOrEmpty(kind)
                ? Array.Empty<string>()
                : RawMatches()
                    .Where(c => string.IsNullOrEmpty(domain) || c.StartsWith(domain + ":", StringComparison.OrdinalIgnoreCase))
                    .Where(c => string.IsNullOrEmpty(filter) || c.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .Take(limit)
                    .ToArray();

            return new
            {
                blockClasses = SortedKeys(registry?.BlockClassToTypeMapping),
                itemClasses = SortedKeys(registry?.ItemClassToTypeMapping),
                entityClasses = SortedKeys(registry?.entityClassNameToTypeMapping),
                blockBehaviors = SortedKeys(registry?.blockbehaviorToTypeMapping),
                collectibleBehaviors = SortedKeys(registry?.collectibleBehaviorToTypeMapping),
                entityBehaviors = SortedKeys(registry?.entityBehaviorClassNameToTypeMapping),
                blockEntityClasses = SortedKeys(registry?.blockEntityClassnameToTypeMapping),
                aiTasks,
                blockMaterials = Enum.GetNames<EnumBlockMaterial>().OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                drawTypes = Enum.GetNames<Vintagestory.API.Client.EnumDrawType>().OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                foodCategories = Enum.GetNames<EnumFoodCategory>().OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                tools = Enum.GetNames<EnumTool>().Select(n => n.ToLowerInvariant()).OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                counts = new
                {
                    blocks = sapi.World.Blocks.Count(b => b?.Code != null),
                    items = sapi.World.Items.Count(i => i?.Code != null),
                    entities = sapi.World.EntityTypes.Count(e => e?.Code != null),
                },
                kind = string.IsNullOrEmpty(kind) ? null : kind,
                matches,
            };
        }

        // ------------------------------------------------------------ P07 sounds, particles & shaders

        static object ListSounds(Vintagestory.API.Client.ICoreClientAPI capi, Dictionary<string, string> q)
        {
            var domain = (q.GetValueOrDefault("domain") ?? "").Trim();
            var filter = (q.GetValueOrDefault("filter") ?? "").Trim();
            int limit = q.TryGetValue("limit", out var ls) && int.TryParse(ls, out int lv) ? Math.Clamp(lv, 1, 500) : 100;

            static string ToAudioAssetRef(AssetLocation loc)
            {
                var p = loc.Path ?? "";
                if (p.StartsWith("sounds/", StringComparison.OrdinalIgnoreCase))
                    p = p["sounds/".Length..];
                if (p.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                    p = p[..^4];
                return $"{loc.Domain}:{p}";
            }

            var matching = new List<(string Code, string AssetRef, int Channels, int Rate, int PcmBytes, double DurationSec)>();
            foreach (var kv in Vintagestory.Client.ScreenManager.soundAudioData)
            {
                var loc = kv.Key;
                if (loc == null) continue;
                var code = loc.ToString();
                if (!string.IsNullOrEmpty(domain) && !string.Equals(loc.Domain, domain, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(filter) && !code.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                var meta = kv.Value as Vintagestory.Client.NoObf.AudioMetaData;
                int ch = meta?.Channels ?? 0;
                int rate = meta?.Rate ?? 0;
                int pcm = meta?.Pcm?.Length ?? 0;
                double dur = ch > 0 && rate > 0 ? Math.Round(pcm / (rate * ch * 2.0), 3) : 0;
                matching.Add((code, ToAudioAssetRef(loc), ch, rate, pcm, dur));
            }

            var items = matching
                .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(x => new
                {
                    code = x.Code,
                    assetRef = x.AssetRef,
                    channels = x.Channels,
                    rate = x.Rate,
                    pcmBytes = x.PcmBytes,
                    durationSec = x.DurationSec,
                })
                .ToArray();

            return new
            {
                ok = true,
                total = matching.Count,
                count = items.Length,
                sounds = items,
            };
        }

        static async Task<object> PlaySound(JsonNode body)
        {
            var rawCode = (Str(body, "code") ?? Str(body, "sound") ?? Str(body, "location"))?.Trim();
            if (string.IsNullOrWhiteSpace(rawCode))
                throw new ApiError(400, "Sound 'code' is required (e.g. artforge:block/chime).");

            float volume = (float)Math.Clamp(Dbl(body, "volume") ?? 1.0, 0.0, 2.0);
            float pitch = (float)Math.Clamp(Dbl(body, "pitch") ?? 1.0, 0.25, 3.0);
            float range = (float)Math.Clamp(Dbl(body, "range") ?? 32.0, 1.0, 128.0);
            double? reqX = Dbl(body, "x"), reqY = Dbl(body, "y"), reqZ = Dbl(body, "z");

            return await GameAccess.OnClient(capi =>
            {
                var pe = capi.World?.Player?.Entity ?? throw new ApiError(409, "not in a world yet");
                var parsedLoc = new AssetLocation(rawCode);
                var cacheLoc = parsedLoc.Clone().WithPathPrefixOnce("sounds/").WithPathAppendixOnce(".ogg");
                var playPath = cacheLoc.Path.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                    ? cacheLoc.Path[..^4]
                    : cacheLoc.Path;
                var playLoc = new AssetLocation(cacheLoc.Domain, playPath);

                bool inCache = Vintagestory.Client.ScreenManager.soundAudioData.TryGetValue(cacheLoc, out var rawAudio);
                bool inAssets = capi.Assets.Exists(cacheLoc);
                if (!inCache && !inAssets)
                    throw new ApiError(404, $"Sound '{cacheLoc}' is not loaded in this world. Run Compile first.");

                double px = reqX ?? pe.Pos.X;
                double py = reqY ?? (pe.Pos.Y + pe.LocalEyePos.Y);
                double pz = reqZ ?? pe.Pos.Z;
                capi.World.PlaySoundAt(playLoc, px, py, pz, null, pitch, range, volume);

                var meta = rawAudio as Vintagestory.Client.NoObf.AudioMetaData;
                int ch = meta?.Channels ?? 0;
                int rate = meta?.Rate ?? 0;
                int pcm = meta?.Pcm?.Length ?? 0;
                double dur = ch > 0 && rate > 0 ? Math.Round(pcm / (rate * ch * 2.0), 3) : 0;

                return (object)new
                {
                    ok = true,
                    sound = cacheLoc.ToString(),
                    playLoc = playLoc.ToString(),
                    loadedInCache = inCache,
                    channels = ch,
                    rate,
                    pcmBytes = pcm,
                    durationSec = dur,
                    volume = Math.Round(volume, 3),
                    pitch = Math.Round(pitch, 3),
                    range = Math.Round(range, 2),
                    x = Math.Round(px, 2),
                    y = Math.Round(py, 2),
                    z = Math.Round(pz, 2),
                };
            });
        }

        static async Task<object> SpawnParticles(JsonNode body)
        {
            double? reqX = Dbl(body, "x"), reqY = Dbl(body, "y"), reqZ = Dbl(body, "z");
            float minQty = (float)Math.Clamp(Dbl(body, "minQuantity") ?? Dbl(body, "min_quantity") ?? 12.0, 1.0, 500.0);
            float maxQty = (float)Math.Clamp(Dbl(body, "maxQuantity") ?? Dbl(body, "max_quantity") ?? Math.Max(minQty, 24.0), minQty, 500.0);
            float minSize = (float)Math.Clamp(Dbl(body, "minSize") ?? Dbl(body, "min_size") ?? 0.25, 0.05, 5.0);
            float maxSize = (float)Math.Clamp(Dbl(body, "maxSize") ?? Dbl(body, "max_size") ?? Math.Max(minSize, 0.75), minSize, 5.0);
            float life = (float)Math.Clamp(Dbl(body, "lifeLength") ?? Dbl(body, "life") ?? 1.2, 0.1, 15.0);
            float gravity = (float)Math.Clamp(Dbl(body, "gravityEffect") ?? Dbl(body, "gravity") ?? 0.1, -2.0, 2.0);
            int glow = Math.Clamp(IntOpt(body, "glowLevel") ?? IntOpt(body, "glow") ?? 160, 0, 255);
            double spread = Math.Clamp(Dbl(body, "spread") ?? 0.35, 0.0, 5.0);
            bool wind = Bool(body, "windAffected", false);
            bool terrainCol = Bool(body, "terrainCollision", true);
            string modelRaw = (Str(body, "model") ?? "Cube").Trim();
            var model = modelRaw.Equals("quad", StringComparison.OrdinalIgnoreCase)
                ? EnumParticleModel.Quad
                : EnumParticleModel.Cube;

            (int colorInt, string colorHex) = ParseParticleColor(body?["color"]);
            Vec3f minVel = ParseVec3fOrDefault(body?["minVelocity"], new Vec3f(-0.4f, 0.2f, -0.4f));
            Vec3f maxVel = ParseVec3fOrDefault(body?["maxVelocity"], new Vec3f(0.4f, 1.1f, 0.4f));

            return await GameAccess.OnClient(capi =>
            {
                var pe = capi.World?.Player?.Entity ?? throw new ApiError(409, "not in a world yet");
                var ahead = pe.Pos.HorizontalAheadCopy(3.0);
                double cx = reqX ?? ahead.X;
                double cy = reqY ?? (pe.Pos.Y + pe.LocalEyePos.Y - 0.3);
                double cz = reqZ ?? ahead.Z;
                var center = new Vec3d(cx, cy, cz);

                var props = new SimpleParticleProperties(
                    minQuantity: minQty,
                    maxQuantity: maxQty,
                    color: colorInt,
                    minPos: center.AddCopy(-spread, -spread, -spread),
                    maxPos: center.AddCopy(spread, spread, spread),
                    minVelocity: minVel,
                    maxVelocity: maxVel,
                    lifeLength: life,
                    gravityEffect: gravity,
                    minSize: minSize,
                    maxSize: maxSize,
                    model: model)
                {
                    WindAffected = wind,
                    WindAffectednes = wind ? 0.5f : 0f,
                    WithTerrainCollision = terrainCol,
                    ShouldDieInAir = false,
                    ShouldDieInLiquid = false,
                    VertexFlags = glow,
                };
                capi.World.SpawnParticles(props);

                return (object)new
                {
                    ok = true,
                    pos = new { x = Math.Round(cx, 2), y = Math.Round(cy, 2), z = Math.Round(cz, 2) },
                    minQuantity = minQty,
                    maxQuantity = maxQty,
                    colorHex,
                    colorInt,
                    minSize,
                    maxSize,
                    lifeLength = life,
                    gravityEffect = gravity,
                    glowLevel = glow,
                    model = model.ToString(),
                };
            });
        }

        static (int ColorInt, string ColorHex) ParseParticleColor(JsonNode node)
        {
            if (node == null)
                return (ColorUtil.ToRgba(255, 255, 136, 34), "#FFFF8822");
            if (node is JsonValue jv && jv.TryGetValue(out int rawInt))
                return (rawInt, $"#{(uint)rawInt:X8}");
            if (node is not JsonValue sv || !sv.TryGetValue(out string rawStr) || string.IsNullOrWhiteSpace(rawStr))
                throw new ApiError(400, $"Invalid particle color '{node}'. Use '#RRGGBB', '#AARRGGBB', or RGBA integer.");

            var s = rawStr.Trim();
            if (s.StartsWith('#')) s = s[1..];
            if (s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int rgb))
            {
                int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
                return (ColorUtil.ToRgba(255, r, g, b), $"#FF{r:X2}{g:X2}{b:X2}");
            }
            if (s.Length == 8 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint argb))
            {
                int a = (int)((argb >> 24) & 0xFF), r = (int)((argb >> 16) & 0xFF), g = (int)((argb >> 8) & 0xFF), b = (int)(argb & 0xFF);
                return (ColorUtil.ToRgba(a, r, g, b), $"#{a:X2}{r:X2}{g:X2}{b:X2}");
            }
            throw new ApiError(400, $"Invalid particle color '{node}'. Use '#RRGGBB', '#AARRGGBB', or RGBA integer.");
        }

        static Vec3f ParseVec3fOrDefault(JsonNode node, Vec3f fallback)
        {
            if (node is JsonArray arr && arr.Count >= 3 &&
                arr[0] is JsonValue v0 && v0.TryGetValue(out float x) &&
                arr[1] is JsonValue v1 && v1.TryGetValue(out float y) &&
                arr[2] is JsonValue v2 && v2.TryGetValue(out float z) &&
                float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z))
                return new Vec3f(x, y, z);
            return fallback;
        }

        static readonly System.Reflection.FieldInfo ShaderRegistryProgramsField =
            EngineAccess.Field(typeof(Vintagestory.Client.NoObf.ShaderRegistry), "shaderPrograms");

        static object ListShaders(Dictionary<string, string> q)
        {
            var domainFilter = (q.GetValueOrDefault("domain") ?? "").Trim();
            var textFilter = (q.GetValueOrDefault("filter") ?? "").Trim();
            var rawPrograms = ShaderRegistryProgramsField?.GetValue(null) as Vintagestory.Client.NoObf.ShaderProgram[];

            var rows = new List<object>();
            int failedCount = 0;
            if (rawPrograms != null)
            {
                foreach (var p in rawPrograms)
                {
                    if (p == null) continue;
                    var dom = string.IsNullOrEmpty(p.AssetDomain) ? "game" : p.AssetDomain;
                    var name = p.PassName ?? "";
                    if (!string.IsNullOrEmpty(domainFilter) && !string.Equals(dom, domainFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrEmpty(textFilter) &&
                        !name.Contains(textFilter, StringComparison.OrdinalIgnoreCase) &&
                        !dom.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!p.Disposed && (p.LoadError || p.ProgramId <= 0))
                        failedCount++;
                    rows.Add(new
                    {
                        passName = name,
                        domain = dom,
                        programId = p.ProgramId,
                        loadError = p.LoadError,
                        disposed = p.Disposed,
                    });
                }
            }

            return new
            {
                ok = true,
                total = rows.Count,
                failedCount,
                shaders = rows,
            };
        }

        static readonly FieldInfo ClientSystemsField =
            EngineAccess.Field(typeof(Vintagestory.Client.NoObf.ClientMain), "clientSystems");
        static readonly FieldInfo InteractiveElementsField =
            EngineAccess.Field(typeof(Vintagestory.API.Client.GuiComposer), "interactiveElements");

        static object DialogsSnapshot(Vintagestory.API.Client.ICoreClientAPI capi, bool includeElements)
        {
            return capi.Gui.OpenedGuis.Select(g =>
            {
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                var elementsOut = includeElements ? new List<object>() : null;
                if (g.Composers != null)
                {
                    foreach (var kv in g.Composers)
                    {
                        var comp = kv.Value;
                        if (comp?.Bounds != null && comp.Bounds.OuterWidth > 0 && comp.Bounds.OuterHeight > 0)
                        {
                            minX = Math.Min(minX, comp.Bounds.absX);
                            minY = Math.Min(minY, comp.Bounds.absY);
                            maxX = Math.Max(maxX, comp.Bounds.absX + comp.Bounds.OuterWidth);
                            maxY = Math.Max(maxY, comp.Bounds.absY + comp.Bounds.OuterHeight);
                        }
                        if (elementsOut != null && comp != null &&
                            InteractiveElementsField?.GetValue(comp) is IDictionary<string, Vintagestory.API.Client.GuiElement> elems)
                        {
                            foreach (var ek in elems)
                            {
                                var el = ek.Value;
                                var b = el?.Bounds;
                                if (b == null || b.OuterWidth <= 0 || b.OuterHeight <= 0) continue;
                                bool enabled = el is Vintagestory.API.Client.GuiElementControl ctrl ? ctrl.Enabled : true;
                                elementsOut.Add(new
                                {
                                    composer = kv.Key,
                                    key = ek.Key,
                                    type = el.GetType().Name,
                                    x = Math.Round(b.absX, 1),
                                    y = Math.Round(b.absY, 1),
                                    width = Math.Round(b.OuterWidth, 1),
                                    height = Math.Round(b.OuterHeight, 1),
                                    cx = (int)Math.Round(b.absX + b.OuterWidth * 0.5),
                                    cy = (int)Math.Round(b.absY + b.OuterHeight * 0.5),
                                    enabled,
                                });
                            }
                        }
                    }
                }
                object bounds = minX < double.MaxValue
                    ? new
                    {
                        x = Math.Round(minX, 1),
                        y = Math.Round(minY, 1),
                        width = Math.Round(maxX - minX, 1),
                        height = Math.Round(maxY - minY, 1),
                    }
                    : null;
                return new
                {
                    name = g.DebugName,
                    kind = g.DialogType.ToString(),
                    code = g.ToggleKeyCombinationCode,
                    focused = g.Focused,
                    bounds,
                    elements = elementsOut,
                };
            }).ToList();
        }

        static bool DispatchClientMouseEvent(
            Vintagestory.Client.NoObf.ClientMain cm,
            Vintagestory.API.Client.MouseEvent ev,
            bool isDown)
        {
            if (ViewportControl.AgentButton(cm, ev, isDown)) return true;
            var eventApi = cm.api?.Event as Vintagestory.Client.NoObf.ClientEventAPI;
            if (eventApi != null)
            {
                if (isDown) eventApi.TriggerMouseDown(ev);
                else eventApi.TriggerMouseUp(ev);
                if (ev.Handled) return true;
            }
            if (ClientSystemsField?.GetValue(cm) is not Vintagestory.Client.NoObf.ClientSystem[] systems)
                return ev.Handled;
            foreach (var sys in systems)
            {
                if (sys == null || !sys.CaptureAllInputs()) continue;
                if (isDown) sys.OnMouseDown(ev);
                else sys.OnMouseUp(ev);
                return ev.Handled;
            }
            foreach (var sys in systems)
            {
                if (sys == null) continue;
                if (isDown) sys.OnMouseDown(ev);
                else sys.OnMouseUp(ev);
                if (ev.Handled) return true;
            }
            return ev.Handled;
        }

        static async Task<object> DispatchClick(JsonNode body)
        {
            string action = (Str(body, "action") ?? "click").Trim().ToLowerInvariant();
            if (action is not ("click" or "move" or "down" or "up" or "wheel"))
                throw new ApiError(400, "action must be click, move, down, up, or wheel");

            string buttonName = (Str(body, "button") ?? "left").Trim().ToLowerInvariant();
            var button = buttonName switch
            {
                "left" => Vintagestory.API.Common.EnumMouseButton.Left,
                "right" => Vintagestory.API.Common.EnumMouseButton.Right,
                "middle" => Vintagestory.API.Common.EnumMouseButton.Middle,
                _ => throw new ApiError(400, "button must be left, right, or middle"),
            };

            bool ctrl = BoolOpt(body, "ctrl") ?? false;
            bool alt = BoolOpt(body, "alt") ?? false;
            bool shift = BoolOpt(body, "shift") ?? false;
            int mods = (shift ? 1 : 0) | (ctrl ? 2 : 0) | (alt ? 4 : 0);

            int? px = IntOpt(body, "x");
            int? py = IntOpt(body, "y");
            double? nx = Dbl(body, "nx");
            double? ny = Dbl(body, "ny");
            if (nx is double nxd && (!double.IsFinite(nxd) || nxd < 0.0 || nxd > 1.0))
                throw new ApiError(400, "nx must be between 0.0 and 1.0");
            if (ny is double nyd && (!double.IsFinite(nyd) || nyd < 0.0 || nyd > 1.0))
                throw new ApiError(400, "ny must be between 0.0 and 1.0");
            double wheelDelta = Dbl(body, "delta") ?? 0.0;
            if (!double.IsFinite(wheelDelta))
                throw new ApiError(400, "delta must be a finite number");

            return await GameAccess.OnClient(capi =>
            {
                if (capi.World is not Vintagestory.Client.NoObf.ClientMain cm)
                    throw new ApiError(409, "client world is not ready");
                int width = Math.Max(1, cm.Width > 0 ? cm.Width : capi.Render.FrameWidth);
                int height = Math.Max(1, cm.Height > 0 ? cm.Height : capi.Render.FrameHeight);
                int sx = Math.Clamp(px ?? (nx.HasValue ? (int)Math.Round(nx.Value * width) : width / 2), 0, width - 1);
                int sy = Math.Clamp(py ?? (ny.HasValue ? (int)Math.Round(ny.Value * height) : height / 2), 0, height - 1);

                const int altIdx = (int)Vintagestory.API.Client.GlKeys.AltLeft;
                const int ctrlIdx = (int)Vintagestory.API.Client.GlKeys.ControlLeft;
                const int shiftIdx = (int)Vintagestory.API.Client.GlKeys.ShiftLeft;
                bool hadAlt = cm.KeyboardState[altIdx], hadCtrl = cm.KeyboardState[ctrlIdx], hadShift = cm.KeyboardState[shiftIdx];
                bool downHandled = false, upHandled = false, wheelHandled = false;

                try
                {
                    if (ctrl) cm.KeyboardState[ctrlIdx] = true;
                    if (alt) cm.KeyboardState[altIdx] = true;
                    if (shift) cm.KeyboardState[shiftIdx] = true;

                    cm.MouseCurrentX = sx;
                    cm.MouseCurrentY = sy;
                    var moveEv = new Vintagestory.API.Client.MouseEvent(sx, sy, 0, 0, Vintagestory.API.Common.EnumMouseButton.None, mods);
                    cm.OnMouseMove(moveEv);
                    cm.MouseCurrentX = sx;
                    cm.MouseCurrentY = sy;

                    if (action is "click" or "down")
                        downHandled = DispatchClientMouseEvent(cm, new Vintagestory.API.Client.MouseEvent(sx, sy, button, mods), isDown: true);
                    if (action is "click" or "up")
                        upHandled = DispatchClientMouseEvent(cm, new Vintagestory.API.Client.MouseEvent(sx, sy, button, mods), isDown: false);
                    if (action == "wheel")
                    {
                        var we = new Vintagestory.API.Client.MouseWheelEventArgs
                        {
                            delta = (int)Math.Round(wheelDelta),
                            deltaPrecise = (float)wheelDelta,
                            value = (int)Math.Round(wheelDelta),
                            valuePrecise = (float)wheelDelta,
                        };
                        cm.OnMouseWheel(we);
                        wheelHandled = we.IsHandled;
                    }
                }
                finally
                {
                    cm.KeyboardState[altIdx] = hadAlt;
                    cm.KeyboardState[ctrlIdx] = hadCtrl;
                    cm.KeyboardState[shiftIdx] = hadShift;
                }

                return (object)new
                {
                    ok = true,
                    action,
                    button = buttonName,
                    x = sx,
                    y = sy,
                    width,
                    height,
                    downHandled,
                    upHandled,
                    wheelHandled,
                    dialogs = capi.Gui.OpenedGuis.Select(d => d.DebugName).ToArray(),
                };
            });
        }

        static bool TryResolveGlKey(string keyName, int? keyCodeOpt, out Vintagestory.API.Client.GlKeys key, out int code)
        {
            if (keyCodeOpt is int kc)
            {
                if (kc < 0 || kc >= 512)
                {
                    key = default;
                    code = kc;
                    return false;
                }
                code = kc;
                key = Enum.IsDefined(typeof(Vintagestory.API.Client.GlKeys), kc) ? (Vintagestory.API.Client.GlKeys)kc : default;
                return true;
            }
            key = default;
            code = -1;
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            string s = keyName.Trim();
            key = s.ToLowerInvariant() switch
            {
                "esc" or "escape" => Vintagestory.API.Client.GlKeys.Escape,
                "enter" or "return" => Vintagestory.API.Client.GlKeys.Enter,
                "backspace" or "back" => Vintagestory.API.Client.GlKeys.BackSpace,
                "del" or "delete" => Vintagestory.API.Client.GlKeys.Delete,
                "space" or "spacebar" or " " => Vintagestory.API.Client.GlKeys.Space,
                "tab" => Vintagestory.API.Client.GlKeys.Tab,
                "up" => Vintagestory.API.Client.GlKeys.Up,
                "down" => Vintagestory.API.Client.GlKeys.Down,
                "left" => Vintagestory.API.Client.GlKeys.Left,
                "right" => Vintagestory.API.Client.GlKeys.Right,
                "0" => Vintagestory.API.Client.GlKeys.Number0,
                "1" => Vintagestory.API.Client.GlKeys.Number1,
                "2" => Vintagestory.API.Client.GlKeys.Number2,
                "3" => Vintagestory.API.Client.GlKeys.Number3,
                "4" => Vintagestory.API.Client.GlKeys.Number4,
                "5" => Vintagestory.API.Client.GlKeys.Number5,
                "6" => Vintagestory.API.Client.GlKeys.Number6,
                "7" => Vintagestory.API.Client.GlKeys.Number7,
                "8" => Vintagestory.API.Client.GlKeys.Number8,
                "9" => Vintagestory.API.Client.GlKeys.Number9,
                _ => Enum.TryParse<Vintagestory.API.Client.GlKeys>(s, ignoreCase: true, out var parsed)
                    ? parsed
                    : (Vintagestory.API.Client.GlKeys)(-1),
            };
            code = (int)key;
            return code >= 0;
        }

        static async Task<object> DispatchKey(JsonNode body)
        {
            string action = (Str(body, "action") ?? "press").Trim().ToLowerInvariant();
            if (action is not ("press" or "down" or "up"))
                throw new ApiError(400, "action must be press, down, or up");

            string rawKey = Str(body, "key");
            int? keyCodeOpt = IntOpt(body, "keyCode") ?? IntOpt(body, "key_code");
            string text = Str(body, "text");
            if (string.IsNullOrWhiteSpace(rawKey) && keyCodeOpt == null && string.IsNullOrEmpty(text))
                throw new ApiError(400, "provide key, keyCode, or text");

            bool hasKey = !string.IsNullOrWhiteSpace(rawKey) || keyCodeOpt != null;
            var codes = new List<int>();   // "W+Space" is both at once
            foreach (var part in hasKey ? (keyCodeOpt == null ? rawKey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : new string[] { null }) : Array.Empty<string>())
            {
                if (!TryResolveGlKey(part, keyCodeOpt, out _, out int code))
                    throw new ApiError(400, $"unknown or invalid key '{part ?? keyCodeOpt?.ToString()}'");
                codes.Add(code);
            }
            if (hasKey && codes.Count == 0) throw new ApiError(400, $"unknown or invalid key '{rawKey}'");
            static string KeyName(int code) => Enum.IsDefined(typeof(Vintagestory.API.Client.GlKeys), code) ? ((Vintagestory.API.Client.GlKeys)code).ToString() : code.ToString();

            int? holdMs = IntOpt(body, "hold_ms");
            if (holdMs != null)
            {
                if (holdMs is < 1 or > 10_000) throw new ApiError(400, "hold_ms must be between 1 and 10000");
                if (codes.Count == 0 || action != "press") throw new ApiError(400, "hold_ms needs a key, and the action press");
                System.Text.Json.Nodes.JsonObject With(string part) => new() { ["action"] = part, ["key"] = string.Join('+', codes.Select(KeyName)), ["ctrl"] = BoolOpt(body, "ctrl"), ["alt"] = BoolOpt(body, "alt"), ["shift"] = BoolOpt(body, "shift") };
                var world = GameAccess.ClientWorld;
                try
                {
                    await DispatchKey(With("down"));   // a mod's own handler can fail on it, with the key down already
                    await Task.Delay(holdMs.Value);
                }
                finally
                {
                    // Whoever left the world meanwhile has let go of everything.
                    if (GameAccess.Client != null && GameAccess.ClientWorld == world) await DispatchKey(With("up"));
                }
                return new { ok = true, action, key = string.Join('+', codes.Select(KeyName)), heldMs = holdMs, released = true };
            }

            bool ctrl = BoolOpt(body, "ctrl") ?? false;
            bool alt = BoolOpt(body, "alt") ?? false;
            bool shift = BoolOpt(body, "shift") ?? false;

            return await GameAccess.OnClient(capi =>
            {
                if (capi.World is not Vintagestory.Client.NoObf.ClientMain cm)
                    throw new ApiError(409, "client world is not ready");

                const int altIdx = (int)Vintagestory.API.Client.GlKeys.AltLeft;
                const int ctrlIdx = (int)Vintagestory.API.Client.GlKeys.ControlLeft;
                const int shiftIdx = (int)Vintagestory.API.Client.GlKeys.ShiftLeft;
                bool hadAlt = cm.KeyboardState[altIdx], hadCtrl = cm.KeyboardState[ctrlIdx], hadShift = cm.KeyboardState[shiftIdx];
                bool downHandled = false, pressHandled = false, upHandled = false;

                try
                {
                    if (ctrl) cm.KeyboardState[ctrlIdx] = true;
                    if (alt) cm.KeyboardState[altIdx] = true;
                    if (shift) cm.KeyboardState[shiftIdx] = true;

                    if (action == "up")   // all of them first: a mod's own handler can fail on one
                        foreach (int code in codes)
                        {
                            ViewportControl.AgentKeys.Remove(code);
                            if (code >= 0 && code < cm.KeyboardState.Length) cm.KeyboardState[code] = false;
                        }
                    foreach (int resolvedCode in codes)
                    {
                        if (action == "down") ViewportControl.AgentKeys.Add(resolvedCode);
                        if (action is "press" or "down")
                        {
                            if (resolvedCode >= 0 && resolvedCode < cm.KeyboardState.Length)
                                cm.KeyboardState[resolvedCode] = true;
                            var down = new Vintagestory.API.Client.KeyEvent
                            {
                                KeyCode = resolvedCode,
                                CtrlPressed = ctrl,
                                AltPressed = alt,
                                ShiftPressed = shift,
                            };
                            cm.OnKeyDown(down);
                            downHandled |= down.Handled;
                        }
                        if (action is "press" or "up")
                        {
                            if (resolvedCode >= 0 && resolvedCode < cm.KeyboardState.Length)
                                cm.KeyboardState[resolvedCode] = false;
                            var up = new Vintagestory.API.Client.KeyEvent
                            {
                                KeyCode = resolvedCode,
                                CtrlPressed = ctrl,
                                AltPressed = alt,
                                ShiftPressed = shift,
                            };
                            cm.OnKeyUp(up);
                            upHandled |= up.Handled;
                        }
                    }

                    if (!string.IsNullOrEmpty(text))
                    {
                        foreach (char ch in text)
                        {
                            var pe = new Vintagestory.API.Client.KeyEvent
                            {
                                KeyChar = ch,
                                CtrlPressed = ctrl,
                                AltPressed = alt,
                                ShiftPressed = shift,
                            };
                            cm.OnKeyPress(pe);
                            if (pe.Handled) pressHandled = true;
                        }
                    }
                }
                finally
                {
                    // Only what was held for this one: a key of its own, such as ShiftLeft to sneak, stays as it is now.
                    if (alt && !codes.Contains(altIdx)) cm.KeyboardState[altIdx] = hadAlt;
                    if (ctrl && !codes.Contains(ctrlIdx)) cm.KeyboardState[ctrlIdx] = hadCtrl;
                    if (shift && !codes.Contains(shiftIdx)) cm.KeyboardState[shiftIdx] = hadShift;
                }

                return (object)new
                {
                    ok = true,
                    action,
                    key = hasKey ? string.Join('+', codes.Select(KeyName)) : null,
                    keyCode = codes.Count == 1 ? (int?)codes[0] : null,
                    held = ViewportControl.AgentKeys.Select(KeyName).ToArray(),
                    textLength = text?.Length ?? 0,
                    downHandled,
                    pressHandled,
                    upHandled,
                    dialogs = capi.Gui.OpenedGuis.Select(d => d.DebugName).ToArray(),
                };
            });
        }

        static async Task<object> SetDebugOverlay(JsonNode body)
        {
            bool? en = BoolOpt(body, "enabled");
            bool? entities = BoolOpt(body, "showEntities") ?? BoolOpt(body, "show_entities");
            bool? modLines = BoolOpt(body, "showModLines") ?? BoolOpt(body, "show_mod_lines");
            double? dist = null;
            var dNode = body?["maxDistance"] ?? body?["max_distance"];
            if (dNode != null)
            {
                if (dNode is not JsonValue dv || !dv.TryGetValue(out double d) || !double.IsFinite(d) || d < 1.0 || d > 256.0)
                    throw new ApiError(400, "maxDistance must be between 1 and 256");
                dist = d;
            }
            return await GameAccess.OnClient(capi => DebugOverlayRenderer.Configure(capi, en, entities, modLines, dist));
        }

        // ------------------------------------------------------------ argument helpers

        static bool? BoolOpt(JsonNode b, string k) =>
            b?[k] is null ? null
            : b[k] is JsonValue v && v.TryGetValue(out bool flag) ? flag
            : throw new ApiError(400, $"{k} must be a boolean");

        static string Str(JsonNode b, string k) =>
            b?[k] is null ? null
            : b[k] is JsonValue v && v.TryGetValue(out string s) ? s
            : throw new ApiError(400, $"{k} must be a string");
        static int? IntOpt(JsonNode b, string k) =>
            b?[k] is null ? null
            : b[k] is JsonValue v && v.TryGetValue(out int i) ? i
            : throw new ApiError(400, $"{k} must be an integer");
        static long? LngOpt(JsonNode b, string k) =>
            b?[k] is null ? null
            : b[k] is JsonValue v && v.TryGetValue(out long l) ? l
            : throw new ApiError(400, $"{k} must be an integer");
        static bool Bool(JsonNode b, string k, bool fallback) =>
            b?[k] is null ? fallback
            : b[k] is JsonValue v && v.TryGetValue(out bool flag) ? flag
            : throw new ApiError(400, $"{k} must be a boolean");
        static int Int(JsonNode b, string k, int fallback) => b?[k] is JsonValue v && v.TryGetValue(out int i) ? i : fallback;
        static double? Dbl(JsonNode b, string k) => b?[k] is JsonValue v && v.TryGetValue(out double d) ? d : null;
        static double Need(JsonNode b, string k) => Dbl(b, k) ?? throw new ApiError(400, $"{k} is required");
        static int NeedInt(JsonNode b, string k) =>
            b?[k] is JsonValue v && v.TryGetValue(out int i) ? i
            : throw new ApiError(400, b?[k] == null ? $"{k} is required" : $"{k} must be an integer");
        static int QInt(Dictionary<string, string> q, string k) =>
            q.TryGetValue(k, out var s) && int.TryParse(s, out int i) ? i : throw new ApiError(400, $"query parameter {k} is required");
    }
}
