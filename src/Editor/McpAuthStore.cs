using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VsLive.Mcp;

namespace VsLive.Editor
{
    internal sealed class ApprovalDecision
    {
        public bool Approved { get; init; }
        public McpScope GrantedScopes { get; init; }
        public string DeniedReason { get; init; }
    }

    internal sealed class PendingApproval
    {
        public string Id { get; } = "apr_" + McpAuthStore.RandomHex(8);
        public string RequestKind { get; init; } // "oauth" or "bridge"
        public string ClientId { get; init; }
        public string AgentName { get; init; }
        public McpScope RequestedScope { get; init; }
        public string RedirectUri { get; init; }
        public string VerificationCode { get; init; }
        public string PollSecretHash { get; init; }
        public DateTimeOffset RequestedAtUtc { get; } = DateTimeOffset.UtcNow;
        public TaskCompletionSource<ApprovalDecision> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ResolvedAgentId { get; set; }
        public string ResolvedAccessToken { get; set; }
        public string ResolvedRefreshToken { get; set; }
        public McpScope ResolvedGrantedScopes { get; set; }
        public DateTimeOffset? ResolvedExpiresAtUtc { get; set; }
        public string Status { get; set; } = "pending"; // pending, approved, denied, expired
    }

    internal sealed class AgentGrantSummary
    {
        public string AgentId { get; init; }
        public string ClientId { get; init; }
        public string AgentName { get; init; }
        public string ClientType { get; init; }
        public McpScope Scopes { get; init; }
        public DateTimeOffset ApprovedAtUtc { get; init; }
        public DateTimeOffset? LastUsedAtUtc { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public bool Revoked { get; set; }
        public bool IsActive => !Revoked && ExpiresAtUtc > DateTimeOffset.UtcNow;
    }

    internal sealed class McpActivityEntry
    {
        public long Id { get; init; }
        public DateTimeOffset AtUtc { get; init; }
        public string AgentId { get; init; }
        public string AgentName { get; init; }
        public string ToolName { get; init; }
        public string RequiredScope { get; init; }
        public string GrantedScopes { get; init; }
        public bool Allowed { get; init; }
        public bool Succeeded { get; init; }
        public string Reason { get; init; }
        public long DurationMs { get; init; }
    }

    /// <summary>
    /// Stores approved MCP agents, OAuth 2.1 DCR clients, PKCE authorization codes, and SHA-256
    /// hashes of issued access/refresh tokens on disk. No plaintext bearer or refresh tokens are stored.
    /// </summary>
    internal sealed class McpAuthStore
    {
        sealed class TokenHashEntry
        {
            public string Hash { get; set; }
            public DateTimeOffset ExpiresAtUtc { get; set; }
            public McpScope? Scopes { get; set; }
        }

        sealed class RegisteredClientRecord
        {
            public string ClientId { get; set; }
            public string ClientName { get; set; }
            public List<string> RedirectUris { get; set; } = new();
            public DateTimeOffset RegisteredAtUtc { get; set; }
        }

        sealed class AgentRecord
        {
            public string AgentId { get; set; }
            public string ClientId { get; set; }
            public string AgentName { get; set; }
            public string ClientType { get; set; } = "oauth";
            public McpScope Scopes { get; set; }
            public DateTimeOffset ApprovedAtUtc { get; set; }
            public DateTimeOffset? LastUsedAtUtc { get; set; }
            public DateTimeOffset ExpiresAtUtc { get; set; }
            public bool Revoked { get; set; }
            public List<TokenHashEntry> AccessTokens { get; set; } = new();
            public List<TokenHashEntry> RefreshTokens { get; set; } = new();
        }

        sealed class AuthCodeRecord
        {
            public string CodeHash { get; init; }
            public string ClientId { get; init; }
            public string AgentName { get; init; }
            public string RedirectUri { get; init; }
            public string CodeChallenge { get; init; }
            public McpScope GrantedScopes { get; init; }
            public DateTimeOffset ExpiresAtUtc { get; init; }
            public bool Used { get; set; }
        }

        static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
        readonly object sync = new();
        readonly string storePath;
        readonly Dictionary<string, RegisteredClientRecord> clients = new(StringComparer.Ordinal);
        readonly Dictionary<string, AgentRecord> agents = new(StringComparer.Ordinal);
        readonly Dictionary<string, AuthCodeRecord> authCodes = new(StringComparer.Ordinal);
        readonly Dictionary<string, PendingApproval> pending = new(StringComparer.Ordinal);
        readonly Queue<McpActivityEntry> activity = new();
        long nextActivityId = 1;
        DateTimeOffset lastUsePersistUtc = DateTimeOffset.MinValue;

        public event Action Changed;
        public event Action<PendingApproval> ApprovalRequested;

