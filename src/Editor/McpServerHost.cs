using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using VsLive.Mcp;

namespace VsLive.Editor
{
    /// <summary>
    /// Built-in Streamable HTTP MCP server + OAuth 2.1 authorization/resource server hosted in-process
    /// via Kestrel on 127.0.0.1. Never touches non-loopback interfaces or foreign browser Origins.
    /// </summary>
    internal sealed class McpServerHost : IAsyncDisposable
    {
        readonly McpAuthStore store;
        readonly Tools tools;
        readonly Func<int> tokenExpiryDaysProvider;
        readonly Func<McpScope> defaultScopesProvider;
        readonly ConcurrentDictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);
        readonly SemaphoreSlim lifecycleLock = new(1, 1);

        WebApplication app;
        int boundPort;
        string lastError;

        public bool IsRunning => app != null;
        public int Port => boundPort;
        public string LastError => lastError;

        public McpServerHost(
            McpAuthStore store,
            Tools tools,
            Func<int> tokenExpiryDaysProvider,
            Func<McpScope> defaultScopesProvider)
        {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.tools = tools ?? throw new ArgumentNullException(nameof(tools));
            this.tokenExpiryDaysProvider = tokenExpiryDaysProvider;
            this.defaultScopesProvider = defaultScopesProvider;
        }

