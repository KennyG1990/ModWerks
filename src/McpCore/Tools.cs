using VsLive.Checks;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace VsLive.Mcp
{
    /// <summary>ModWerks (vs-live) MCP tools. Each one is a thin call to the game's agent API or the editor.</summary>
    public sealed class Tools
    {
        public const string Instructions =
            "ModWerks runs Vintage Story with live code and content editing inside the editor. Use vs_start to open the editor and game, " +
            "vs_status and vs_screenshot to watch, vs_player to see where the player is and what they look at, vs_command for game " +
            "commands (/ server commands, . client commands), and vs_live for pending changes and the last result. Coordinates " +
            "are absolute world coordinates (vs_player shows both absolute and on-screen ones). Use vs_compile to apply code and " +
            "content as one batch. Saves apply automatically while Apply on save is enabled.";

        sealed class SecretHandler(Func<string> secretProvider) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var secret = secretProvider?.Invoke();
                if (!string.IsNullOrEmpty(secret))
                {
                    request.Headers.Remove(ApiSecret.Header);
                    request.Headers.TryAddWithoutValidation(ApiSecret.Header, secret);
                }
                return base.SendAsync(request, cancellationToken);
            }
        }

        static HttpClient Loopback(TimeSpan timeout, string baseUrl = null, Func<string> secretProvider = null) =>
            new(secretProvider == null ? new SocketsHttpHandler { UseProxy = false } : new SecretHandler(secretProvider))
            {
                BaseAddress = baseUrl == null ? null : new Uri(baseUrl),
                Timeout = timeout,
            };

        readonly HttpClient http;
        readonly HttpClient compileHttp;
        readonly HttpClient editorHttp;
        readonly HttpClient editorLongHttp;
        readonly HttpClient openHttp;   // a mod that hangs and a world that has to load again take minutes; longer than the editor waits for the game
        string startedEditorSecret;   // of an editor this process opened itself
        readonly int apiPort = 47800;
        public int ApiPort => apiPort;
        public int EditorPort => apiPort + 1;
        readonly string bin = AppContext.BaseDirectory, root;
        // What each tool in Commands.json does. scripts/commands.py makes sure every tool has one.
        readonly Dictionary<string, Func<JsonObject, Task<JsonArray>>> handlers;
        string cachedGameLogs;

        public Tools() : this(null, null) { }

        public Tools(int? explicitApiPort, Func<string> gameSecretProvider, Func<string> editorSecretProvider = null)
        {
            var effectiveSecretProvider = gameSecretProvider ?? (() => Environment.GetEnvironmentVariable(ApiSecret.GameVariable));
            var effectiveEditorSecret = editorSecretProvider ?? (() => startedEditorSecret ?? Environment.GetEnvironmentVariable(ApiSecret.EditorVariable));
            root = Path.GetDirectoryName(bin.TrimEnd(Path.DirectorySeparatorChar));
            if (explicitApiPort is int ep && ep is > 0 and <= 65534)
                apiPort = ep;
            else if (int.TryParse(Environment.GetEnvironmentVariable("VSLIVE_API_PORT"), out int p) && p is > 0 and <= 65534)
                apiPort = p;

            http = Loopback(TimeSpan.FromSeconds(30), $"http://127.0.0.1:{apiPort}/", effectiveSecretProvider);
            compileHttp = Loopback(TimeSpan.FromMinutes(10), $"http://127.0.0.1:{apiPort}/", effectiveSecretProvider);
            editorHttp = Loopback(TimeSpan.FromSeconds(60), $"http://127.0.0.1:{apiPort + 1}/", effectiveEditorSecret);
            editorLongHttp = Loopback(TimeSpan.FromMinutes(3), $"http://127.0.0.1:{apiPort + 1}/", effectiveEditorSecret);
            openHttp = Loopback(TimeSpan.FromMinutes(10), $"http://127.0.0.1:{apiPort + 1}/", effectiveEditorSecret);

            handlers = new(StringComparer.Ordinal)
            {
                ["vs_status"] = Status,
                ["vs_check"] = Check,
                ["vs_start"] = Start,
                ["vs_open"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Post, "open", new JsonObject { ["mod"] = Path.GetFullPath(Path.IsPathRooted(Str(a, "mod")) ? Str(a, "mod") : Path.Combine(root, Str(a, "mod"))) }, openHttp))),
                ["vs_editor"] = async _ => new JsonArray(Text(await EditorSend(HttpMethod.Get, "state", null))),
                ["vs_inspect_entity"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Post, "inspect", a))),
                ["vs_layout"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Post, "layout", a))),
                ["vs_viewport"] = async a =>
                {
                    if (OnlyLooks("vs_viewport", a))
                        return new JsonArray(Text(await EditorSend(HttpMethod.Get, "viewport", null)));
                    RequireAction(a, "get", "set");
                    bool hasCameraTarget = a["camera"] != null || a["fly"] != null ||
                                           a["x"] != null || a["y"] != null || a["z"] != null ||
                                           a["yaw"] != null || a["pitch"] != null;

                    var req = new JsonObject();
                    if (Str(a, "mode") is string mode) req["mode"] = mode;
                    else if (a["move_player_to_camera"] == null && a["movePlayerToCamera"] == null && hasCameraTarget) req["mode"] = "eject";

                    if ((Str(a, "camera_mode") ?? Str(a, "cameraMode")) is string cameraMode) req["cameraMode"] = cameraMode;
                    if (Str(a, "handles") is string handles) req["handles"] = handles;
                    if (a["move_player_to_camera"] != null) req["movePlayerToCamera"] = a["move_player_to_camera"].DeepClone();
                    else if (a["movePlayerToCamera"] != null) req["movePlayerToCamera"] = a["movePlayerToCamera"].DeepClone();

                    if (a["fly"] != null) req["fly"] = a["fly"].DeepClone();

                    if (a["camera"] != null)
                    {
                        req["camera"] = a["camera"].DeepClone();
                    }
                    else if (a["x"] != null || a["y"] != null || a["z"] != null || a["yaw"] != null || a["pitch"] != null)
                    {
                        var cam = new JsonObject();
                        foreach (var key in new[] { "x", "y", "z", "yaw", "pitch" })
                        {
                            if (a[key] != null) cam[key] = a[key].DeepClone();
                        }
                        req["camera"] = cam;
                    }

                    return new JsonArray(Text(await EditorSend(HttpMethod.Post, "viewport", req)));
                },
                ["vs_popout"] = async a =>
                {
                    var req = new JsonObject { ["out"] = a["out"] is JsonValue v && v.TryGetValue(out bool b) ? b : true };
                    return new JsonArray(Text(await EditorSend(HttpMethod.Post, "popout", req)));
                },
                ["vs_debug_overlay"] = async a =>
                {
                    if (OnlyLooks("vs_debug_overlay", a))
                        return new JsonArray(Text(await EditorSend(HttpMethod.Get, "debug/overlay", null)));
                    var showEntities = a["show_entities"] ?? a["showEntities"];
                    var showModLines = a["show_mod_lines"] ?? a["showModLines"];
                    var maxDistance = a["max_distance"] ?? a["maxDistance"];
                    var req = new JsonObject();
                    if (a["enabled"] != null) req["enabled"] = a["enabled"]!.DeepClone();
                    if (showEntities != null) req["showEntities"] = showEntities.DeepClone();
                    if (showModLines != null) req["showModLines"] = showModLines.DeepClone();
                    if (maxDistance != null) req["maxDistance"] = maxDistance.DeepClone();
                    return new JsonArray(Text(await EditorSend(HttpMethod.Post, "debug/overlay", req)));
                },
                ["vs_cost"] = a => EditorCall(HttpMethod.Post, "cost", a, editorLongHttp),
                ["vs_stop"] = Stop,
                ["vs_screenshot"] = Screenshot,
                ["vs_player"] = _ => Get("player"),
                ["vs_command"] = a => Post("command", a),
                ["vs_chat"] = a => Get($"chat?count={Num(a, "count", 30)}"),
                ["vs_look"] = a => Post("look", a),
                ["vs_teleport"] = a => Post("teleport", a),
                ["vs_type"] = a => Get($"type?code={Uri.EscapeDataString(Str(a, "code"))}&kind={Uri.EscapeDataString(Str(a, "kind") ?? "")}"),
                ["vs_entities"] = EntityQuery,
                ["vs_remove_from_world"] = a => Post("world/remove", a),
                ["vs_spawn_entity"] = a => Post("entity/spawn", a),
                ["vs_get_block"] = a => Get($"block?x={Num(a, "x", 0)}&y={Num(a, "y", 0)}&z={Num(a, "z", 0)}" +
                    (a.ContainsKey("condition_world") ? "&condition_world=" + Uri.EscapeDataString(Str(a, "condition_world") ?? "") : "")),
                ["vs_set_block"] = a => Post("block", a),
                ["vs_move"] = a => Post("world/move", a),
                ["vs_break_block"] = a => Post("block/break", a),
                ["vs_interact"] = a => Post("interact", a),
                ["vs_dialogs"] = a => Get(a["elements"] is JsonValue ev && ev.TryGetValue(out bool eb) && eb ? "dialogs?elements=1" : "dialogs"),
                ["vs_click"] = a => Post("click", a),
                ["vs_key"] = a => Post("key", a),
                ["vs_close_dialogs"] = a => Post("dialogs/close", a),
                ["vs_hotkeys"] = _ => Get("hotkeys"),
                ["vs_hotkey"] = a => Post("hotkey", a),
                ["vs_inventory"] = _ => Get("inventory"),
                ["vs_give"] = a => Post("give", a),
                ["vs_use_item"] = a => Post("item/use", a),
                ["vs_compile"] = Compile,
                ["vs_check_compatibility"] = async a => new JsonArray(Text(await Send(HttpMethod.Post, "compatibility", a, compileHttp))),
                ["vs_package"] = Package,
                ["vs_live"] = _ => Get("live"),
                ["vs_create_mod"] = a => EditorCall(HttpMethod.Post, "mod/create", a, openHttp),
                ["vs_create_asset"] = a => EditorCall(HttpMethod.Post, "asset/create", a),
                ["vs_list_assets"] = async _ => new JsonArray(Text(await EditorSend(HttpMethod.Get, "asset/list", null))),
                ["vs_inspect_asset"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, $"asset/read?path={Uri.EscapeDataString(Str(a, "path") ?? "")}", null))),
                ["vs_edit_asset"] = a => EditorCall(HttpMethod.Post, "asset/update", a),
                ["vs_asset_history"] = a => (Str(a, "action")?.Trim().ToLowerInvariant()) switch
                {
                    "undo" => EditorCall(HttpMethod.Post, "asset/undo", PassOn("POST /asset/undo", a)),
                    "redo" => EditorCall(HttpMethod.Post, "asset/redo", PassOn("POST /asset/redo", a)),
                    var bad => throw new ToolError($"action must be 'undo' or 'redo', got '{bad}'.")
                },
                ["vs_import_media"] = a => EditorCall(HttpMethod.Post, "asset/import", a),
                ["vs_import_model"] = a => EditorCall(HttpMethod.Post, "model/import", a, editorLongHttp),
                ["vs_preview_asset"] = a => EditorCall(HttpMethod.Post, "asset/preview", a),
                ["vs_engine_schema"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildSchemaQuery(a), null))),
                ["vs_content_browse"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildContentBrowseQuery(a), null))),
                ["vs_copy_vanilla_asset"] = a => EditorCall(HttpMethod.Post, "content/copy_vanilla", a),
                ["vs_duplicate_asset"] = a => EditorCall(HttpMethod.Post, "content/duplicate", a),
                ["vs_asset_uses"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, $"asset/uses?path={Uri.EscapeDataString(Str(a, "path") ?? "")}", null))),
                ["vs_rename_asset"] = a => EditorCall(HttpMethod.Post, "asset/rename", a),
                ["vs_delete_asset"] = a => EditorCall(HttpMethod.Post, "content/delete", a),
                ["vs_asset_variants"] = async a =>
                {
                    var path = Str(a, "path");
                    var route = string.IsNullOrWhiteSpace(path) ? "asset/variants" : $"asset/variants?path={Uri.EscapeDataString(path)}";
                    return new JsonArray(Text(await EditorSend(HttpMethod.Get, route, null)));
                },
                ["vs_translations"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildTranslationsQuery(a), null))),
                ["vs_set_translation"] = a => EditorCall(HttpMethod.Post, "translations", a),
                ["vs_patch_preview"] = async a =>
                {
                    var path = Str(a, "path");
                    var route = string.IsNullOrWhiteSpace(path) ? "patch/preview" : $"patch/preview?path={Uri.EscapeDataString(path)}";
                    return new JsonArray(Text(await EditorSend(HttpMethod.Get, route, null)));
                },
                ["vs_creature_ai"] = a => OnlyLooks("vs_creature_ai", a)
                    ? EditorCall(HttpMethod.Get, BuildPathQuery("creature/ai", a), null)
                    : EditorCall(HttpMethod.Post, "creature/ai", a),
                ["vs_character_config"] = a => OnlyLooks("vs_character_config", a)
                    ? EditorCall(HttpMethod.Get, "character/config", null)
                    : EditorCall(HttpMethod.Post, "character/config", a),
                ["vs_character"] = a =>
                {
                    if (OnlyLooks("vs_character", a)) return EditorCall(HttpMethod.Get, "character", null);
                    RequireAction(a, "get", "set_class");
                    return EditorCall(HttpMethod.Post, "character/class", PassOn("POST /character/class", a));
                },
                ["vs_respawn_entity"] = a => EditorCall(HttpMethod.Post, "entity/respawn", a),
                ["vs_shape"] = a => OnlyLooks("vs_shape", a)
                    ? EditorCall(HttpMethod.Get, BuildPathQuery("shape", a), null)
                    : EditorCall(HttpMethod.Post, "shape", a),
                ["vs_open_model_creator"] = a => EditorCall(HttpMethod.Post, "shape/open-model-creator", a),
                ["vs_sounds"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildMediaQuery("sounds", a, includeLimit: true), null))),
                ["vs_play_sound"] = a => EditorCall(HttpMethod.Post, "sound/play", a),
                ["vs_particles"] = a => EditorCall(HttpMethod.Post, "particles/spawn", a),
                ["vs_shaders"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildMediaQuery("shaders", a, includeLimit: false), null))),
                ["vs_preferences"] = a => OnlyLooks("vs_preferences", a)
                    ? EditorCall(HttpMethod.Get, "preferences", null)
                    : EditorCall(HttpMethod.Post, "preferences", a),
                ["vs_open_code"] = a => EditorCall(HttpMethod.Post, "code/open", a),
                ["vs_code_templates"] = async _ => new JsonArray(Text(await EditorSend(HttpMethod.Get, "code/templates", null))),
                ["vs_create_code"] = a => EditorCall(HttpMethod.Post, "code/create", a),
                ["vs_debug_status"] = async _ => new JsonArray(Text(await EditorSend(HttpMethod.Get, "code/debug", null))),
                ["vs_debug_attach"] = a => EditorCall(HttpMethod.Post, "code/debug/attach", a),
                ["vs_problems"] = async _ => new JsonArray(Text(await EditorSend(HttpMethod.Get, "problems", null))),
                ["vs_select"] = a => EditorCall(HttpMethod.Post, "select", a),
                ["vs_focus"] = a => EditorCall(HttpMethod.Post, "focus", a),
                ["vs_teleport_selected"] = a => EditorCall(HttpMethod.Post, "teleport_selected", a),
                ["vs_world_gen"] = async a => new JsonArray(Text(await EditorSend(HttpMethod.Get, BuildMediaQuery("world/gen", a, includeLimit: false), null))),
                ["vs_world_regen"] = a => EditorCall(HttpMethod.Post, "world/regen", a, editorLongHttp),
                ["vs_world_scan"] = a => EditorCall(HttpMethod.Post, "world/scan", a),
                ["vs_world_settings"] = a =>
                {
                    if (OnlyLooks("vs_world_settings", a)) return EditorCall(HttpMethod.Get, BuildWorldSettingsQuery(a), null);
                    RequireAction(a, "get", "set");
                    return EditorCall(HttpMethod.Post, "world/settings", PassOn("POST /world/settings", a));
                },
                ["vs_world_environment"] = a =>
                {
                    if (OnlyLooks("vs_world_environment", a)) return EditorCall(HttpMethod.Get, "world/environment", null);
                    RequireAction(a, "get", "set");
                    return EditorCall(HttpMethod.Post, "world/environment", PassOn("POST /world/environment", a));
                },
                ["vs_worldconfig"] = a => OnlyLooks("vs_worldconfig", a)
                    ? EditorCall(HttpMethod.Get, "worldconfig", null)
                    : EditorCall(HttpMethod.Post, "worldconfig", a),
                ["vs_manifest"] = a => OnlyLooks("vs_manifest", a)
                    ? EditorCall(HttpMethod.Get, "manifest", null)
                    : EditorCall(HttpMethod.Post, "manifest", a),
                ["vs_release_preflight"] = a => Str(a, "mod") is string m && !string.IsNullOrWhiteSpace(m)
                    ? EditorCall(HttpMethod.Post, "ship/preflight", a)
                    : EditorCall(HttpMethod.Get, "ship/preflight", null),
                ["vs_packages"] = async a =>
                {
                    var modId = Str(a, "mod_id");
                    var route = string.IsNullOrWhiteSpace(modId)
                        ? "ship/packages"
                        : $"ship/packages?mod_id={Uri.EscapeDataString(modId)}";
                    return new JsonArray(Text(await EditorSend(HttpMethod.Get, route, null)));
                },
                ["vs_verify_package"] = a => EditorCall(HttpMethod.Post, "ship/verify", a, editorLongHttp),
                ["vs_release_bundle"] = a => EditorCall(HttpMethod.Post, "ship/release-bundle", a),
                ["vs_publish_release"] = a => EditorCall(HttpMethod.Post, "ship/publish", a, editorLongHttp),
                ["vs_logs"] = Logs,
            };
        }

        async Task<JsonArray> EditorCall(HttpMethod method, string route, JsonObject args, HttpClient client = null) =>
            new(Text(await EditorSend(method, route, args, client)));

        static bool OnlyLooks(string tool, JsonObject args) => Commands.OnlyLooks(Commands.FindTool(tool), args);

        static JsonObject PassOn(string route, JsonObject args) => Commands.Forward(Commands.Routes.First(r => r.Api == Commands.Editor && r.Name == route), args);

        // Called once the tool knows the call is not the reading one: an action left out then means the changing one.
        static void RequireAction(JsonObject args, string reading, string changing)
        {
            if (Str(args, "action")?.Trim().ToLowerInvariant() is string action && action != changing)
                throw new ToolError($"action must be '{reading}' or '{changing}', got '{action}'.");
        }

        string BuildSchemaQuery(JsonObject a)
        {
            var qs = new List<string>();
            if (Str(a, "kind") is string kind && !string.IsNullOrWhiteSpace(kind))
                qs.Add("kind=" + Uri.EscapeDataString(kind));
            if (Str(a, "filter") is string filter && !string.IsNullOrWhiteSpace(filter))
                qs.Add("filter=" + Uri.EscapeDataString(filter));
            if (Str(a, "domain") is string domain && !string.IsNullOrWhiteSpace(domain))
                qs.Add("domain=" + Uri.EscapeDataString(domain));
            if (a["limit"] != null)
                qs.Add("limit=" + Math.Clamp(Num(a, "limit", 50), 1, 200));
            return qs.Count > 0 ? "asset/schema?" + string.Join("&", qs) : "asset/schema";
        }

        string BuildContentBrowseQuery(JsonObject a)
        {
            var qs = new List<string>();
            if (Str(a, "source") is string source && !string.IsNullOrWhiteSpace(source))
                qs.Add("source=" + Uri.EscapeDataString(source));
            if (Str(a, "kind") is string kind && !string.IsNullOrWhiteSpace(kind))
                qs.Add("kind=" + Uri.EscapeDataString(kind));
            if (Str(a, "query") is string query && !string.IsNullOrWhiteSpace(query))
                qs.Add("query=" + Uri.EscapeDataString(query));
            if (a["limit"] != null)
                qs.Add("limit=" + Math.Clamp(Num(a, "limit", 100), 1, 500));
            return qs.Count > 0 ? "content/browse?" + string.Join("&", qs) : "content/browse";
        }

        string BuildTranslationsQuery(JsonObject a)
        {
            var qs = new List<string>();
            if (Str(a, "locale") is string locale && !string.IsNullOrWhiteSpace(locale))
                qs.Add("locale=" + Uri.EscapeDataString(locale));
            if (a["missing_only"] is JsonValue mv && mv.TryGetValue<bool>(out bool mo))
                qs.Add("missing_only=" + (mo ? "true" : "false"));
            if (Str(a, "query") is string q && !string.IsNullOrWhiteSpace(q))
                qs.Add("query=" + Uri.EscapeDataString(q));
            return qs.Count > 0 ? "translations?" + string.Join("&", qs) : "translations";
        }

        string BuildPathQuery(string route, JsonObject a) =>
            Str(a, "path") is string path && !string.IsNullOrWhiteSpace(path)
                ? $"{route}?path={Uri.EscapeDataString(path)}"
                : route;

        string BuildWorldSettingsQuery(JsonObject a)
        {
            var qs = new List<string>();
            if ((Str(a, "mod") ?? Str(a, "domain")) is string mod && !string.IsNullOrWhiteSpace(mod))
                qs.Add("mod=" + Uri.EscapeDataString(mod));
            if (Str(a, "filter") is string filter && !string.IsNullOrWhiteSpace(filter))
                qs.Add("filter=" + Uri.EscapeDataString(filter));
            return qs.Count > 0 ? "world/settings?" + string.Join("&", qs) : "world/settings";
        }

        string BuildMediaQuery(string route, JsonObject a, bool includeLimit)
        {
            var qs = new List<string>();
            if (Str(a, "domain") is string domain && !string.IsNullOrWhiteSpace(domain))
                qs.Add("domain=" + Uri.EscapeDataString(domain));
            if (Str(a, "filter") is string filter && !string.IsNullOrWhiteSpace(filter))
                qs.Add("filter=" + Uri.EscapeDataString(filter));
            if (includeLimit && a["limit"] != null)
                qs.Add("limit=" + Math.Clamp(Num(a, "limit", 100), 1, 500));
            return qs.Count > 0 ? $"{route}?{string.Join("&", qs)}" : route;
        }

        public JsonArray List() => Commands.ToolList();

        public async Task<JsonNode> Call(string name, JsonObject args)
        {
            if (name == null || !handlers.TryGetValue(name, out var run)) throw new RpcError(-32602, $"unknown tool {name}");
            try
            {
                if (Commands.Refusal(Commands.FindTool(name), args) is string refused) throw new ToolError(refused);
                var content = await run(args);
                if (await NewFailures() is string failed) content.Insert(0, Text(failed));
                return new JsonObject { ["content"] = content };
            }
            catch (ToolError e)
            {
                return new JsonObject { ["content"] = new JsonArray(Text(e.Message)), ["isError"] = true };
            }
            catch (HttpRequestException)
            {
                return new JsonObject { ["content"] = new JsonArray(Text(NotRunning())), ["isError"] = true };
            }
            catch (TaskCanceledException)
            {
                return new JsonObject { ["content"] = new JsonArray(Text(name is "vs_open" or "vs_create_mod" or "vs_compile" or "vs_check_compatibility" or "vs_package" or "vs_world_regen" or "vs_verify_package" or "vs_publish_release" or "vs_import_model"
                    ? $"The game did not finish {name} within timeout. Check vs_live and the live log."
                    : "The game did not answer within 30 s.")), ["isError"] = true };
            }
        }

        // ------------------------------------------------------------ failures the agent has not seen

        int seenFailure = -1;
        readonly DateTime startedAt = DateTime.Now;
        // How far into each game log this agent has read: errors the engine logs (a recipe naming a missing item,
        // a broken file at startup) never throw, so they reach the agent from the logs.
        readonly Dictionary<string, long> logRead = new();

        /// <summary>
        /// Live changes the game could not take since this agent's last tool call: put at the top of every reply, so a
        /// broken change is fixed before more are made on top of it. Null when there are none or no game.
        /// </summary>
        async Task<string> NewFailures()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var reply = JsonNode.Parse(await http.GetStringAsync($"failures?since={Math.Max(seenFailure, 0)}", cts.Token));
                int last = reply?["last"]?.GetValue<int>() ?? 0;
                var list = (reply?["failures"] as JsonArray ?? new JsonArray()).Where(f => f != null).ToList();
                // The first call reports what failed since this agent started; a smaller count means a new engine.
                if (seenFailure < 0 || last < seenFailure)
                    list = list.Where(f => seenFailure >= 0 || TimeSpan.TryParse(f["at"]?.GetValue<string>(), out var at) && DateTime.Today + at >= startedAt.AddSeconds(-1)).ToList();
                seenFailure = last;
                var logged = NewLogErrors(await ResolveGameLogsAsync());
                if (list.Count == 0 && logged.Count == 0) return null;
                var sb = new StringBuilder();
                if (list.Count > 0)
                {
                    sb.Append($"LIVE CHANGE FAILED ({list.Count} since your last call). The game is still running the state before it; fix this before changing anything else:\n");
                    foreach (var f in list)
                        sb.Append($"- {f["at"]} {f["what"]}: {f["error"]}{(f["where"] is JsonNode w ? " at " + w : "")}\n");
                    sb.Append("Full detail: vs_logs live.\n");
                }
                if (logged.Count > 0)
                {
                    sb.Append($"GAME LOGGED {logged.Count} ERROR{(logged.Count == 1 ? "" : "S")} since your last call; a change may not have done what you meant:\n");
                    foreach (var line in logged.Take(8)) sb.Append($"- {line}\n");
                    if (logged.Count > 8) sb.Append($"- and {logged.Count - 8} more: vs_logs client / server with filter \"Error\".\n");
                }
                return sb.ToString().TrimEnd();
            }
            catch { return null; }
        }

        /// <summary>[Error] and [Fatal] lines the game wrote to its client and server logs since this agent last looked.</summary>
        List<string> NewLogErrors(string dir)
        {
            var found = new List<string>();
            foreach (var (side, file) in new[] { ("client", "client-main.log"), ("server", "server-main.log") })
            {
                var path = Path.Combine(dir, file);
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    // The first look starts at the end, unless the log was started after this agent was; a log
                    // shorter than what was read means the game started again and wrote a new one.
                    if (!logRead.TryGetValue(path, out long from)) from = info.LastWriteTime < startedAt || info.CreationTime < startedAt ? info.Length : 0;
                    if (info.Length < from) from = 0;
                    if (info.Length == from) { logRead[path] = from; continue; }
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    fs.Seek(from, SeekOrigin.Begin);
                    using var reader = new StreamReader(fs);
                    string text = reader.ReadToEnd();
                    int end = text.LastIndexOf('\n');
                    if (end < 0) continue;   // a line still being written: read it next time
                    logRead[path] = from + Encoding.UTF8.GetByteCount(text[..(end + 1)]);
                    foreach (var line in text[..end].Split('\n'))
                        if (line.Contains("[Error]") || line.Contains("[Fatal]")) found.Add($"{side}: {line.Trim()}");
                }
                catch (IOException) { }
            }
            return found;
        }

        // ------------------------------------------------------------ calls to the game

        Task<JsonArray> EntityQuery(JsonObject a)
        {
            var code = Str(a, "code");
            if (!a.ContainsKey("condition_world") && !a.ContainsKey("condition_id"))
            {
                var qs = new List<string>();
                if (!string.IsNullOrWhiteSpace(code)) qs.Add("code=" + Uri.EscapeDataString(code));
                if (a["limit"] is JsonNode limitNode)
                {
                    if (limitNode is not JsonValue lv || !lv.TryGetValue(out int limit))
                        throw new ToolError("limit must be an integer.");
                    qs.Add($"limit={limit}");
                }
                return Get(qs.Count == 0 ? "entities" : "entities?" + string.Join("&", qs));
            }
            if (string.IsNullOrWhiteSpace(code) || Str(a, "condition_world") is not string world ||
                a["condition_id"] is not JsonValue value || !value.TryGetValue<long>(out var id) || id <= 0)
                throw new ToolError("Carrier condition requires code, positive condition_id and condition_world.");
            if (code.Contains('*'))
                throw new ToolError("Carrier condition requires an exact entity code (wildcards are not allowed).");
            return Get($"entities?code={Uri.EscapeDataString(code)}&condition_id={id}&condition_world={Uri.EscapeDataString(world)}");
        }

        async Task<JsonArray> Get(string path) => new(Text(await Send(HttpMethod.Get, path, null)));

        async Task<JsonArray> Post(string path, JsonObject args) => new(Text(await Send(HttpMethod.Post, path, args)));

        async Task<JsonArray> Compile(JsonObject args)
        {
            if (args["apply_on_save"] is JsonNode mode)
                await Send(HttpMethod.Post, "compile/mode", new JsonObject { ["applyOnSave"] = mode.DeepClone() });
            var body = new JsonObject { ["mod"] = args["mod"]?.DeepClone() };
            return new JsonArray(Text(await Send(HttpMethod.Post, "compile", body, compileHttp)));
        }

        async Task<JsonArray> Package(JsonObject args)
        {
            var mod = Str(args, "mod");
            if (string.IsNullOrWhiteSpace(mod))
                throw new ToolError("mod is required: specify the name of an open mod to package.");
            var body = new JsonObject { ["mod"] = mod };
            return new JsonArray(Text(await Send(HttpMethod.Post, "package", body, compileHttp)));
        }

        async Task<string> Send(HttpMethod method, string path, JsonObject body, HttpClient client = null)
        {
            using var req = new HttpRequestMessage(method, path);
            if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await (client ?? http).SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) throw new ToolError(text);
            return text;
        }

        async Task<string> EditorSend(HttpMethod method, string path, JsonObject body, HttpClient client = null)
        {
            using var req = new HttpRequestMessage(method, path);
            if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await (client ?? editorHttp).SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) throw new ToolError(text);
            return text;
        }

        async Task<bool> GameAnswers()
        {
            try { using var res = await http.GetAsync("status"); return res.IsSuccessStatusCode; }
            catch { return false; }
        }

        string EditorExePath => Path.GetFullPath(Path.Combine(bin, "VsLive.Editor.exe"));

        Process FindMatchingEditorProcess(bool requireWindow = false)
        {
            var expected = EditorExePath;
            var all = Process.GetProcessesByName("VsLive.Editor");
            Process match = null;
            try
            {
                foreach (var p in all)
                {
                    if (requireWindow && p.MainWindowHandle == IntPtr.Zero) continue;
                    try
                    {
                        if (string.Equals(Path.GetFullPath(p.MainModule?.FileName ?? ""), expected, StringComparison.OrdinalIgnoreCase))
                        {
                            match = p;
                            break;
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var p in all)
                    if (!ReferenceEquals(p, match)) p.Dispose();
            }
            return match;
        }

        bool HasMatchingEditorProcess()
        {
            using var p = FindMatchingEditorProcess();
            return p != null;
        }

        string NotRunning() => HasMatchingEditorProcess()
            ? "The game is not running. ModWerks is open: press Play there, or close the editor and call vs_start."
            : "The game is not running. Call vs_start to open the editor with the game.";

        // ------------------------------------------------------------ status, checks and crashes

        async Task<JsonArray> Status(JsonObject a)
        {
            string editorLogs = null;
            try
            {
                var state = JsonNode.Parse(await EditorSend(HttpMethod.Get, "state", null));
                editorLogs = state?["gameLogs"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(editorLogs)) cachedGameLogs = editorLogs;
                if (state?["lastCrash"]?["summary"]?.GetValue<string>() is string crash)
                {
                    var frames = state["lastCrash"]?["frames"]?.AsArray()
                        ?.Select(f => f?.GetValue<string>())
                        .Where(s => !string.IsNullOrEmpty(s)) ?? Enumerable.Empty<string>();
                    throw new ToolError(crash + "\nFrames:\n" + string.Join("\n", frames));
                }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            catch (OperationCanceledException) { }
            if (await GameAnswers()) return await Get("status");
            var recent = CrashLog.Latest(GameLogsDir(editorLogs), DateTime.Now.AddMinutes(-30));
            if (recent != null)
            {
                var msg = NotRunning() + "\nThe game's crash log has an entry from the last 30 minutes: " + CrashLog.Describe(recent);
                if (recent.Frames?.Count > 0)
                    msg += "\nFrames:\n" + string.Join("\n", recent.Frames);
                throw new ToolError(msg);
            }
            throw new ToolError(NotRunning());
        }

        async Task<string> ModFolder(JsonObject a)
        {
            if (Str(a, "mod") is string m) return Path.GetFullPath(Path.IsPathRooted(m) ? m : Path.Combine(root, m));
            try
            {
                var state = JsonNode.Parse(await EditorSend(HttpMethod.Get, "state", null));
                if (state?["mod"]?.GetValue<string>() is string current) return current;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            return Path.Combine(root, "samples", "LiveSpike");
        }

        async Task<JsonArray> Check(JsonObject a)
        {
            var mod = await ModFolder(a);
            var findings = ModDoctor.Check(mod);
            return new JsonArray(Text(findings.Count == 0
                ? $"{mod}: no known problems."
                : $"{mod}: {findings.Count(f => f.Severity == Severity.Error)} error(s), {findings.Count(f => f.Severity == Severity.Warning)} warning(s)\n" + string.Join("\n", findings)));
        }

        // ------------------------------------------------------------ start / stop

        async Task<JsonArray> Start(JsonObject a)
        {
            if (!await GameAnswers())
            {
                var rawJoin = Str(a, "join");
                string joinTarget = null;
                if (!string.IsNullOrWhiteSpace(rawJoin))
                {
                    try { joinTarget = LoopbackAddress.NormalizeOrThrow(rawJoin); }
                    catch (ArgumentException ex) { throw new ToolError(ex.Message); }
                }

                bool hasExplicitMod = a["mod"] != null;
                var modDir = Str(a, "mod") is string given ? Path.GetFullPath(Path.IsPathRooted(given) ? given : Path.Combine(root, given)) : await ModFolder(a);
                if (joinTarget == null || hasExplicitMod)
                {
                    // Mistakes made once are caught before the game starts (src/Checks/ModDoctor.cs).
                    var errors = ModDoctor.Check(modDir).Where(f => f.Severity == Severity.Error).ToList();
                    if (errors.Count > 0) throw new ToolError($"Not started: the Mod Doctor found {errors.Count} problem(s) the game would trip on in {modDir}:\n" + string.Join("\n", errors));
                }

                var addModPaths = (a["add_mod_paths"] ?? a["addModPaths"]) is JsonArray arr
                    ? arr.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
                    : Array.Empty<string>();
                string password = Str(a, "password");

                bool editorOpen = false;
                try
                {
                    var playBody = new JsonObject();
                    if (joinTarget != null)
                    {
                        playBody["join"] = joinTarget;
                        if (!string.IsNullOrEmpty(password)) playBody["password"] = password;
                        if (addModPaths.Length > 0) playBody["add_mod_paths"] = new JsonArray(addModPaths.Select(p => (JsonNode)p).ToArray());
                        playBody["load_open_mod"] = hasExplicitMod;
                    }
                    else
                    {
                        playBody["world"] = Str(a, "world");
                        if (Str(a, "play_style") is string ps0 && !string.IsNullOrWhiteSpace(ps0)) playBody["play_style"] = ps0.Trim();
                    }
                    var reply = JsonNode.Parse(await EditorSend(HttpMethod.Post, "play", playBody));
                    if (reply?["started"]?.GetValue<bool>() == false && reply["reason"] is JsonValue why)
                        throw new ToolError(why.GetValue<string>());
                    editorOpen = true;
                }
                catch (HttpRequestException) { }
                if (!editorOpen && HasMatchingEditorProcess()) throw new ToolError(NotRunning());
                if (!editorOpen)
                {
                    var psi = new ProcessStartInfo(EditorExePath) { UseShellExecute = true, WorkingDirectory = bin };
                    psi.ArgumentList.Add("--play");
                    psi.ArgumentList.Add("--api-port");
                    psi.ArgumentList.Add(apiPort.ToString());
                    if (joinTarget != null)
                    {
                        psi.ArgumentList.Add("--join");
                        psi.ArgumentList.Add(joinTarget);
                        if (!string.IsNullOrEmpty(password)) { psi.ArgumentList.Add("--pw"); psi.ArgumentList.Add(password); }
                        foreach (var mp in addModPaths) { psi.ArgumentList.Add("--addModPath"); psi.ArgumentList.Add(mp); }
                    }
                    else
                    {
                        psi.ArgumentList.Add("--world");
                        psi.ArgumentList.Add(Str(a, "world") ?? ModWorlds.For(Path.GetFileName(modDir)));
                        if (Str(a, "play_style") is string ps && !string.IsNullOrWhiteSpace(ps)) { psi.ArgumentList.Add("--playStyle"); psi.ArgumentList.Add(ps.Trim()); }
                    }
                    if (Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1") psi.ArgumentList.Add("--headless");
                    if (Str(a, "mod") is string mod) { psi.ArgumentList.Add("--mod"); psi.ArgumentList.Add(mod); }
                    // The shell passes this process's environment on. Only this process learns the new editor's secret,
                    // and only to watch it start; every later call goes through MCP and the user's approval.
                    var inherited = Environment.GetEnvironmentVariable(ApiSecret.EditorVariable);
                    startedEditorSecret = string.IsNullOrWhiteSpace(inherited) ? ApiSecret.New() : inherited.Trim();
                    Environment.SetEnvironmentVariable(ApiSecret.EditorVariable, startedEditorSecret);
                    try { using var _ = Process.Start(psi); }
                    finally { Environment.SetEnvironmentVariable(ApiSecret.EditorVariable, inherited); }
                }
            }

            var until = DateTime.UtcNow.AddMinutes(4);
            string last = null, waits = null;
            bool gameUnauthorized = false;
            while (DateTime.UtcNow < until)
            {
                try
                {
                    last = await Send(HttpMethod.Get, "status", null);
                    var statusNode = JsonNode.Parse(last);
                    if (statusNode?["disconnectReason"] is JsonValue dv && dv.TryGetValue(out string disc) && !string.IsNullOrWhiteSpace(disc))
                        throw new ToolError("Disconnected from dedicated server: " + disc);
                    if (statusNode?["phase"]?.GetValue<string>() == "in world")
                    {
                        await Task.Delay(2500); // the editor moves the game into its viewport just after this
                        return new JsonArray(Text("The game is in the world.\n" + await Send(HttpMethod.Get, "status", null)));
                    }
                }
                catch (HttpRequestException) { }
                catch (ToolError ex)
                {
                    if (ex.Message.StartsWith("Disconnected from dedicated server:", StringComparison.Ordinal))
                        throw;
                    if (ex.Message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
                        gameUnauthorized = true;
                }
                try
                {
                    var state = JsonNode.Parse(await EditorSend(HttpMethod.Get, "state", null));
                    if (state?["gameLogs"]?.GetValue<string>() is string startLogs && !string.IsNullOrWhiteSpace(startLogs))
                        cachedGameLogs = startLogs;
                    if (state?["entryError"] is JsonValue error) throw new ToolError(error.GetValue<string>());
                    // Its time to load begins when it has its turn.
                    var now = state?["waitsFor"]?.GetValue<string>();
                    if (waits != null && now == null) until = DateTime.UtcNow.AddMinutes(4);
                    waits = now;
                    if (gameUnauthorized && state?["gameInViewport"]?.GetValue<bool>() == true)
                    {
                        await Task.Delay(1000);
                        return new JsonArray(Text($"The game is in the world (world: {state["world"]}). Reconnect via Editor MCP for live game queries."));
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(1000);
            }
            if (waits != null)
                return new JsonArray(Text($"The game has not started yet: {waits}. It starts by itself when that is over. Call vs_start again to go on waiting for it, or vs_stop to call it off."));
            throw new ToolError("The game did not reach the world within 4 minutes. Last status: " + (last ?? "no answer") + "\nSee vs_logs source=client.");
        }

        async Task<JsonArray> Stop(JsonObject _)
        {
            if (!await GameAnswers())   // one that waits for its turn to start can only be called off by the editor
                try
                {
                    var state = JsonNode.Parse(await EditorSend(HttpMethod.Get, "state", null));
                    if (state?["waitsFor"] is JsonValue) return new JsonArray(Text(await EditorSend(HttpMethod.Post, "stop", null)));
                }
                catch (HttpRequestException) { }
            await Send(HttpMethod.Post, "quit", null);
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(1000);
                if (!await GameAnswers()) return new JsonArray(Text("The game saved and closed."));
            }
            throw new ToolError("The game was asked to close but is still running after 60 s.");
        }

        // ------------------------------------------------------------ pictures

        async Task<JsonArray> Screenshot(JsonObject a)
        {
            int max = Num(a, "max_width", 1280);
            var target = Str(a, "target") ?? "game";
            if (target == "editor") return new JsonArray(Image(await CaptureEditorAsync(max)));
            if (target is not ("game" or "dialog")) throw new ToolError("target must be game, editor or dialog.");
            using var res = target == "dialog" ? await editorHttp.GetAsync($"screenshot?dialog=1&max_width={max}") : await http.GetAsync($"screenshot?max_width={max}");
            if (!res.IsSuccessStatusCode) throw new ToolError(await res.Content.ReadAsStringAsync());
            return new JsonArray(Image(await res.Content.ReadAsByteArrayAsync()));
        }

        async Task<byte[]> CaptureEditorAsync(int maxWidth)
        {
            if (maxWidth < 1) throw new ToolError("max_width must be positive.");
            int? targetPid = null;
            IntPtr stateHwnd = IntPtr.Zero;
            IntPtr vpHwnd = IntPtr.Zero;
            bool isHeadless = false;
            (int X, int Y, int Width, int Height)? vpRect = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var state = JsonNode.Parse(await editorHttp.GetStringAsync("state", cts.Token));
                if (state?["pid"] is JsonValue pidVal && pidVal.TryGetValue(out int p))
                    targetPid = p;
                if (state?["hwnd"] is JsonValue hwndVal && hwndVal.TryGetValue(out long hv) && hv != 0)
                    stateHwnd = new IntPtr(hv);
                isHeadless = state?["headless"]?.GetValue<bool>() == true;
                if (state?["viewportHwnd"] is JsonValue vpVal && vpVal.TryGetValue(out long vh) && vh != 0)
                    vpHwnd = new IntPtr(vh);
                if (state?["viewportRect"] is JsonObject vr &&
                    vr["x"]?.GetValue<int>() is int vx && vr["y"]?.GetValue<int>() is int vy &&
                    vr["width"]?.GetValue<int>() is int vw && vr["height"]?.GetValue<int>() is int vht &&
                    vw > 4 && vht > 4)
                    vpRect = (vx, vy, vw, vht);
            }
            catch { }

            Process editor = null;
            if (targetPid is int pid)
            {
                Process candidate = null;
                try
                {
                    candidate = Process.GetProcessById(pid);
                    if (!candidate.HasExited && (stateHwnd != IntPtr.Zero || candidate.MainWindowHandle != IntPtr.Zero))
                    {
                        editor = candidate;
                        candidate = null;
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                finally { candidate?.Dispose(); }
            }
            editor ??= FindMatchingEditorProcess(requireWindow: stateHwnd == IntPtr.Zero);
            if (editor == null && stateHwnd == IntPtr.Zero) throw new ToolError("ModWerks is not open.");
            using var ownedEditor = editor;
            var hwnd = stateHwnd != IntPtr.Zero ? stateHwnd : ownedEditor.MainWindowHandle;

            Bitmap bmp = null;
            try
            {
                if (!isHeadless)
                {
                    // PrintWindow can succeed with just a minimized title bar. Never restore or activate it.
                    var (w, h) = CaptureSize(hwnd);
                    bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    bool painted;
                    using (var g = Graphics.FromImage(bmp))
                    {
                        var hdc = g.GetHdc();
                        try { painted = PrintWindow(hwnd, hdc, 2 /* PW_RENDERFULLCONTENT */); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    if (!painted)
                    {
                        bmp.Dispose();
                        bmp = null;
                    }
                    else if (CaptureSize(hwnd) != (w, h))
                    {
                        throw new ToolError("The editor resized during capture. Retry when its size is stable.");
                    }
                }

                if (bmp == null || IsClientBlank(bmp) || IsPerimeterBlank(bmp))
                {
                    if (await TryCaptureWpfWithViewportAsync(vpHwnd, vpRect) is { } composed)
                    {
                        bmp?.Dispose();
                        bmp = composed;
                    }
                }

                if (bmp == null)
                    throw new ToolError("Windows could not capture the editor.");

                using var scaled = bmp.Width > maxWidth
                    ? new Bitmap(bmp, maxWidth, Math.Max(1, (int)((long)bmp.Height * maxWidth / bmp.Width)))
                    : null;
                using var ms = new MemoryStream();
                (scaled ?? bmp).Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
            finally
            {
                bmp?.Dispose();
            }
        }

        async Task<Bitmap> TryCaptureWpfWithViewportAsync(IntPtr vpHwnd, (int X, int Y, int Width, int Height)? vpRect)
        {
            byte[] wpfBytes;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var fallback = await editorHttp.GetAsync("screenshot?max_width=0", cts.Token);
                if (!fallback.IsSuccessStatusCode) return null;
                wpfBytes = await fallback.Content.ReadAsByteArrayAsync();
            }
            catch { return null; }

            using var wpfStream = new MemoryStream(wpfBytes);
            using var rawWpf = new Bitmap(wpfStream);
            var result = new Bitmap(rawWpf.Width, rawWpf.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.DrawImage(rawWpf, 0, 0, rawWpf.Width, rawWpf.Height);
                if (vpHwnd != IntPtr.Zero && vpRect is { } vr)
                {
                    Bitmap vpBmp = null;
                    try
                    {
                        if (GetWindowRect(vpHwnd, out var wr) && wr.Right > wr.Left && wr.Bottom > wr.Top)
                        {
                            vpBmp = new Bitmap(wr.Right - wr.Left, wr.Bottom - wr.Top, PixelFormat.Format32bppArgb);
                            bool vpPainted;
                            using (var vg = Graphics.FromImage(vpBmp))
                            {
                                var vhdc = vg.GetHdc();
                                try { vpPainted = PrintWindow(vpHwnd, vhdc, 2); }
                                finally { vg.ReleaseHdc(vhdc); }
                            }
                            if (!vpPainted || IsClientBlank(vpBmp))
                            {
                                vpBmp.Dispose();
                                vpBmp = null;
                            }
                        }
                    }
                    catch
                    {
                        vpBmp?.Dispose();
                        vpBmp = null;
                    }

                    if (vpBmp == null)
                    {
                        try
                        {
                            using var gres = await http.GetAsync($"screenshot?max_width={vr.Width}");
                            if (gres.IsSuccessStatusCode)
                            {
                                using var gms = new MemoryStream(await gres.Content.ReadAsByteArrayAsync());
                                vpBmp = new Bitmap(gms);
                            }
                        }
                        catch { }
                    }

                    if (vpBmp != null)
                    {
                        using (vpBmp)
                            g.DrawImage(vpBmp, vr.X, vr.Y, vr.Width, vr.Height);
                    }
                }
            }
            return result;
        }

        static bool IsPerimeterBlank(Bitmap b)
        {
            int bw = b.Width, bh = b.Height;
            if (bw <= 40 || bh <= 80) return true;
            var corners = new[]
            {
                b.GetPixel(16, 48).ToArgb(),
                b.GetPixel(bw - 16, 48).ToArgb(),
                b.GetPixel(16, bh - 16).ToArgb(),
                b.GetPixel(bw - 16, bh - 16).ToArgb()
            };
            return corners.All(c => (c & 0x00FFFFFF) == 0x00FFFFFF);
        }

        static bool IsClientBlank(Bitmap b)
        {
            int bw = b.Width, bh = b.Height;
            if (bw <= 40 || bh <= 80) return true;
            int first = b.GetPixel(16, 48).ToArgb();
            int stepX = Math.Max(1, (bw - 32) / 10);
            int stepY = Math.Max(1, (bh - 64) / 10);
            for (int x = 16; x < bw - 16; x += stepX)
                for (int y = 48; y < bh - 16; y += stepY)
                    if (b.GetPixel(x, y).ToArgb() != first) return false;
            return true;
        }

        static (int Width, int Height) CaptureSize(IntPtr hwnd)
        {
            if (IsIconic(hwnd))
                throw new ToolError("Editor screenshot unavailable while the window is minimized. Restore it and retry.");
            if (!GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top)
                throw new ToolError("Editor screenshot unavailable. Windows reported no usable window bounds.");
            return (r.Right - r.Left, r.Bottom - r.Top);
        }

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

        // ------------------------------------------------------------ logs

        string GameLogsDir(string overrideDir = null)
        {
            if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
            var dp = Environment.GetEnvironmentVariable("VSLIVE_DATA_PATH");
            if (!string.IsNullOrWhiteSpace(dp)) return Path.Combine(dp, "Logs");
            if (!string.IsNullOrWhiteSpace(cachedGameLogs)) return cachedGameLogs;
            return Path.Combine(root, "run", "editor", "data", "Logs");
        }

        async Task<string> ResolveGameLogsAsync()
        {
            var dp = Environment.GetEnvironmentVariable("VSLIVE_DATA_PATH");
            if (!string.IsNullOrWhiteSpace(dp)) return Path.Combine(dp, "Logs");
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                var state = JsonNode.Parse(await editorHttp.GetStringAsync("state", cts.Token));
                var editorLogs = state?["gameLogs"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(editorLogs)) return cachedGameLogs = editorLogs;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            catch (OperationCanceledException) { }
            catch (System.Text.Json.JsonException) { }
            return GameLogsDir();
        }

        async Task<JsonArray> Logs(JsonObject a)
        {
            var source = Str(a, "source") ?? "live";
            var gameLogs = source is "client" or "server" ? await ResolveGameLogsAsync() : null;
            var path = source switch
            {
                "live" => Path.Combine(root, "run", "editor", "vs-live.log"),
                "client" => Path.Combine(gameLogs, "client-main.log"),
                "server" => Path.Combine(gameLogs, "server-main.log"),
                _ => throw new ToolError("source must be live, client or server"),
            };
            if (!File.Exists(path)) throw new ToolError($"No {source} log yet ({path}).");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
            if (Str(a, "filter") is string f) lines = lines.Where(l => l.Contains(f, StringComparison.OrdinalIgnoreCase));
            var tail = lines.TakeLast(Math.Clamp(Num(a, "lines", 40), 1, 500));
            return new JsonArray(Text(string.Join("\n", tail)));
        }

        // ------------------------------------------------------------ helpers

        static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
        static JsonObject Image(byte[] png) => new() { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" };
        static string Str(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue(out string s) ? s : null;
        static int Num(JsonObject a, string k, int fallback) =>
            a[k] is JsonValue v ? (v.TryGetValue(out int i) ? i : v.TryGetValue(out double d) ? (int)d : fallback) : fallback;
    }

    public sealed class ToolError(string message) : Exception(message);
}