        public McpAuthStore(string explicitPath = null)
        {
            storePath = ResolveAgentsPath(explicitPath);
            between = new Mutex(false, @"Local\vs-live agents " + Sha256Hex(storePath.ToUpperInvariant())[..16]);
            using (Hold()) { }
        }

        readonly Mutex between;
        (DateTime Written, long Length) read;
        int held;

        /// <summary>
        /// One at a time, over all threads and all open editors, which share this file. What another editor saved since
        /// is read first: an agent the user revokes there is out here too.
        /// </summary>
        Turn Hold()
        {
            Monitor.Enter(sync);
            bool owns;
            try { owns = between.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { owns = true; }
            if (held++ == 0) ReadIfChanged();
            return new Turn(this, owns);
        }

        readonly struct Turn(McpAuthStore store, bool owns) : IDisposable
        {
            public void Dispose()
            {
                store.held--;
                if (owns) store.between.ReleaseMutex();
                Monitor.Exit(store.sync);
            }
        }

        (DateTime, long) Stamp() => new FileInfo(storePath) is { Exists: true } f ? (f.LastWriteTimeUtc, f.Length) : default;

        void ReadIfChanged()
        {
            try
            {
                var now = Stamp();
                if (now == read || now == default) return;
                var revoked = agents.Values.Where(a => a.Revoked).Select(a => a.AgentId).ToHashSet(StringComparer.Ordinal);
                Load();
                read = now;
                // Version 1.0.0 keeps writing what it read when it started. An agent that is out stays out.
                var back = agents.Values.Where(a => !a.Revoked && revoked.Contains(a.AgentId)).ToList();
                foreach (var a in back)
                {
                    a.Revoked = true;
                    a.AccessTokens.Clear();
                    a.RefreshTokens.Clear();
                }
                if (back.Count > 0) SaveLocked();
                NotifyChanged();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // read at the next turn
        }

        public string StorePath => storePath;

        public static string ResolveAgentsPath(string explicitPath = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath))
                return Path.GetFullPath(explicitPath);
            var env = Environment.GetEnvironmentVariable("VSLIVE_MCP_AGENTS_PATH");
            if (!string.IsNullOrWhiteSpace(env))
                return Path.GetFullPath(env.Trim());
            return UserStorePath;
        }

        static string UserStorePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VintageStoryEditor", "agents.json");

        /// <summary>Whether a path is the user's own approvals, however it is written. A link to it counts too.</summary>
        public static bool IsUserStore(string path)
        {
            // \\?\C:\… and \\localhost\C$\… can be any file on this computer.
            if (Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal) || Native.SameFile(path, UserStorePath)) return true;
            static string Real(string p)
            {
                p = Path.GetFullPath(p);
                for (var dir = new DirectoryInfo(Path.GetDirectoryName(p)); dir != null; dir = dir.Parent)
                    if (dir.Exists && dir.LinkTarget != null)
                        p = Path.Combine(dir.ResolveLinkTarget(true).FullName, Path.GetRelativePath(dir.FullName, p));
                var file = new FileInfo(p);
                return file.Exists && file.LinkTarget != null ? file.ResolveLinkTarget(true).FullName : p;
            }
            return string.Equals(Real(path), Real(UserStorePath), StringComparison.OrdinalIgnoreCase);
        }

        public static string RandomHex(int byteCount) =>
            Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();

        public static string RandomVerificationCode()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            Span<char> chars = stackalloc char[7];
            var bytes = RandomNumberGenerator.GetBytes(6);
            chars[0] = alphabet[bytes[0] % alphabet.Length];
            chars[1] = alphabet[bytes[1] % alphabet.Length];
            chars[2] = alphabet[bytes[2] % alphabet.Length];
            chars[3] = '-';
            chars[4] = alphabet[bytes[3] % alphabet.Length];
            chars[5] = alphabet[bytes[4] % alphabet.Length];
            chars[6] = alphabet[bytes[5] % alphabet.Length];
            return new string(chars);
        }