        public async Task<(bool Ok, string Error)> StartAsync(int port)
        {
            await lifecycleLock.WaitAsync();
            try
            {
                if (app != null && boundPort == port)
                    return (true, null);

                await StopLockedAsync();

                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, "");
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, port);
                });

                var built = builder.Build();
                ConfigurePipeline(built, port);
                await built.StartAsync();

                app = built;
                boundPort = port;
                lastError = null;
                return (true, null);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                try { await StopLockedAsync(); } catch { }
                return (false, ex.Message);
            }
            finally
            {
                lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await lifecycleLock.WaitAsync();
            try
            {
                await StopLockedAsync();
            }
            finally
            {
                lifecycleLock.Release();
            }
        }

        async Task StopLockedAsync()
        {
            sessions.Clear();
            boundPort = 0;
            if (app == null) return;
            var current = app;
            app = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await current.StopAsync(cts.Token);
            }
            catch { }
            try { await current.DisposeAsync(); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            lifecycleLock.Dispose();
        }

        void ConfigurePipeline(WebApplication webApp, int port)
        {
            string BaseUrl() => $"http://127.0.0.1:{port}";
            string ResourceUrl() => $"{BaseUrl()}/mcp";

            // 1. Strict loopback + Origin check on every request before routing.
            webApp.Use(async (ctx, next) =>
            {
                var remoteIp = ctx.Connection.RemoteIpAddress;
                if (remoteIp != null && !IPAddress.IsLoopback(remoteIp))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await WriteJsonAsync(ctx, 403, new { error = "forbidden", error_description = "Only 127.0.0.1 loopback connections are permitted." });
                    return;
                }

                // A web page can point its own name at this computer; the name is still in the request.
                if (ctx.Request.Host.HasValue && !VsLive.Checks.LoopbackAddress.TryNormalize(ctx.Request.Host.Value, out _, out _, out _, out _))
                {
                    await WriteJsonAsync(ctx, 403, new { error = "forbidden", error_description = "Foreign Host header rejected." });
                    return;
                }

                if (ctx.Request.Headers.TryGetValue("Origin", out var origins))
                {
                    foreach (var origin in origins)
                    {
                        if (!McpAuthStore.IsLoopbackOrigin(origin))
                        {
                            await WriteJsonAsync(ctx, 403, new { error = "forbidden", error_description = "Foreign Origin header rejected." });
                            return;
                        }
                    }
                }

                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.Headers["Pragma"] = "no-cache";
                await next();
            });

            // 2. OAuth 2.1 + MCP Protected Resource Metadata
            webApp.MapGet("/.well-known/oauth-protected-resource", (HttpContext ctx) =>
                WriteJsonAsync(ctx, 200, ProtectedResourceMetadata(BaseUrl(), ResourceUrl())));
            webApp.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpContext ctx) =>
                WriteJsonAsync(ctx, 200, ProtectedResourceMetadata(BaseUrl(), ResourceUrl())));

            webApp.MapGet("/.well-known/oauth-authorization-server", (HttpContext ctx) =>
                WriteJsonAsync(ctx, 200, AuthorizationServerMetadata(BaseUrl())));
            webApp.MapGet("/.well-known/openid-configuration", (HttpContext ctx) =>
                WriteJsonAsync(ctx, 200, AuthorizationServerMetadata(BaseUrl())));

            // 3. Dynamic Client Registration (RFC 7591)
            webApp.MapPost("/register", async (HttpContext ctx) =>
            {
                var body = await ReadJsonObjectAsync(ctx);
                if (body == null)
                    return JsonResult(400, new { error = "invalid_client_metadata", error_description = "JSON request body is required." });

                var name = (string)body["client_name"];
                var uris = (body["redirect_uris"] as JsonArray)?.Select(n => (string)n).ToList();
                var (ok, err, cid, cname, cleanUris) = store.RegisterClient(name, uris);
                if (!ok)
                    return JsonResult(400, new { error = "invalid_redirect_uri", error_description = err });

                return JsonResult(201, new
                {
                    client_id = cid,
                    client_name = cname,
                    redirect_uris = cleanUris,
                    grant_types = new[] { "authorization_code", "refresh_token" },
                    response_types = new[] { "code" },
                    token_endpoint_auth_method = "none",
                    scope = "watch play edit control",
                    client_id_issued_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                });
            });

            // 4. OAuth 2.1 Authorization Endpoint (holds HTTP open until in-editor dialog decides)
            webApp.MapGet("/authorize", async (HttpContext ctx) =>
            {
                var q = ctx.Request.Query;
                string responseType = q["response_type"];
                string clientId = q["client_id"];
                string redirectUri = q["redirect_uri"];
                string state = q["state"];
                string scopeText = q["scope"];
                string codeChallenge = q["code_challenge"];
                string codeChallengeMethod = q["code_challenge_method"];
                string resource = q["resource"];

                var (validClient, cliErr, clientName) = store.ValidateAuthorizeRequest(clientId, redirectUri);
                if (!validClient)
                {
                    await WriteHtmlErrorAsync(ctx, 400, "Invalid authorization request", cliErr);
                    return;
                }

                if (!string.Equals(responseType, "code", StringComparison.Ordinal))
                {
                    await RedirectErrorAsync(ctx, redirectUri, "unsupported_response_type", "Only response_type=code is supported.", state);
                    return;
                }

                if (string.IsNullOrWhiteSpace(codeChallenge) ||
                    !string.Equals(codeChallengeMethod, "S256", StringComparison.Ordinal))
                {
                    await RedirectErrorAsync(ctx, redirectUri, "invalid_request", "PKCE S256 (code_challenge + code_challenge_method=S256) is required.", state);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(resource) &&
                    !string.Equals(resource.TrimEnd('/'), ResourceUrl().TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(resource.TrimEnd('/'), BaseUrl().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    await RedirectErrorAsync(ctx, redirectUri, "invalid_target", "Requested resource does not match this server.", state);
                    return;
                }

                var reqScopes = McpPermissions.ParseScopes(scopeText);
                if (reqScopes == McpScope.None) reqScopes = defaultScopesProvider();

                var pending = store.CreatePendingApproval("oauth", clientId, clientName, reqScopes, redirectUri);
                using var ctReg = ctx.RequestAborted.Register(() => store.ExpirePending(pending.Id, "Browser request closed."));

                try
                {
                    var completed = await Task.WhenAny(pending.Tcs.Task, Task.Delay(TimeSpan.FromMinutes(5), ctx.RequestAborted));
                    if (completed != pending.Tcs.Task)
                    {
                        store.ExpirePending(pending.Id, "Timed out waiting for user approval.");
                        await RedirectErrorAsync(ctx, redirectUri, "access_denied", "Approval timed out in ModWerks.", state);
                        return;
                    }

                    var decision = await pending.Tcs.Task;
                    if (!decision.Approved || decision.GrantedScopes == McpScope.None)
                    {
                        await RedirectErrorAsync(ctx, redirectUri, "access_denied", decision.DeniedReason ?? "Access denied by user.", state);
                        return;
                    }

                    var authCode = store.CreateAuthorizationCode(clientId, clientName, redirectUri, codeChallenge, decision.GrantedScopes);
                    var target = AppendQuery(redirectUri, new Dictionary<string, string>
                    {
                        ["code"] = authCode,
                        ["state"] = state,
                    });
                    ctx.Response.StatusCode = StatusCodes.Status302Found;
                    ctx.Response.Headers["Location"] = target;
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    await ctx.Response.WriteAsync("<!doctype html><html><body><h2>Approved in ModWerks</h2><p>Returning authorization code to the agent app. You can close this window.</p></body></html>");
                }
                catch (OperationCanceledException)
                {
                    store.ExpirePending(pending.Id, "Authorization request cancelled.");
                }
            });

            // 5. Token & Revocation Endpoints
            webApp.MapPost("/token", async (HttpContext ctx) =>
            {
                var form = await ReadFormOrJsonAsync(ctx);
                if (form == null)
                    return JsonResult(400, new { error = "invalid_request", error_description = "Form or JSON body required." });

                var grantType = form.GetValueOrDefault("grant_type");
                var clientId = form.GetValueOrDefault("client_id");
                int expiryDays = tokenExpiryDaysProvider();

                if (string.Equals(grantType, "authorization_code", StringComparison.Ordinal))
                {
                    var res = store.ExchangeAuthorizationCode(
                        form.GetValueOrDefault("code"),
                        clientId,
                        form.GetValueOrDefault("redirect_uri"),
                        form.GetValueOrDefault("code_verifier"),
                        expiryDays);
                    if (!res.Ok)
                        return JsonResult(400, new { error = "invalid_grant", error_description = res.Error });

                    return JsonResult(200, new
                    {
                        access_token = res.AccessToken,
                        token_type = "Bearer",
                        expires_in = res.ExpiresIn,
                        refresh_token = res.RefreshToken,
                        scope = McpPermissions.ToScopeString(res.Scopes),
                        agent_id = res.AgentId,
                    });
                }

                if (string.Equals(grantType, "refresh_token", StringComparison.Ordinal))
                {
                    var res = store.ExchangeRefreshToken(
                        form.GetValueOrDefault("refresh_token"),
                        clientId,
                        form.GetValueOrDefault("scope"),
                        expiryDays);
                    if (!res.Ok)
                        return JsonResult(400, new { error = "invalid_grant", error_description = res.Error });

                    return JsonResult(200, new
                    {
                        access_token = res.AccessToken,
                        token_type = "Bearer",
                        expires_in = res.ExpiresIn,
                        refresh_token = res.RefreshToken,
                        scope = McpPermissions.ToScopeString(res.Scopes),
                        agent_id = res.AgentId,
                    });
                }

                return JsonResult(400, new { error = "unsupported_grant_type", error_description = "Supported grant_types: authorization_code, refresh_token." });
            });

            webApp.MapPost("/revoke", async (HttpContext ctx) =>
            {
                var form = await ReadFormOrJsonAsync(ctx);
                var token = form?.GetValueOrDefault("token");
                if (!string.IsNullOrWhiteSpace(token))
                    store.RevokeToken(token);
                return JsonResult(200, new { revoked = true });
            });

            // 6. Stdio Bridge Endpoints (for VsLive.Mcp.exe without OAuth browser flow)
            webApp.MapPost("/bridge/request", async (HttpContext ctx) =>
            {
                var body = await ReadJsonObjectAsync(ctx);
                var name = (string)body?["client_name"] ?? "Stdio Bridge Agent";
                var scopeNames = (string)body?["scope"];
                var reqScopes = McpPermissions.ParseScopes(scopeNames);
                if (reqScopes == McpScope.None) reqScopes = defaultScopesProvider();

                var pollSecret = McpAuthStore.RandomHex(24);
                var clientId = "vsl_bridge_" + McpAuthStore.RandomHex(8);
                var pending = store.CreatePendingApproval("bridge", clientId, name, reqScopes, pollSecret: pollSecret);

                return JsonResult(202, new
                {
                    request_id = pending.Id,
                    verification_code = pending.VerificationCode,
                    poll_secret = pollSecret,
                    client_id = clientId,
                    status = "pending",
                    requested_scopes = McpPermissions.ToNames(reqScopes),
                });
            });

            webApp.MapGet("/bridge/poll/{id}", async (HttpContext ctx, string id) =>
            {
                var pollSecret = (string)ctx.Request.Query["poll_secret"];
                var req = store.TryGetPendingForPoll(id, pollSecret);
                if (req == null)
                    return JsonResult(404, new { error = "not_found", error_description = "Unknown bridge request or invalid poll_secret." });

                if (req.Status == "pending")
                {
                    // Short long-poll up to 5 s so the bridge receives approval right away without tight spinning.
                    await Task.WhenAny(req.Tcs.Task, Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted));
                }

                if (req.Status == "pending")
                    return JsonResult(200, new { status = "pending", verification_code = req.VerificationCode });

                if (req.Status == "approved")
                {
                    if (!store.TryConsumeBridgeTokens(req, out var tokenOut, out var refreshOut))
                        return JsonResult(410, new { status = "consumed", error_description = "Bridge tokens were already retrieved." });

                    return JsonResult(200, new
                    {
                        status = "approved",
                        agent_id = req.ResolvedAgentId,
                        client_id = req.ClientId,
                        access_token = tokenOut,
                        refresh_token = refreshOut,
                        scope = McpPermissions.ToScopeString(req.ResolvedGrantedScopes),
                        expires_at = req.ResolvedExpiresAtUtc?.ToString("O"),
                    });
                }

                return JsonResult(200, new { status = req.Status });
            });

            // 7. Streamable HTTP MCP Endpoint (/mcp)
            webApp.MapPost("/mcp", async (HttpContext ctx) => await HandleMcpPostAsync(ctx, BaseUrl(), ResourceUrl()));
            webApp.MapGet("/mcp", async (HttpContext ctx) => await HandleMcpGetAsync(ctx, BaseUrl(), ResourceUrl()));
            webApp.MapDelete("/mcp", async (HttpContext ctx) =>
            {
                var grant = AuthenticateRequest(ctx);
                if (grant == null)
                {
                    await WriteUnauthorizedAsync(ctx, BaseUrl());
                    return;
                }
                if (ctx.Request.Headers.TryGetValue("Mcp-Session-Id", out var sid))
                    sessions.TryRemove(sid.ToString(), out _);
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            });
        }

        async Task HandleMcpGetAsync(HttpContext ctx, string baseUrl, string resourceUrl)
        {
            var grant = AuthenticateRequest(ctx);
            if (grant == null)
            {
                await WriteUnauthorizedAsync(ctx, baseUrl);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            await ctx.Response.WriteAsync($"retry: 5000\n: vs-live MCP connected as {grant.AgentName}\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            try
            {
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ctx.RequestAborted);
                    await ctx.Response.WriteAsync(": keepalive\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException) { }
        }

        async Task HandleMcpPostAsync(HttpContext ctx, string baseUrl, string resourceUrl)
        {
            var grant = AuthenticateRequest(ctx);
            if (grant == null)
            {
                await WriteUnauthorizedAsync(ctx, baseUrl);
                return;
            }

            JsonNode parsed;
            try
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    await WriteJsonAsync(ctx, 400, new { jsonrpc = "2.0", error = new { code = -32700, message = "Empty JSON-RPC body." } });
                    return;
                }
                parsed = JsonNode.Parse(raw);
            }
            catch (JsonException ex)
            {
                await WriteJsonAsync(ctx, 400, new { jsonrpc = "2.0", error = new { code = -32700, message = "Parse error: " + ex.Message } });
                return;
            }

            string sessionId = ctx.Request.Headers["Mcp-Session-Id"].FirstOrDefault();

            if (parsed is JsonArray batch)
            {
                var replies = new JsonArray();
                foreach (var item in batch.OfType<JsonObject>())
                {
                    var (reply, newSid) = await DispatchRpcAsync(item, grant);
                    if (!string.IsNullOrEmpty(newSid)) sessionId = newSid;
                    if (reply != null) replies.Add(reply);
                }
                if (!string.IsNullOrEmpty(sessionId)) ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
                if (replies.Count == 0) { ctx.Response.StatusCode = StatusCodes.Status202Accepted; return; }
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(replies.ToJsonString());
                return;
            }

            if (parsed is not JsonObject single)
            {
                await WriteJsonAsync(ctx, 400, new { jsonrpc = "2.0", error = new { code = -32600, message = "Invalid JSON-RPC request." } });
                return;
            }

            var (resObj, assignedSid) = await DispatchRpcAsync(single, grant);
            if (!string.IsNullOrEmpty(assignedSid)) sessionId = assignedSid;
            if (!string.IsNullOrEmpty(sessionId)) ctx.Response.Headers["Mcp-Session-Id"] = sessionId;

            if (resObj == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(resObj.ToJsonString());
        }

        async Task<(JsonObject Reply, string NewSessionId)> DispatchRpcAsync(JsonObject req, AgentGrantSummary grant)
        {
            var id = req["id"]?.DeepClone();
            if (id == null)
                return (null, null); // JSON-RPC notification

            string createdSessionId = null;

            try
            {
                if (req["method"] is not JsonValue mv || !mv.TryGetValue(out string method) || string.IsNullOrWhiteSpace(method))
                    throw new RpcError(-32600, "invalid JSON-RPC method");
                var p = req["params"] as JsonObject ?? new JsonObject();

                JsonNode result;
                switch (method)
                {
                    case "initialize":
                        createdSessionId = "sess_" + McpAuthStore.RandomHex(12);
                        sessions[createdSessionId] = DateTimeOffset.UtcNow;
                        result = new JsonObject
                        {
                            ["protocolVersion"] = (string)p["protocolVersion"] ?? "2025-03-26",
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                            ["serverInfo"] = new JsonObject { ["name"] = "vs-live-editor", ["version"] = typeof(McpServerHost).Assembly.GetName().Version.ToString(3) },
                            ["instructions"] = Tools.Instructions,
                        };
                        break;

                    case "ping":
                        result = new JsonObject();
                        break;

                    case "tools/list":
                        result = new JsonObject { ["tools"] = tools.List() };
                        break;

                    case "tools/call":
                        result = await ExecuteToolCallAsync(p, grant);
                        break;

                    default:
                        throw new RpcError(-32601, $"method not found: {method}");
                }

                return (new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result,
                }, createdSessionId);
            }
            catch (RpcError e)
            {
                return (new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message },
                }, createdSessionId);
            }
            catch (Exception e)
            {
                return (new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message },
                }, createdSessionId);
            }
        }

        async Task<JsonNode> ExecuteToolCallAsync(JsonObject p, AgentGrantSummary grant)
        {
            var toolName = (string)p["name"] ?? throw new RpcError(-32602, "missing tool name");
            var args = p["arguments"] as JsonObject ?? new JsonObject();

            var sw = Stopwatch.StartNew();
            if (!McpPermissions.IsAllowed(toolName, args, grant.Scopes, out var required))
            {
                sw.Stop();
                var reqName = McpPermissions.TitleOf(required);
                var grantedText = grant.Scopes == McpScope.None ? "none" : McpPermissions.ToScopeString(grant.Scopes);
                var msg = $"Permission denied: tool '{toolName}' requires {reqName} permission (granted for '{grant.AgentName}': {grantedText}). Grant {reqName} access in ModWerks -> Plugins / Agents.";
                store.RecordActivity(grant.AgentId, grant.AgentName, toolName, required, grant.Scopes, allowed: false, succeeded: false, reason: $"Requires {reqName} permission", sw.ElapsedMilliseconds);
                return new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = msg }),
                    ["isError"] = true,
                };
            }

            try
            {
                var result = await tools.Call(toolName, args);
                sw.Stop();
                bool isErr = result?["isError"]?.GetValue<bool>() == true;
                store.RecordActivity(grant.AgentId, grant.AgentName, toolName, required, grant.Scopes, allowed: true, succeeded: !isErr, reason: isErr ? "Tool error" : "OK", sw.ElapsedMilliseconds);
                return result;
            }
            catch (Exception ex)
            {
                sw.Stop();
                store.RecordActivity(grant.AgentId, grant.AgentName, toolName, required, grant.Scopes, allowed: true, succeeded: false, reason: ex.Message, sw.ElapsedMilliseconds);
                throw;
            }
        }

        AgentGrantSummary AuthenticateRequest(HttpContext ctx)
        {
            var auth = ctx.Request.Headers["Authorization"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return null;
            var token = auth["Bearer ".Length..].Trim();
            return store.ValidateAccessToken(token);
        }

        static async Task WriteUnauthorizedAsync(HttpContext ctx, string baseUrl)
        {
            ctx.Response.Headers["WWW-Authenticate"] = $"Bearer resource_metadata=\"{baseUrl}/.well-known/oauth-protected-resource\", scope=\"watch play edit control\"";
            await WriteJsonAsync(ctx, 401, new { error = "unauthorized", error_description = "Valid Bearer token required. Complete OAuth authorization via /.well-known/oauth-protected-resource." });
        }

        static object ProtectedResourceMetadata(string baseUrl, string resourceUrl) => new
        {
            resource = resourceUrl,
            authorization_servers = new[] { baseUrl },
            scopes_supported = new[] { "watch", "play", "edit", "control" },
            bearer_methods_supported = new[] { "header" },
            resource_name = "ModWerks MCP",
        };

        static object AuthorizationServerMetadata(string baseUrl) => new
        {
            issuer = baseUrl,
            authorization_endpoint = $"{baseUrl}/authorize",
            token_endpoint = $"{baseUrl}/token",
            registration_endpoint = $"{baseUrl}/register",
            revocation_endpoint = $"{baseUrl}/revoke",
            response_types_supported = new[] { "code" },
            response_modes_supported = new[] { "query" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            code_challenge_methods_supported = new[] { "S256" },
            scopes_supported = new[] { "watch", "play", "edit", "control" },
            client_id_metadata_document_supported = false,
        };

        static IResult JsonResult(int statusCode, object payload) =>
            Results.Json(payload, statusCode: statusCode, contentType: "application/json; charset=utf-8");

        static async Task WriteJsonAsync(HttpContext ctx, int statusCode, object payload)
        {
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload));
        }

        static async Task WriteHtmlErrorAsync(HttpContext ctx, int statusCode, string title, string message)
        {
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            var safeTitle = WebUtility.HtmlEncode(title);
            var safeMsg = WebUtility.HtmlEncode(message);
            await ctx.Response.WriteAsync($"<!doctype html><html><body><h2>{safeTitle}</h2><p>{safeMsg}</p></body></html>");
        }

        static async Task RedirectErrorAsync(HttpContext ctx, string redirectUri, string err, string desc, string state)
        {
            var target = AppendQuery(redirectUri, new Dictionary<string, string>
            {
                ["error"] = err,
                ["error_description"] = desc,
                ["state"] = state,
            });
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers["Location"] = target;
            await ctx.Response.WriteAsync("Redirecting...");
        }

        static string AppendQuery(string baseUri, Dictionary<string, string> parameters)
        {
            var sb = new StringBuilder(baseUri);
            bool hasQuery = baseUri.Contains('?');
            foreach (var kv in parameters)
            {
                if (string.IsNullOrEmpty(kv.Value)) continue;
                sb.Append(hasQuery ? '&' : '?');
                hasQuery = true;
                sb.Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value));
            }
            return sb.ToString();
        }

        static async Task<JsonObject> ReadJsonObjectAsync(HttpContext ctx)
        {
            try
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var text = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (string.IsNullOrWhiteSpace(text)) return null;
                return JsonNode.Parse(text) as JsonObject;
            }
            catch
            {
                return null;
            }
        }

        static async Task<Dictionary<string, string>> ReadFormOrJsonAsync(HttpContext ctx)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                foreach (var kv in form)
                    dict[kv.Key] = kv.Value.ToString();
                return dict;
            }

            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    if (JsonNode.Parse(raw) is JsonObject obj)
                    {
                        foreach (var kv in obj)
                            dict[kv.Key] = kv.Value is JsonValue val && val.TryGetValue(out string str)
                                ? str
                                : (kv.Value?.ToString() ?? "");
                        return dict;
                    }
                }
                catch { return null; }
            }

            foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                var key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
                var val = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
                dict[key] = val;
            }
            return dict;
        }
    }
}
