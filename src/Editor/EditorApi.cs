using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using VsLive.Checks;

namespace VsLive.Editor
{
    /// <summary>
    /// The editor's own small HTTP API on 127.0.0.1 (default port 47801), so agents can press
    /// Play and Stop and read what the editor shows. Every request runs on the UI thread.
    /// Every route but GET /health needs the editor's secret. Approving agents is done in the window only.
    /// </summary>
    sealed class EditorApi
    {
        public interface IHost
        {
            object State();
            object Health();
            object ArrangePanels(string action, string panel, string target);
            Task<object> Inspect(long? id);
            Task<object> Place(string code);
            Task<object> Select(JsonNode body);
            Task<object> Focus(JsonNode body);
            Task<object> TeleportSelected(JsonNode body);
            object OpenSelectedAsset();
            Task<object> RemoveSelectedEntity();
            Task<object> Play(string world, string playStyle = null, string join = null, string password = null, string[] addModPaths = null, bool? loadOpenMod = null);
            Task<object> Stop();
            Task<object> PopOut(bool popOut);
            Task<object> GetViewport();
            Task<object> SetViewport(JsonNode body);
            Task<object> GetDebugOverlay();
            Task<object> SetDebugOverlay(JsonNode body);
            Task<object> MeasureCost(JsonNode body);
            Task<object> TriggerCompile(JsonNode body);
            object Check();
            Task<object> OpenMod(string folder);
            Task<object> Package(string mod);
            Task<object> CreateMod(JsonNode body);
            Task<object> CreateAsset(JsonNode body);
            object ListAssets();
            object InspectAsset(string path);
            object EditAsset(JsonNode body);
            object AssetHistory(string action, string path);
            Task<object> ImportMedia(JsonNode body);
            Task<object> ImportModel(JsonNode body);
            Task<object> PreviewAsset(JsonNode body);
            Task<object> EngineSchema(string kind, string filter, string domain, int limit);
            object BrowseContent(string source, string kind, string query, int limit);
            object CopyVanillaAsset(JsonNode body);
            object DuplicateAsset(JsonNode body);
            object AssetUses(string path);
            object RenameAsset(JsonNode body);
            object DeleteAsset(JsonNode body);
            object GetAssetVariants(string path);
            object GetTranslations(string locale, bool missingOnly, string query);
            object SetTranslations(JsonNode body);
            object PreviewPatch(string path);
            object GetCreatureAi(string path);
            object EditCreatureAi(JsonNode body);
            object GetCharacterConfig();
            object UpdateCharacterConfig(JsonNode body);
            Task<object> RespawnEntity(JsonNode body);
            Task<object> GetCharacterState();
            Task<object> SetCharacterClass(JsonNode body);
            object GetShapeTree(string path);
            object EditShapeTree(JsonNode body);
            object OpenInModelCreator(JsonNode body);
            Task<object> ListSounds(string domain, string filter, int limit);
            Task<object> PlaySound(JsonNode body);
            Task<object> SpawnParticles(JsonNode body);
            Task<object> ListShaders(string domain, string filter);
            object GetPreferences();
            object UpdatePreferences(JsonNode body);
            object OpenCode(JsonNode body);
            Task<object> SyncCodeProject();
            object GetCodeTemplates();
            Task<object> CreateCodeFile(JsonNode body);
            Task<object> GetDebugStatus();
            Task<object> AttachDebugger(JsonNode body);
            object GetProblems();
            object GetWorldConfig();
            object EditWorldConfig(JsonNode body);
            Task<object> WorldGenInfo(string domain, string filter);
            Task<object> WorldRegen(JsonNode body);
            Task<object> WorldScan(JsonNode body, string cx, string cz, string radius, string codes, string structureFilter);
            Task<object> WorldSettingsGet(string mod, string filter);
            Task<object> WorldSettingsSet(JsonNode body);
            Task<object> WorldEnvironmentGet();
            Task<object> WorldEnvironmentSet(JsonNode body);
            object GetManifest();
            object EditManifest(JsonNode body);
            Task<object> ShipPreflight(JsonNode body);
            object ListPackages(string modId);
            Task<object> VerifyPackage(JsonNode body);
            object BuildReleaseBundle(JsonNode body);
            Task<object> PublishRelease(JsonNode body);
            object GetMcpState();
            Task<object> SetMcpPlugin(JsonNode body);
            object GetMcpPending();
            object ApproveMcpPending(JsonNode body);
            object DenyMcpPending(JsonNode body);
            object RevokeMcpAgent(JsonNode body);
            object GetMcpActivity(int max);
            object DriveUi(JsonNode body);
            byte[] Screenshot(int maxWidth, bool dialog);
        }