        public static string Sha256Hex(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static string ComputeS256Challenge(string verifier)
        {
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
            return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            var ba = Encoding.UTF8.GetBytes(a);
            var bb = Encoding.UTF8.GetBytes(b);
            return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
        }

        public static bool IsLoopbackOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return true;
            if (string.Equals(origin.Trim(), "null", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return false;
            return IsLoopbackHost(uri.Host);
        }

        public static bool IsLoopbackHost(string host) =>
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);

        public static bool IsAllowedRedirectUri(string redirectUri)
        {
            if (string.IsNullOrWhiteSpace(redirectUri)) return false;
            if (!Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out var uri)) return false;
            if (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return IsLoopbackHost(uri.Host);
            return uri.Scheme.ToLowerInvariant() is "cursor" or "vscode" or "vscode-insiders" or "antigravity" or "windsurf" or "claude" or "codex";
        }

        public (bool Ok, string Error, string ClientId, string ClientName, List<string> RedirectUris) RegisterClient(
            string clientName, IEnumerable<string> redirectUris)
        {
            var uris = (redirectUris ?? Array.Empty<string>())
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (uris.Count == 0)
                return (false, "redirect_uris must be a non-empty array.", null, null, null);
            foreach (var u in uris)
            {
                if (!IsAllowedRedirectUri(u))
                    return (false, $"redirect_uri '{u}' must use loopback http (127.0.0.1 / localhost / [::1]) or an allowed desktop URI scheme.", null, null, null);
            }

            var name = string.IsNullOrWhiteSpace(clientName) ? "MCP Agent" : clientName.Trim();
            if (name.Length > 120) name = name[..120];
            var clientId = "vsl_" + RandomHex(12);

            using (Hold())
            {
                clients[clientId] = new RegisteredClientRecord
                {
                    ClientId = clientId,
                    ClientName = name,
                    RedirectUris = uris,
                    RegisteredAtUtc = DateTimeOffset.UtcNow,
                };
                SaveLocked();
            }
            return (true, null, clientId, name, uris);
        }

        public (bool Ok, string Error, string ClientName) ValidateAuthorizeRequest(string clientId, string redirectUri)
        {
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
                return (false, "client_id and redirect_uri are required.", null);
            using (Hold())
            {
                if (!clients.TryGetValue(clientId.Trim(), out var cli))
                    return (false, "Unknown client_id. Register via /register first.", null);
                if (!cli.RedirectUris.Contains(redirectUri.Trim(), StringComparer.Ordinal))
                    return (false, "redirect_uri does not match registered redirect_uris.", null);
                return (true, null, cli.ClientName);
            }
        }

        public PendingApproval CreatePendingApproval(
            string kind,
            string clientId,
            string agentName,
            McpScope requestedScope,
            string redirectUri = null,
            string pollSecret = null)
        {
            var req = new PendingApproval
            {
                RequestKind = kind,
                ClientId = clientId ?? "",
                AgentName = string.IsNullOrWhiteSpace(agentName) ? "MCP Agent" : agentName.Trim(),
                RequestedScope = requestedScope == McpScope.None ? McpScope.All : requestedScope,
                RedirectUri = redirectUri,
                VerificationCode = RandomVerificationCode(),
                PollSecretHash = string.IsNullOrEmpty(pollSecret) ? null : Sha256Hex(pollSecret),
            };
            using (Hold())
            {
                pending[req.Id] = req;
            }
            NotifyChanged();
            ApprovalRequested?.Invoke(req);
            return req;
        }

        public bool ResolvePending(string pendingId, bool approved, McpScope grantedScopes, int expiryDays, string deniedReason, out string error)
        {
            error = null;
            PendingApproval req;
            using (Hold())
            {
                if (!pending.TryGetValue(pendingId ?? "", out req))
                {
                    error = $"Pending request '{pendingId}' not found.";
                    return false;
                }
                if (req.Status != "pending")
                {
                    error = $"Pending request '{pendingId}' is already {req.Status}.";
                    return false;
                }

                if (approved)
                {
                    var effectiveScopes = grantedScopes == McpScope.None ? McpScope.Watch : grantedScopes;
                    req.ResolvedGrantedScopes = effectiveScopes;
                    req.Status = "approved";
                    if (req.RequestKind == "bridge")
                    {
                        var issued = IssueGrantLocked(req.ClientId, req.AgentName, "bridge", effectiveScopes, expiryDays);
                        req.ResolvedAgentId = issued.AgentId;
                        req.ResolvedAccessToken = issued.AccessToken;
                        req.ResolvedRefreshToken = issued.RefreshToken;
                        req.ResolvedExpiresAtUtc = issued.ExpiresAtUtc;
                    }
                }
                else
                {
                    req.Status = "denied";
                }
            }

            req.Tcs.TrySetResult(new ApprovalDecision
            {
                Approved = approved,
                GrantedScopes = approved ? (grantedScopes == McpScope.None ? McpScope.Watch : grantedScopes) : McpScope.None,
                DeniedReason = approved ? null : (deniedReason ?? "User denied access."),
            });
            NotifyChanged();
            return true;
        }

        public void ExpirePending(string pendingId, string reason = "expired")
        {
            PendingApproval req;
            using (Hold())
            {
                if (!pending.TryGetValue(pendingId ?? "", out req)) return;
                if (req.Status != "pending") return;
                req.Status = "expired";
            }
            req.Tcs.TrySetResult(new ApprovalDecision
            {
                Approved = false,
                GrantedScopes = McpScope.None,
                DeniedReason = reason,
            });
            NotifyChanged();
        }

        public PendingApproval TryGetPendingForPoll(string pendingId, string pollSecret)
        {
            using (Hold())
            {
                if (!pending.TryGetValue(pendingId ?? "", out var req) || req.RequestKind != "bridge")
                    return null;
                if (string.IsNullOrEmpty(req.PollSecretHash) || !FixedTimeEquals(req.PollSecretHash, Sha256Hex(pollSecret ?? "")))
                    return null;
                return req;
            }
        }

        public bool TryConsumeBridgeTokens(PendingApproval req, out string accessToken, out string refreshToken)
        {
            using (Hold())
            {
                accessToken = req?.ResolvedAccessToken;
                refreshToken = req?.ResolvedRefreshToken;
                if (req == null || string.IsNullOrEmpty(accessToken))
                    return false;
                req.ResolvedAccessToken = null;
                req.ResolvedRefreshToken = null;
                return true;
            }
        }

        public string CreateAuthorizationCode(string clientId, string agentName, string redirectUri, string codeChallenge, McpScope grantedScopes)
        {
            var rawCode = "vsc_" + RandomHex(24);
            var rec = new AuthCodeRecord
            {
                CodeHash = Sha256Hex(rawCode),
                ClientId = clientId,
                AgentName = agentName,
                RedirectUri = redirectUri,
                CodeChallenge = codeChallenge,
                GrantedScopes = grantedScopes,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            };
            using (Hold())
            {
                PruneAuthCodesLocked();
                authCodes[rec.CodeHash] = rec;
            }
            return rawCode;
        }

        public (bool Ok, string Error, string AccessToken, string RefreshToken, int ExpiresIn, McpScope Scopes, string AgentId)
            ExchangeAuthorizationCode(string code, string clientId, string redirectUri, string codeVerifier, int expiryDays)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(clientId) ||
                string.IsNullOrWhiteSpace(redirectUri) || string.IsNullOrWhiteSpace(codeVerifier))
                return (false, "Missing required authorization_code parameters.", null, null, 0, McpScope.None, null);

