using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace VsLive.Mcp
{
    /// <summary>
    /// Stdio MCP bridge for clients that do not yet speak native Streamable HTTP + OAuth 2.1.
    /// When the Editor is open with the MCP Server plugin enabled, connects over HTTP with Bearer
    /// approval (printing the verification code to stderr) and blocks when the plugin is off.
    /// When the Editor is closed, keeps offline Mod Doctor / vs_start / log tools available.
    /// </summary>
    internal static class Program
    {
        static async Task Main(string[] args)
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;

            int apiPort = ResolveApiPort(args);
            string clientName = ResolveOption(args, "--name", "VSLIVE_MCP_CLIENT_NAME") ?? "Stdio Bridge Agent";
            string requestedScope = ResolveOption(args, "--scope", "VSLIVE_MCP_SCOPES") ?? "watch play edit control";

            using var bridge = new StdioBridge(apiPort, clientName, requestedScope);
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject req = null;
                try { req = JsonNode.Parse(line) as JsonObject; }
                catch { continue; }
                if (req == null) continue;

                var id = req["id"];
                var method = (string)req["method"];
                var p = req["params"] as JsonObject ?? new JsonObject();
                if (id == null) continue; // notification: no reply

                try
                {
                    var result = await bridge.HandleAsync(req, method, p);
                    Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
                }
                catch (RpcError e)
                {
                    Write(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message },
                    });
                }
                catch (Exception e)
                {
                    Write(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message },
                    });
                }
            }
        }

        static int ResolveApiPort(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--api-port" && int.TryParse(args[i + 1], out int ap) && ap is > 0 and <= 65534)
                    return ap;
            }
            var env = Environment.GetEnvironmentVariable("VSLIVE_API_PORT");
            if (int.TryParse(env, out int ep) && ep is > 0 and <= 65534)
                return ep;
            return 47800;
        }

        static string ResolveOption(string[] args, string flag, string envVar)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == flag && !string.IsNullOrWhiteSpace(args[i + 1]))
                    return args[i + 1].Trim();
            }
            var env = Environment.GetEnvironmentVariable(envVar);
            return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
        }

        static void Write(JsonObject msg) => Console.Out.WriteLine(msg.ToJsonString());

        sealed class StdioBridge : IDisposable
        {
            // On a busy computer an open editor can take a while to say that it is there. An agent waits rather than fails.
            static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

            readonly int apiPort;
            readonly string clientName;
            readonly string requestedScope;
            readonly HttpClient editorHttp;
            readonly HttpClient mcpHttp;
            readonly Tools offlineTools;

            string accessToken = Environment.GetEnvironmentVariable("VSLIVE_MCP_TOKEN");
            string refreshToken;
            string clientId;
            string sessionId;

            public StdioBridge(int apiPort, string clientName, string requestedScope)
            {
                this.apiPort = apiPort;
                this.clientName = clientName;
                this.requestedScope = requestedScope;
                editorHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{apiPort + 1}/"),
                    Timeout = Patience,
                };
                mcpHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                {
                    Timeout = TimeSpan.FromMinutes(10),
                };
                offlineTools = new Tools(apiPort, null);
            }

            public void Dispose()
            {
                editorHttp.Dispose();
                mcpHttp.Dispose();
            }

            public async Task<JsonNode> HandleAsync(JsonObject rawReq, string method, JsonObject p)
            {
                // Agents' programs give a server ten seconds to start, some of them. Before the first approval this answer
                // is the same whether an editor is open or not, so no busy editor may hold it up.
                if (method is "initialize" or "ping" && string.IsNullOrEmpty(accessToken) &&
                    Environment.GetEnvironmentVariable("VSLIVE_BRIDGE_AUTH_ON_INIT") != "1")
                    return method == "ping" ? new JsonObject() : BuildInitializeResult(p);

                var editorMcp = await ProbeEditorMcpAsync();
                if (!editorMcp.EditorOpen)
                    return await HandleLocalAsync(method, p);

                if (!editorMcp.PluginEnabled || !editorMcp.Running || string.IsNullOrEmpty(editorMcp.Url))
                {
                    if (method == "initialize")
                        return BuildInitializeResult(p);
                    if (method == "ping")
                        return new JsonObject();
                    if (method == "tools/list")
                        return new JsonObject { ["tools"] = offlineTools.List() };

                    throw new RpcError(-32001, "The MCP Server plugin is disabled in ModWerks. Enable it in Plugins or Agents to allow agent connections.");
                }

                var baseUrl = editorMcp.Url.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase)
                    ? editorMcp.Url[..^4]
                    : editorMcp.Url.TrimEnd('/');

                await EnsureTokenAsync(baseUrl);

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var reqMsg = new HttpRequestMessage(HttpMethod.Post, editorMcp.Url)
                    {
                        Content = new StringContent(rawReq.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                    reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    if (!string.IsNullOrEmpty(sessionId))
                        reqMsg.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);

                    using var res = await mcpHttp.SendAsync(reqMsg);
                    if (res.Headers.TryGetValues("Mcp-Session-Id", out var sidVals))
                    {
                        var sid = sidVals.FirstOrDefault();
                        if (!string.IsNullOrEmpty(sid)) sessionId = sid;
                    }

                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        if (attempt == 0 && await TryRefreshAsync(baseUrl))
                            continue;
                        accessToken = null;
                        refreshToken = null;
                        if (Environment.GetEnvironmentVariable("VSLIVE_MCP_TOKEN") != null)
                            throw new RpcError(-32001, "Supplied VSLIVE_MCP_TOKEN was rejected (unauthorized, revoked, or expired).");
                        await EnsureTokenAsync(baseUrl);
                        continue;
                    }

                    var body = await res.Content.ReadAsStringAsync();
                    if (!res.IsSuccessStatusCode)
                        throw new RpcError(-32603, $"Editor MCP server returned HTTP {(int)res.StatusCode}: {body}");

                    var parsed = JsonNode.Parse(body) as JsonObject
                        ?? throw new RpcError(-32603, "Invalid JSON-RPC response from Editor MCP server.");
                    if (parsed["error"] is JsonObject errObj)
                    {
                        int code = errObj["code"]?.GetValue<int>() ?? -32603;
                        string msg = (string)errObj["message"] ?? "Unknown MCP server error.";
                        throw new RpcError(code, msg);
                    }
                    return parsed["result"]?.DeepClone();
                }

                throw new RpcError(-32001, "Authentication with ModWerks failed.");
            }

            async Task<JsonNode> HandleLocalAsync(string method, JsonObject p) => method switch
            {
                "initialize" => BuildInitializeResult(p),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = offlineTools.List() },
                "tools/call" => await offlineTools.Call(
                    (string)p["name"] ?? throw new RpcError(-32602, "missing tool name"),
                    p["arguments"] as JsonObject ?? new JsonObject()),
                _ => throw new RpcError(-32601, $"method not found: {method}"),
            };

            static JsonObject BuildInitializeResult(JsonObject p) => new()
            {
                ["protocolVersion"] = (string)p["protocolVersion"] ?? "2025-03-26",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "vs-live", ["version"] = typeof(Program).Assembly.GetName().Version.ToString(3) },
                ["instructions"] = Tools.Instructions,
            };

            async Task<(bool EditorOpen, bool PluginEnabled, bool Running, string Url)> ProbeEditorMcpAsync()
            {
                try
                {
                    using var cts = new CancellationTokenSource(Patience);
                    // The open route. An older editor has none and answers /state without a secret.
                    using var health = await editorHttp.GetAsync("health", cts.Token);
                    var json = health.StatusCode == HttpStatusCode.NotFound
                        ? await editorHttp.GetStringAsync("state", cts.Token)
                        : await health.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cts.Token);
                    var node = JsonNode.Parse(json) as JsonObject;
                    var mcp = node?["mcp"] as JsonObject;
                    bool enabled = mcp?["pluginEnabled"]?.GetValue<bool>() ?? true;
                    bool running = mcp?["running"]?.GetValue<bool>() ?? false;
                    var url = (string)mcp?["url"];
                    return (true, enabled, running, url);
                }
                catch (HttpRequestException ex) when (IsConnectionRefused(ex))
                {
                    return (false, false, false, null);
                }
                catch (OperationCanceledException)
                {
                    throw new RpcError(-32001, $"ModWerks did not answer for {Patience.TotalSeconds:0} seconds. Nothing was done. Try again when the computer is less busy.");
                }
                catch (Exception ex)
                {
                    throw new RpcError(-32001, $"ModWerks did not answer cleanly while checking MCP state: {ex.Message}");
                }
            }

            static bool IsConnectionRefused(HttpRequestException ex)
            {
                for (Exception cur = ex; cur != null; cur = cur.InnerException)
                {
                    if (cur is SocketException se && se.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset)
                        return true;
                }
                return false;
            }

            async Task EnsureTokenAsync(string baseUrl)
            {
                if (!string.IsNullOrWhiteSpace(accessToken)) return;

                using var startReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/bridge/request")
                {
                    Content = new StringContent(new JsonObject
                    {
                        ["client_name"] = clientName,
                        ["scope"] = requestedScope,
                    }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                using var startRes = await mcpHttp.SendAsync(startReq);
                var startBody = await startRes.Content.ReadAsStringAsync();
                if (!startRes.IsSuccessStatusCode)
                    throw new RpcError(-32001, $"Could not start approval request with Editor: {startBody}");

                var started = JsonNode.Parse(startBody) as JsonObject;
                var requestId = (string)started?["request_id"];
                var code = (string)started?["verification_code"];
                var pollSecret = (string)started?["poll_secret"];
                clientId = (string)started?["client_id"];

                Console.Error.WriteLine($"[vs-live MCP] Approval required in ModWerks for '{clientName}'.");
                Console.Error.WriteLine($"[vs-live MCP] Verification code: {code}");
                Console.Error.WriteLine("[vs-live MCP] Match this code in the Editor approval dialog and click Allow.");
                Console.Error.Flush();

                var deadline = DateTime.UtcNow.AddMinutes(5);
                while (DateTime.UtcNow < deadline)
                {
                    var pollUrl = $"{baseUrl}/bridge/poll/{Uri.EscapeDataString(requestId)}?poll_secret={Uri.EscapeDataString(pollSecret)}";
                    using var pollRes = await mcpHttp.GetAsync(pollUrl);
                    var pollText = await pollRes.Content.ReadAsStringAsync();
                    if (!pollRes.IsSuccessStatusCode)
                        throw new RpcError(-32001, $"Bridge approval poll failed (HTTP {(int)pollRes.StatusCode}): {pollText}");
                    var pollNode = JsonNode.Parse(pollText) as JsonObject;
                    var status = (string)pollNode?["status"];

                    if (status == "approved")
                    {
                        accessToken = (string)pollNode["access_token"];
                        refreshToken = (string)pollNode["refresh_token"];
                        if (string.IsNullOrWhiteSpace(accessToken))
                            throw new RpcError(-32001, "Editor approved bridge connection but did not return an access token.");
                        Console.Error.WriteLine($"[vs-live MCP] Connected ({code}) with permissions: {(string)pollNode["scope"]}");
                        Console.Error.Flush();
                        return;
                    }
                    if (status is "denied" or "expired" or "consumed")
                        throw new RpcError(-32001, $"Connection {status} in ModWerks ({code}).");
                }

                throw new RpcError(-32001, $"Timed out waiting for approval in ModWerks ({code}).");
            }

            async Task<bool> TryRefreshAsync(string baseUrl)
            {
                if (string.IsNullOrWhiteSpace(refreshToken)) return false;
                try
                {
                    var form = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("grant_type", "refresh_token"),
                        new KeyValuePair<string, string>("refresh_token", refreshToken),
                        new KeyValuePair<string, string>("client_id", clientId ?? ""),
                    });
                    using var res = await mcpHttp.PostAsync($"{baseUrl}/token", form);
                    if (!res.IsSuccessStatusCode) return false;
                    var node = JsonNode.Parse(await res.Content.ReadAsStringAsync()) as JsonObject;
                    var nextAccess = (string)node?["access_token"];
                    var nextRefresh = (string)node?["refresh_token"];
                    if (string.IsNullOrWhiteSpace(nextAccess)) return false;
                    accessToken = nextAccess;
                    if (!string.IsNullOrWhiteSpace(nextRefresh)) refreshToken = nextRefresh;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
}