        internal sealed class ForbiddenException(string message) : Exception(message);
        sealed class UnauthorizedException(string message) : Exception(message);
        sealed class UnknownRouteException(string message) : Exception(message);

        readonly IHost host;
        readonly Dispatcher ui;
        readonly string secret;
        readonly bool testApprovals;

        public EditorApi(IHost host, Dispatcher ui, int port, string secret, bool testApprovals)
        {
            this.host = host;
            this.ui = ui;
            this.secret = secret;
            this.testApprovals = testApprovals;
            var listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); } catch (SocketException) { return; } // another editor has the port
            new Thread(() =>
            {
                while (true)
                {
                    try { var c = listener.AcceptTcpClient(); _ = Task.Run(() => Serve(c)); }
                    catch { Thread.Sleep(500); }
                }
            }) { IsBackground = true, Name = "vs-live editor API" }.Start();
        }

        async Task Serve(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                int status = 200; object result;
                try
                {
                    var (method, path, query, supplied, raw) = await Read(stream);
                    var route = Commands.Find(Commands.Editor, method, path);   // what is not there does not exist
                    if (route is not { NoSecret: true } && !VsLive.Checks.ApiSecret.Matches(secret, supplied))
                        throw new UnauthorizedException("unauthorized: this editor's API needs its secret. Agents connect through MCP and the user's approval; a script that starts the editor can set " + VsLive.Checks.ApiSecret.EditorVariable + ".");
                    if (route == null)
                        throw new UnknownRouteException($"no route {method} {path}. Routes: {string.Join(", ", Commands.Help(Commands.Editor))}");
                    // What decides who may drive the editor. Served only to a test editor with its own approvals file.
                    if (route.UserOnly && !testApprovals)
                        throw new ForbiddenException("forbidden: only the user can do this, in the editor window.");
                    var body = raw.Length > 0 ? JsonNode.Parse(Encoding.UTF8.GetString(raw)) : null;
                    if (Commands.Refusal(route, body, query.Keys) is string refused) throw new ArgumentException(refused);
                    result = route.Name switch
                    {
                        "GET /health" => await ui.InvokeAsync(host.Health),
                        "GET /state" => await ui.InvokeAsync(host.State),
                        "GET /screenshot" => await ui.InvokeAsync(() => host.Screenshot(
                            query.TryGetValue("max_width", out var mw) && int.TryParse(mw, out int parsedMw) ? parsedMw : 1280,
                            query.TryGetValue("dialog", out var dialog) && dialog == "1")),
                        "POST /layout" => await ui.InvokeAsync(() => host.ArrangePanels(body?["action"]?.GetValue<string>(),
                            body?["panel"]?.GetValue<string>(), body?["target"]?.GetValue<string>())),
                        "POST /play" => await await ui.InvokeAsync(() => host.Play(
                            body?["world"]?.GetValue<string>(),
                            body?["play_style"]?.GetValue<string>() ?? body?["playStyle"]?.GetValue<string>(),
                            body?["join"]?.GetValue<string>(),
                            body?["password"]?.GetValue<string>(),
                            ReadStringArray(body?["add_mod_paths"] ?? body?["addModPaths"]),
                            body?["load_open_mod"] is JsonValue lom && lom.TryGetValue(out bool lb) ? lb : (body?["loadOpenMod"] is JsonValue lom2 && lom2.TryGetValue(out bool lb2) ? lb2 : null))),
                        "POST /join" => await await ui.InvokeAsync(() =>
                        {
                            var join = body?["join"]?.GetValue<string>();
                            if (string.IsNullOrWhiteSpace(join)) throw new ArgumentException("join is required, e.g. 127.0.0.1:42420");
                            join = VsLive.Checks.LoopbackAddress.NormalizeOrThrow(join);
                            return host.Play(
                                null,
                                null,
                                join,
                                body?["password"]?.GetValue<string>(),
                                ReadStringArray(body?["add_mod_paths"] ?? body?["addModPaths"]),
                                body?["load_open_mod"] is JsonValue lom && lom.TryGetValue(out bool lb) ? lb : (body?["loadOpenMod"] is JsonValue lom2 && lom2.TryGetValue(out bool lb2) ? lb2 : null));
                        }),
                        "POST /stop" => await await ui.InvokeAsync(host.Stop),
                        "POST /inspect" => await await ui.InvokeAsync(() => host.Inspect(body?["id"]?.GetValue<long>())),
                        "POST /place" => await await ui.InvokeAsync(() => host.Place(body?["code"]?.GetValue<string>())),
                        "POST /select" => await await ui.InvokeAsync(() => host.Select(body)),
                        "POST /focus" => await await ui.InvokeAsync(() => host.Focus(body)),
                        "POST /teleport_selected" => await await ui.InvokeAsync(() => host.TeleportSelected(body)),
                        "POST /select/open_asset" => await ui.InvokeAsync(host.OpenSelectedAsset),
                        "POST /select/remove" => await await ui.InvokeAsync(host.RemoveSelectedEntity),
                        "GET /check" => await ui.InvokeAsync(host.Check),
                        "POST /open" => await await ui.InvokeAsync(() => host.OpenMod(body?["mod"]?.GetValue<string>())),
                        "POST /package" => await await ui.InvokeAsync(() => host.Package(body?["mod"]?.GetValue<string>())),
                        "POST /mod/create" => await await ui.InvokeAsync(() => host.CreateMod(body)),
                        "POST /asset/create" => await await ui.InvokeAsync(() => host.CreateAsset(body)),
                        "GET /asset/list" => await ui.InvokeAsync(host.ListAssets),
                        "GET /asset/read" => await ui.InvokeAsync(() => host.InspectAsset(query.GetValueOrDefault("path"))),
                        "POST /asset/update" => await ui.InvokeAsync(() => host.EditAsset(body)),
                        "POST /asset/undo" => await ui.InvokeAsync(() => host.AssetHistory("undo", body?["path"]?.GetValue<string>())),
                        "POST /asset/redo" => await ui.InvokeAsync(() => host.AssetHistory("redo", body?["path"]?.GetValue<string>())),
                        "POST /asset/import" => await await ui.InvokeAsync(() => host.ImportMedia(body)),
                        "POST /model/import" => await await ui.InvokeAsync(() => host.ImportModel(body)),
                        "POST /asset/preview" => await await ui.InvokeAsync(() => host.PreviewAsset(body)),
                        "GET /asset/schema" => await await ui.InvokeAsync(() => host.EngineSchema(
                            query.GetValueOrDefault("kind"),
                            query.GetValueOrDefault("filter"),
                            query.GetValueOrDefault("domain"),
                            int.TryParse(query.GetValueOrDefault("limit"), out int lim) ? lim : 50)),
                        "GET /content/browse" => await ui.InvokeAsync(() => host.BrowseContent(
                            query.GetValueOrDefault("source"),
                            query.GetValueOrDefault("kind"),
                            query.GetValueOrDefault("query"),
                            int.TryParse(query.GetValueOrDefault("limit"), out int blim) ? blim : 100)),
                        "POST /content/copy_vanilla" => await ui.InvokeAsync(() => host.CopyVanillaAsset(body)),
                        "POST /content/duplicate" => await ui.InvokeAsync(() => host.DuplicateAsset(body)),
                        "POST /content/delete" => await ui.InvokeAsync(() => host.DeleteAsset(body)),
                        "GET /asset/uses" => await ui.InvokeAsync(() => host.AssetUses(query.GetValueOrDefault("path"))),
                        "POST /asset/rename" => await ui.InvokeAsync(() => host.RenameAsset(body)),
                        "GET /asset/variants" => await ui.InvokeAsync(() => host.GetAssetVariants(query.GetValueOrDefault("path"))),
                        "GET /translations" => await ui.InvokeAsync(() => host.GetTranslations(
                            query.GetValueOrDefault("locale"),
                            bool.TryParse(query.GetValueOrDefault("missing_only"), out bool mo) && mo,
                            query.GetValueOrDefault("query"))),
                        "POST /translations" => await ui.InvokeAsync(() => host.SetTranslations(body)),
                        "GET /patch/preview" => await ui.InvokeAsync(() => host.PreviewPatch(query.GetValueOrDefault("path"))),
                        "GET /creature/ai" => await ui.InvokeAsync(() => host.GetCreatureAi(query.GetValueOrDefault("path"))),
                        "POST /creature/ai" => await ui.InvokeAsync(() => host.EditCreatureAi(body)),
                        "GET /character/config" => await ui.InvokeAsync(host.GetCharacterConfig),
                        "POST /character/config" => await ui.InvokeAsync(() => host.UpdateCharacterConfig(body)),
                        "POST /entity/respawn" => await await ui.InvokeAsync(() => host.RespawnEntity(body)),
                        "GET /character" => await await ui.InvokeAsync(host.GetCharacterState),
                        "POST /character/class" => await await ui.InvokeAsync(() => host.SetCharacterClass(body)),
                        "GET /shape" => await ui.InvokeAsync(() => host.GetShapeTree(query.GetValueOrDefault("path"))),
                        "POST /shape" => await ui.InvokeAsync(() => host.EditShapeTree(body)),
                        "POST /shape/open-model-creator" => await ui.InvokeAsync(() => host.OpenInModelCreator(body)),
                        "GET /sounds" => await await ui.InvokeAsync(() => host.ListSounds(
                            query.GetValueOrDefault("domain"),
                            query.GetValueOrDefault("filter"),
                            int.TryParse(query.GetValueOrDefault("limit"), out int slim) ? slim : 100)),
                        "POST /sound/play" => await await ui.InvokeAsync(() => host.PlaySound(body)),
                        "POST /particles/spawn" => await await ui.InvokeAsync(() => host.SpawnParticles(body)),
                        "GET /shaders" => await await ui.InvokeAsync(() => host.ListShaders(
                            query.GetValueOrDefault("domain"),
                            query.GetValueOrDefault("filter"))),
                        "GET /preferences" => await ui.InvokeAsync(host.GetPreferences),
                        "POST /preferences" => await ui.InvokeAsync(() => host.UpdatePreferences(body)),
                        "POST /code/open" => await ui.InvokeAsync(() => host.OpenCode(body)),
                        "POST /code/project" => await await ui.InvokeAsync(host.SyncCodeProject),
                        "GET /code/templates" => await ui.InvokeAsync(host.GetCodeTemplates),
                        "POST /code/create" => await await ui.InvokeAsync(() => host.CreateCodeFile(body)),
                        "GET /code/debug" => await await ui.InvokeAsync(host.GetDebugStatus),
                        "POST /code/debug/attach" => await await ui.InvokeAsync(() => host.AttachDebugger(body)),
                        "GET /problems" => await ui.InvokeAsync(host.GetProblems),
                        "GET /worldconfig" => await ui.InvokeAsync(host.GetWorldConfig),
                        "POST /worldconfig" => await ui.InvokeAsync(() => host.EditWorldConfig(body)),
                        "GET /world/gen" => await await ui.InvokeAsync(() => host.WorldGenInfo(query.GetValueOrDefault("domain"), query.GetValueOrDefault("filter"))),
                        "POST /world/regen" => await await ui.InvokeAsync(() => host.WorldRegen(body)),
                        "GET /world/scan" => await await ui.InvokeAsync(() => host.WorldScan(null, query.GetValueOrDefault("cx"), query.GetValueOrDefault("cz"), query.GetValueOrDefault("radius"), query.GetValueOrDefault("codes"), query.GetValueOrDefault("structure_filter"))),
                        "POST /world/scan" => await await ui.InvokeAsync(() => host.WorldScan(body, null, null, null, null, null)),
                        "GET /world/settings" => await await ui.InvokeAsync(() => host.WorldSettingsGet(query.GetValueOrDefault("mod"), query.GetValueOrDefault("filter"))),
                        "POST /world/settings" => await await ui.InvokeAsync(() => host.WorldSettingsSet(body)),
                        "GET /world/environment" => await await ui.InvokeAsync(host.WorldEnvironmentGet),
                        "POST /world/environment" => await await ui.InvokeAsync(() => host.WorldEnvironmentSet(body)),
                        "GET /manifest" => await ui.InvokeAsync(host.GetManifest),
                        "POST /manifest" => await ui.InvokeAsync(() => host.EditManifest(body)),
                        "GET /ship/preflight" => await await ui.InvokeAsync(() => host.ShipPreflight(null)),
                        "POST /ship/preflight" => await await ui.InvokeAsync(() => host.ShipPreflight(body)),
                        "GET /ship/packages" => await ui.InvokeAsync(() => host.ListPackages(query.GetValueOrDefault("mod_id") ?? query.GetValueOrDefault("modId"))),
                        "POST /ship/verify" => await await ui.InvokeAsync(() => host.VerifyPackage(body)),
                        "POST /ship/release-bundle" => await ui.InvokeAsync(() => host.BuildReleaseBundle(body)),
                        "POST /ship/publish" => await await ui.InvokeAsync(() => host.PublishRelease(body)),
                        "GET /mcp/state" => await ui.InvokeAsync(host.GetMcpState),
                        "POST /mcp/plugin" => await await ui.InvokeAsync(() => host.SetMcpPlugin(body)),
                        "GET /mcp/pending" => await ui.InvokeAsync(host.GetMcpPending),
                        "POST /mcp/approve" => await ui.InvokeAsync(() => host.ApproveMcpPending(body)),
                        "POST /mcp/deny" => await ui.InvokeAsync(() => host.DenyMcpPending(body)),
                        "POST /mcp/revoke" => await ui.InvokeAsync(() => host.RevokeMcpAgent(body)),
                        "GET /mcp/activity" => await ui.InvokeAsync(() => host.GetMcpActivity(
                            int.TryParse(query.GetValueOrDefault("max"), out int mMax) ? mMax : 50)),
                        "POST /ui" => await ui.InvokeAsync(() => host.DriveUi(body)),
                        "GET /viewport" => await await ui.InvokeAsync(host.GetViewport),
                        "POST /viewport" => await await ui.InvokeAsync(() => host.SetViewport(body)),
                        "GET /debug/overlay" => await await ui.InvokeAsync(host.GetDebugOverlay),
                        "POST /debug/overlay" => await await ui.InvokeAsync(() => host.SetDebugOverlay(body)),
                        "POST /cost" => await await ui.InvokeAsync(() => host.MeasureCost(body)),
                        "POST /compile" => await await ui.InvokeAsync(() => host.TriggerCompile(body)),
                        "POST /popout" => await await ui.InvokeAsync(() => host.PopOut(body?["out"]?.GetValue<bool>() ?? true)),
                        _ => Fail(out status, 500, $"{route.Name} is in Commands.json but has no handler"),
                    };
                }
                catch (UnauthorizedException e)
                {
                    result = Fail(out status, 401, e.Message);
                }
                catch (UnknownRouteException e)
                {
                    result = Fail(out status, 404, e.Message);
                }
                catch (ForbiddenException e)
                {
                    result = Fail(out status, 403, e.Message);
                }
                catch (Exception e) when (e is ArgumentException or KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException or InvalidOperationException or Newtonsoft.Json.JsonException or System.Text.Json.JsonException)
                {
                    result = Fail(out status, 400, e.Message);
                }
                catch (Exception e) { result = Fail(out status, 500, e.Message); }

                string contentType;
                byte[] bytes;
                if (result is byte[] png)
                {
                    contentType = "image/png";
                    bytes = png;
                }
                else
                {
                    contentType = "application/json; charset=utf-8";
                    bytes = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { WriteIndented = true });
                }
                var head = $"HTTP/1.1 {status} {(status < 400 ? "OK" : "Error")}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                try { await stream.WriteAsync(Encoding.ASCII.GetBytes(head)); await stream.WriteAsync(bytes); } catch (IOException) { }
            }
        }

        static string[] ReadStringArray(JsonNode node) =>
            node is JsonArray arr
                ? arr.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
                : null;

        static object Fail(out int status, int code, string message) { status = code; return new { error = message }; }

        static Dictionary<string, string> ParseQuery(string rawTarget)
        {
            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int idx = rawTarget.IndexOf('?');
            if (idx < 0) return q;
            foreach (var pair in rawTarget[(idx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                q[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
            return q;
        }

        static async Task<(string Method, string Path, Dictionary<string, string> Query, string Secret, byte[] Body)> Read(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int end;
            while ((end = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).IndexOf("\r\n\r\n"u8)) < 0)
            {
                int n = await stream.ReadAsync(chunk);
                if (n == 0 || buffer.Length > 100_000) throw new IOException("bad request");
                buffer.Write(chunk, 0, n);
            }
            var all = buffer.ToArray();
            var lines = Encoding.ASCII.GetString(all, 0, end).Split("\r\n");
            var first = lines[0].Split(' ');
            string supplied = null;
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line[..colon].Trim().Equals(VsLive.Checks.ApiSecret.Header, StringComparison.OrdinalIgnoreCase))
                    supplied = line[(colon + 1)..].Trim();
                // A web page can point its own name at this computer; the name is still in the request.
                if (line[..colon].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase) &&
                    !VsLive.Checks.LoopbackAddress.TryNormalize(line[(colon + 1)..], out _, out _, out _, out _))
                    throw new ForbiddenException("forbidden: foreign Host header");
                if (line[..colon].Trim().Equals("Origin", StringComparison.OrdinalIgnoreCase) &&
                    !IsLoopbackOrigin(line[(colon + 1)..].Trim()))
                    throw new ForbiddenException("forbidden: foreign Origin header");
            }
            int length = lines.Select(l => l.Split(':', 2)).Where(kv => kv.Length == 2 && kv[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                              .Select(kv => int.TryParse(kv[1].Trim(), out int n) && n is >= 0 and <= 64_000_000 ? n : throw new ArgumentException("invalid Content-Length")).FirstOrDefault();
            var body = new MemoryStream();
            body.Write(all, end + 4, all.Length - end - 4);
            while (body.Length < length) { int n = await stream.ReadAsync(chunk); if (n == 0) break; body.Write(chunk, 0, n); }
            var rawTarget = first.Length > 1 ? first[1] : "/";
            var path = rawTarget.Split('?')[0];
            return (first[0].ToUpperInvariant(), path, ParseQuery(rawTarget), supplied, body.ToArray());
        }
        static bool IsLoopbackOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return true;
            if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return false;
            var host = uri.Host;
            return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
        }
    }
}