            if (codeVerifier.Length is < 43 or > 128)
                return (false, "Invalid code_verifier length.", null, null, 0, McpScope.None, null);

            var hash = Sha256Hex(code.Trim());
            using (Hold())
            {
                PruneAuthCodesLocked();
                if (!authCodes.TryGetValue(hash, out var rec))
                    return (false, "Authorization code is invalid or expired.", null, null, 0, McpScope.None, null);
                if (rec.Used || rec.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                {
                    authCodes.Remove(hash);
                    return (false, "Authorization code has already been used or expired.", null, null, 0, McpScope.None, null);
                }
                rec.Used = true;
                authCodes.Remove(hash);

                if (!FixedTimeEquals(rec.ClientId, clientId.Trim()))
                    return (false, "client_id does not match authorization code.", null, null, 0, McpScope.None, null);
                if (!string.Equals(rec.RedirectUri, redirectUri.Trim(), StringComparison.Ordinal))
                    return (false, "redirect_uri does not match authorization code.", null, null, 0, McpScope.None, null);

                var computedChallenge = ComputeS256Challenge(codeVerifier.Trim());
                if (!FixedTimeEquals(rec.CodeChallenge, computedChallenge))
                    return (false, "PKCE code_verifier verification failed.", null, null, 0, McpScope.None, null);

                var issued = IssueGrantLocked(rec.ClientId, rec.AgentName, "oauth", rec.GrantedScopes, expiryDays);
                NotifyChanged();
                return (true, null, issued.AccessToken, issued.RefreshToken, issued.ExpiresInSeconds, rec.GrantedScopes, issued.AgentId);
            }
        }

        public (bool Ok, string Error, string AccessToken, string RefreshToken, int ExpiresIn, McpScope Scopes, string AgentId)
            ExchangeRefreshToken(string refreshToken, string clientId, string requestedScopeText, int expiryDays)
        {
            if (string.IsNullOrWhiteSpace(refreshToken))
                return (false, "refresh_token is required.", null, null, 0, McpScope.None, null);

            var refHash = Sha256Hex(refreshToken.Trim());
            var now = DateTimeOffset.UtcNow;

            using (Hold())
            {
                foreach (var ag in agents.Values)
                {
                    if (ag.Revoked || ag.ExpiresAtUtc <= now) continue;
                    if (!string.IsNullOrWhiteSpace(clientId) && !string.Equals(ag.ClientId, clientId.Trim(), StringComparison.Ordinal))
                        continue;

                    var idx = ag.RefreshTokens.FindIndex(t => t.ExpiresAtUtc > now && FixedTimeEquals(t.Hash, refHash));
                    if (idx < 0) continue;

                    var granted = ag.Scopes;
                    if (!string.IsNullOrWhiteSpace(requestedScopeText))
                    {
                        var reqScope = McpPermissions.ParseScopes(requestedScopeText);
                        if ((reqScope & granted) != reqScope || reqScope == McpScope.None)
                            return (false, "Requested scope exceeds originally approved grant.", null, null, 0, McpScope.None, null);
                        granted = reqScope;
                    }

                    // Rotate refresh token on every exchange and keep agent expiry bounded by original approval.
                    ag.RefreshTokens.RemoveAt(idx);
                    var remaining = ag.ExpiresAtUtc - now;
                    var accessExp = remaining > TimeSpan.Zero ? ag.ExpiresAtUtc : now.AddDays(expiryDays);
                    var newAccess = "vsa_" + RandomHex(32);
                    var newRefresh = "vsr_" + RandomHex(32);
                    ag.AccessTokens.RemoveAll(t => t.ExpiresAtUtc <= now);
                    ag.RefreshTokens.RemoveAll(t => t.ExpiresAtUtc <= now);
                    ag.AccessTokens.Add(new TokenHashEntry { Hash = Sha256Hex(newAccess), ExpiresAtUtc = accessExp, Scopes = granted });
                    ag.RefreshTokens.Add(new TokenHashEntry { Hash = Sha256Hex(newRefresh), ExpiresAtUtc = ag.ExpiresAtUtc, Scopes = ag.Scopes });
                    SaveLocked();
                    int expSec = Math.Max(60, (int)(accessExp - now).TotalSeconds);
                    return (true, null, newAccess, newRefresh, expSec, granted, ag.AgentId);
                }
            }
            return (false, "Invalid, expired, or revoked refresh_token.", null, null, 0, McpScope.None, null);
        }

        public AgentGrantSummary CreatePreapprovedGrantForHost(string agentName, McpScope scopes, int expiryDays, out string accessToken, out string refreshToken)
        {
            using (Hold())
            {
                var cid = "vsl_pre_" + RandomHex(8);
                var issued = IssueGrantLocked(cid, string.IsNullOrWhiteSpace(agentName) ? "Pre-approved Agent" : agentName.Trim(), "oauth", scopes, expiryDays);
                accessToken = issued.AccessToken;
                refreshToken = issued.RefreshToken;
                NotifyChanged();
                return ToSummary(agents[issued.AgentId]);
            }
        }

        (string AgentId, string AccessToken, string RefreshToken, int ExpiresInSeconds, DateTimeOffset ExpiresAtUtc)
            IssueGrantLocked(string clientId, string agentName, string clientType, McpScope scopes, int expiryDays)
        {
            var now = DateTimeOffset.UtcNow;
            var days = Math.Clamp(expiryDays, 1, 3650);
            var expiresAt = now.AddDays(days);
            var agentId = "agt_" + RandomHex(8);
            var access = "vsa_" + RandomHex(32);
            var refresh = "vsr_" + RandomHex(32);

            var rec = new AgentRecord
            {
                AgentId = agentId,
                ClientId = clientId ?? "",
                AgentName = string.IsNullOrWhiteSpace(agentName) ? "MCP Agent" : agentName.Trim(),
                ClientType = clientType,
                Scopes = scopes,
                ApprovedAtUtc = now,
                LastUsedAtUtc = null,
                ExpiresAtUtc = expiresAt,
                Revoked = false,
                AccessTokens = new List<TokenHashEntry>
                {
                    new() { Hash = Sha256Hex(access), ExpiresAtUtc = expiresAt, Scopes = scopes },
                },
                RefreshTokens = new List<TokenHashEntry>
                {
                    new() { Hash = Sha256Hex(refresh), ExpiresAtUtc = expiresAt, Scopes = scopes },
                },
            };
            agents[agentId] = rec;
            SaveLocked();
            int expSec = Math.Max(60, (int)(expiresAt - now).TotalSeconds);
            return (agentId, access, refresh, expSec, expiresAt);
        }

        public AgentGrantSummary ValidateAccessToken(string bearerToken)
        {
            if (string.IsNullOrWhiteSpace(bearerToken)) return null;
            var hash = Sha256Hex(bearerToken.Trim());
            var now = DateTimeOffset.UtcNow;

            using (Hold())
            {
                foreach (var ag in agents.Values)
                {
                    if (ag.Revoked || ag.ExpiresAtUtc <= now) continue;
                    var matchedToken = ag.AccessTokens.FirstOrDefault(t => t.ExpiresAtUtc > now && FixedTimeEquals(t.Hash, hash));
                    if (matchedToken == null) continue;

                    ag.LastUsedAtUtc = now;
                    if ((now - lastUsePersistUtc).TotalSeconds >= 10)
                    {
                        lastUsePersistUtc = now;
                        SaveLocked();
                    }
                    var effectiveScopes = (matchedToken.Scopes ?? ag.Scopes) & ag.Scopes;
                    var summary = ToSummary(ag);
                    return new AgentGrantSummary
                    {
                        AgentId = summary.AgentId,
                        ClientId = summary.ClientId,
                        AgentName = summary.AgentName,
                        ClientType = summary.ClientType,
                        Scopes = effectiveScopes,
                        ApprovedAtUtc = summary.ApprovedAtUtc,
                        LastUsedAtUtc = summary.LastUsedAtUtc,
                        ExpiresAtUtc = summary.ExpiresAtUtc,
                        Revoked = summary.Revoked,
                    };
                }
            }
            return null;
        }

        public bool RevokeAgent(string agentIdOrClientId)
        {
            if (string.IsNullOrWhiteSpace(agentIdOrClientId)) return false;
            var key = agentIdOrClientId.Trim();
            bool any = false;
            using (Hold())
            {
                foreach (var ag in agents.Values)
                {
                    if (!ag.Revoked &&
                        (string.Equals(ag.AgentId, key, StringComparison.Ordinal) ||
                         string.Equals(ag.ClientId, key, StringComparison.Ordinal)))
                    {
                        ag.Revoked = true;
                        ag.AccessTokens.Clear();
                        ag.RefreshTokens.Clear();
                        any = true;
                    }
                }
                if (any) SaveLocked();
            }
            if (any) NotifyChanged();
            return any;
        }

        public bool RevokeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            var hash = Sha256Hex(token.Trim());
            bool any = false;
            using (Hold())
            {
                foreach (var ag in agents.Values)
                {
                    if (ag.AccessTokens.Any(t => FixedTimeEquals(t.Hash, hash)) ||
                        ag.RefreshTokens.Any(t => FixedTimeEquals(t.Hash, hash)))
                    {
                        ag.Revoked = true;
                        ag.AccessTokens.Clear();
                        ag.RefreshTokens.Clear();
                        any = true;
                    }
                }
                if (any) SaveLocked();
            }
            if (any) NotifyChanged();
            return any;
        }

        public bool UpdateAgentScopes(string agentId, McpScope newScopes)
        {
            using (Hold())
            {
                if (!agents.TryGetValue(agentId ?? "", out var ag) || ag.Revoked) return false;
                ag.Scopes = newScopes;
                SaveLocked();
            }
            NotifyChanged();
            return true;
        }

        public void RecordActivity(string agentId, string agentName, string toolName, McpScope requiredScope, McpScope grantedScopes, bool allowed, bool succeeded, string reason, long durationMs)
        {
            using (Hold())
            {
                activity.Enqueue(new McpActivityEntry
                {
                    Id = nextActivityId++,
                    AtUtc = DateTimeOffset.UtcNow,
                    AgentId = agentId ?? "",
                    AgentName = agentName ?? "",
                    ToolName = toolName ?? "",
                    RequiredScope = McpPermissions.ToScopeString(requiredScope),
                    GrantedScopes = McpPermissions.ToScopeString(grantedScopes),
                    Allowed = allowed,
                    Succeeded = succeeded,
                    Reason = reason,
                    DurationMs = durationMs,
                });
                while (activity.Count > 200) activity.Dequeue();
            }
            NotifyChanged();
        }

        public IReadOnlyList<AgentGrantSummary> ListAgents(bool includeInactive = true)
        {
            var now = DateTimeOffset.UtcNow;
            using (Hold())
            {
                return agents.Values
                    .Select(ToSummary)
                    .Where(a => includeInactive || (!a.Revoked && a.ExpiresAtUtc > now))
                    .OrderByDescending(a => a.IsActive)
                    .ThenByDescending(a => a.ApprovedAtUtc)
                    .ToList();
            }
        }

        public IReadOnlyList<PendingApproval> ListPending()
        {
            using (Hold())
            {
                return pending.Values
                    .Where(p => p.Status == "pending")
                    .OrderBy(p => p.RequestedAtUtc)
                    .ToList();
            }
        }

        public IReadOnlyList<McpActivityEntry> ListActivity(int max = 50)
        {
            using (Hold())
            {
                return activity.Reverse().Take(Math.Clamp(max, 1, 200)).ToList();
            }
        }

        public int ActiveAgentCount()
        {
            var now = DateTimeOffset.UtcNow;
            using (Hold())
            {
                return agents.Values.Count(a => !a.Revoked && a.ExpiresAtUtc > now);
            }
        }

        public object StateSnapshot(int mcpPort, bool pluginEnabled, bool running)
        {
            var agentRows = ListAgents(includeInactive: true).Select(a => new
            {
                agentId = a.AgentId,
                clientId = a.ClientId,
                agentName = a.AgentName,
                clientType = a.ClientType,
                scopes = McpPermissions.ToNames(a.Scopes),
                approvedAtUtc = a.ApprovedAtUtc,
                lastUsedAtUtc = a.LastUsedAtUtc,
                expiresAtUtc = a.ExpiresAtUtc,
                revoked = a.Revoked,
                active = a.IsActive,
            }).ToArray();

            var pendingRows = ListPending().Select(p => new
            {
                id = p.Id,
                kind = p.RequestKind,
                clientId = p.ClientId,
                agentName = p.AgentName,
                requestedScopes = McpPermissions.ToNames(p.RequestedScope),
                verificationCode = p.VerificationCode,
                requestedAtUtc = p.RequestedAtUtc,
            }).ToArray();

            var activityRows = ListActivity(50).Select(e => new
            {
                id = e.Id,
                atUtc = e.AtUtc,
                agentId = e.AgentId,
                agentName = e.AgentName,
                tool = e.ToolName,
                requiredScope = e.RequiredScope,
                grantedScopes = e.GrantedScopes,
                allowed = e.Allowed,
                succeeded = e.Succeeded,
                reason = e.Reason,
                durationMs = e.DurationMs,
            }).ToArray();

            int activeCount = agentRows.Count(a => a.active);
            return new
            {
                pluginEnabled,
                running,
                port = mcpPort,
                url = $"http://127.0.0.1:{mcpPort}/mcp",
                activeAgents = activeCount,
                pendingCount = pendingRows.Length,
                agents = agentRows,
                pending = pendingRows,
                activity = activityRows,
                agentsFile = storePath,
                setup = BuildSetupSnippets(mcpPort),
            };
        }

        public static object BuildSetupSnippets(int mcpPort)
        {
            var mcpUrl = $"http://127.0.0.1:{mcpPort}/mcp";
            var exePath = Path.Combine(AppContext.BaseDirectory, "VsLive.Mcp.exe");
            return new
            {
                url = mcpUrl,
                claudeCode = $"claude mcp add --transport http modwerks {mcpUrl}",
                codex = $"[mcp_servers.modwerks]\nurl = \"{mcpUrl}\"",
                geminiJson = new JsonObject
                {
                    ["mcpServers"] = new JsonObject
                    {
                        ["modwerks"] = new JsonObject
                        {
                            ["httpUrl"] = mcpUrl,
                        },
                    },
                }.ToJsonString(JsonOpts),
                stdioBridgeCommand = $"\"{exePath}\"",
            };
        }

        static AgentGrantSummary ToSummary(AgentRecord ag) => new()
        {
            AgentId = ag.AgentId,
            ClientId = ag.ClientId,
            AgentName = ag.AgentName,
            ClientType = ag.ClientType,
            Scopes = ag.Scopes,
            ApprovedAtUtc = ag.ApprovedAtUtc,
            LastUsedAtUtc = ag.LastUsedAtUtc,
            ExpiresAtUtc = ag.ExpiresAtUtc,
            Revoked = ag.Revoked,
        };

        void PruneAuthCodesLocked()
        {
            var now = DateTimeOffset.UtcNow;
            var stale = authCodes.Where(kv => kv.Value.Used || kv.Value.ExpiresAtUtc <= now).Select(kv => kv.Key).ToList();
            foreach (var k in stale) authCodes.Remove(k);
        }

        void NotifyChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }

        void Load()
        {
            {
                JsonObject root;
                try { root = JsonNode.Parse(File.ReadAllText(storePath, Encoding.UTF8)) as JsonObject; }
                catch (JsonException) { return; }
                if (root == null) return;
                clients.Clear();
                agents.Clear();
                try
                {
                    if (root["clients"] is JsonArray cliArr)
                    {
                        foreach (var item in cliArr.OfType<JsonObject>())
                        {
                            var id = (string)item["clientId"];
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            var rec = new RegisteredClientRecord
                            {
                                ClientId = id,
                                ClientName = (string)item["clientName"] ?? "MCP Agent",
                                RedirectUris = (item["redirectUris"] as JsonArray)?.Select(n => (string)n).Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new(),
                                RegisteredAtUtc = ParseDate(item["registeredAtUtc"]) ?? DateTimeOffset.UtcNow,
                            };
                            clients[id] = rec;
                        }
                    }

                    if (root["agents"] is JsonArray agArr)
                    {
                        foreach (var item in agArr.OfType<JsonObject>())
                        {
                            var aid = (string)item["agentId"];
                            if (string.IsNullOrWhiteSpace(aid)) continue;
                            var rec = new AgentRecord
                            {
                                AgentId = aid,
                                ClientId = (string)item["clientId"] ?? "",
                                AgentName = (string)item["agentName"] ?? "MCP Agent",
                                ClientType = (string)item["clientType"] ?? "oauth",
                                Scopes = item["scopes"] is JsonArray sa
                                    ? McpPermissions.ParseScopes(sa.Select(s => (string)s))
                                    : McpPermissions.ParseScopes((string)item["scopes"]),
                                ApprovedAtUtc = ParseDate(item["approvedAtUtc"]) ?? DateTimeOffset.UtcNow,
                                LastUsedAtUtc = ParseDate(item["lastUsedAtUtc"]),
                                ExpiresAtUtc = ParseDate(item["expiresAtUtc"]) ?? DateTimeOffset.UtcNow.AddDays(30),
                                Revoked = item["revoked"]?.GetValue<bool>() ?? false,
                                AccessTokens = ReadTokenHashes(item["accessTokenHashes"] as JsonArray),
                                RefreshTokens = ReadTokenHashes(item["refreshTokenHashes"] as JsonArray),
                            };
                            agents[aid] = rec;
                        }
                    }
                }
                catch { }
            }
        }

        void SaveLocked()
        {
            var dir = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var clientsArr = new JsonArray();
            foreach (var c in clients.Values.OrderBy(c => c.RegisteredAtUtc))
            {
                clientsArr.Add(new JsonObject
                {
                    ["clientId"] = c.ClientId,
                    ["clientName"] = c.ClientName,
                    ["redirectUris"] = new JsonArray(c.RedirectUris.Select(u => (JsonNode)u).ToArray()),
                    ["registeredAtUtc"] = c.RegisteredAtUtc.ToString("O"),
                });
            }

            var agentsArr = new JsonArray();
            foreach (var a in agents.Values.OrderBy(a => a.ApprovedAtUtc))
            {
                agentsArr.Add(new JsonObject
                {
                    ["agentId"] = a.AgentId,
                    ["clientId"] = a.ClientId,
                    ["agentName"] = a.AgentName,
                    ["clientType"] = a.ClientType,
                    ["scopes"] = new JsonArray(McpPermissions.ToNames(a.Scopes).Select(s => (JsonNode)s).ToArray()),
                    ["approvedAtUtc"] = a.ApprovedAtUtc.ToString("O"),
                    ["lastUsedAtUtc"] = a.LastUsedAtUtc?.ToString("O"),
                    ["expiresAtUtc"] = a.ExpiresAtUtc.ToString("O"),
                    ["revoked"] = a.Revoked,
                    ["accessTokenHashes"] = WriteTokenHashes(a.AccessTokens),
                    ["refreshTokenHashes"] = WriteTokenHashes(a.RefreshTokens),
                });
            }

            var doc = new JsonObject
            {
                ["version"] = 1,
                ["clients"] = clientsArr,
                ["agents"] = agentsArr,
            };

            var tmp = $"{storePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, doc.ToJsonString(JsonOpts) + Environment.NewLine, new UTF8Encoding(false));
            File.Move(tmp, storePath, overwrite: true);
            read = Stamp();
        }

        static List<TokenHashEntry> ReadTokenHashes(JsonArray arr)
        {
            var list = new List<TokenHashEntry>();
            if (arr == null) return list;
            foreach (var item in arr.OfType<JsonObject>())
            {
                var h = (string)item["hash"];
                var exp = ParseDate(item["expiresAtUtc"]);
                McpScope? scopes = item["scopes"] is JsonArray sa
                    ? McpPermissions.ParseScopes(sa.Select(s => (string)s))
                    : (item["scopes"] is JsonValue sv && sv.TryGetValue(out string ss) ? McpPermissions.ParseScopes(ss) : null);
                if (!string.IsNullOrWhiteSpace(h) && exp.HasValue)
                    list.Add(new TokenHashEntry { Hash = h, ExpiresAtUtc = exp.Value, Scopes = scopes });
            }
            return list;
        }

        static JsonArray WriteTokenHashes(List<TokenHashEntry> items)
        {
            var arr = new JsonArray();
            foreach (var t in items)
            {
                var obj = new JsonObject
                {
                    ["hash"] = t.Hash,
                    ["expiresAtUtc"] = t.ExpiresAtUtc.ToString("O"),
                };
                if (t.Scopes.HasValue)
                    obj["scopes"] = new JsonArray(McpPermissions.ToNames(t.Scopes.Value).Select(s => (JsonNode)s).ToArray());
                arr.Add(obj);
            }
            return arr;
        }

        static DateTimeOffset? ParseDate(JsonNode node) =>
            node is JsonValue v && v.TryGetValue(out string s) && DateTimeOffset.TryParse(s, out var dto)
                ? dto
                : null;
    }
}
